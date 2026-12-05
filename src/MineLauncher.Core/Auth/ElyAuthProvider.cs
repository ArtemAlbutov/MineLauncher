using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MineLauncher.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MineLauncher.Core.Auth;

/// <summary>
/// Ely.by OAuth 2.0 (authorization code) login: system browser > loopback redirect > code exchange.
/// The OAuth access token (scope <c>minecraft_server_session</c>) is also the Minecraft session token.
/// </summary>
public sealed class ElyAuthProvider : IAuthProvider
{
    public const string CallbackPath = "/oauth/ely/";

    private static readonly TimeSpan DefaultCallbackTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RefreshWindow = TimeSpan.FromMinutes(2);

    private readonly LauncherConfig.ElySection _ely;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Func<string, bool> _openBrowser;
    private readonly TimeSpan _callbackTimeout;
    private readonly ILogger<ElyAuthProvider> _logger;

    public ElyAuthProvider(
        LauncherConfigProvider configProvider,
        IHttpClientFactory httpClientFactory,
        Func<string, bool>? openBrowser = null,
        TimeSpan? callbackTimeout = null,
        ILogger<ElyAuthProvider>? logger = null)
    {
        _ely = configProvider.Config.Ely;
        _httpClientFactory = httpClientFactory;
        _openBrowser = openBrowser ?? BrowserLauncher.Open;
        _callbackTimeout = callbackTimeout ?? DefaultCallbackTimeout;
        _logger = logger ?? NullLogger<ElyAuthProvider>.Instance;
    }

    public string Id => "ely";

    public string DisplayName => "Ely.by";

    public bool CanRefresh => true;

    public bool IsConfigured => _ely.IsConfigured;

    public string RedirectUri => _ely.RedirectUri;

    public string? ConfigurationHint => IsConfigured
        ? null
        : "Настройте Ely.by в launcher.json и зарегистрируйте redirect URI " + _ely.RedirectUri;

    public async Task<AuthResult> LoginAsync(CancellationToken cancellationToken)
    {
        if (!IsConfigured)
            return AuthResult.Fail(ConfigurationHint!);

        var state = CreateState();
        using var listenCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        listenCts.CancelAfter(_callbackTimeout);

        // a) Listener first: a busy port must fail before we send the user to the browser.
        var listener = new HttpListener();
        listener.Prefixes.Add(_ely.RedirectUri);
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            listener.Close();
            _logger.LogWarning(ex, "Ely.by callback listener cannot start on {Uri} (error {Code})", _ely.RedirectUri, ex.ErrorCode);

            var reason = ex.ErrorCode == 5
                ? "Windows запретил слушать адрес (нет прав на этот префикс)"
                : $"Порт {_ely.RedirectPort} занят";

            return AuthResult.Fail(
                $"{reason}. Измените redirectPort в launcher.json " +
                $"и перерегистрируйте redirect_uri в кабинете Ely.by ({_ely.RedirectUri}).");
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException)
        {
            listener.Close();
            _logger.LogWarning(ex, "Ely.by callback listener cannot start on {Uri}", _ely.RedirectUri);
            return AuthResult.Fail(
                $"Не удалось запустить локальный listener для Ely.by ({_ely.RedirectUri}): {ex.Message}");
        }

        try
        {
            // b) PKCE (RFC 7636) is opt-in: as of 2024 the Ely.by docs do not mention code_challenge at all and
            //    the token endpoint requires client_secret, so sending a challenge by default would only add
            //    parameters an unprepared server may reject. Flip ely.pkce in launcher.json once it is supported.
            (string? Verifier, string? Challenge) pkce = _ely.UsePkce ? CreatePkcePair() : (null, null);

            // c) Only now open the authorize page.
            var authorizeUrl = BuildAuthorizeUrl(state, pkce.Challenge);
        if (!_openBrowser(authorizeUrl))
            return AuthResult.Fail("Не удалось открыть браузер. Ссылка для входа: " + authorizeUrl);

            // d) Wait for exactly one matching callback, bounded by the timeout token.
            var callback = await WaitForCallbackAsync(listener, state, listenCts.Token).ConfigureAwait(false);
            if (callback.IsTimeout)
                return AuthResult.Fail("Таймаут авторизации Ely.by: вход не завершён за отведённое время");
            if (callback.Error is { } callbackError)
                return AuthResult.Fail(callbackError);
            if (callback.IsStateMismatch)
                return AuthResult.Fail("Ely.by вернул неожиданный state — запрос авторизации отклонён");
            if (string.IsNullOrEmpty(callback.Code))
                return AuthResult.Fail("Ely.by не вернул код авторизации");

            var token = await ExchangeCodeAsync(callback.Code, pkce.Verifier, cancellationToken).ConfigureAwait(false);
            if (token.Error is { } tokenError)
                return AuthResult.Fail(tokenError);

            return await CompleteLoginAsync(token.Value!, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The timeout token also fires OperationCanceledException when the wait is cut short.
            return AuthResult.Fail(cancellationToken.IsCancellationRequested
                ? "Вход через Ely.by отменён"
                : "Таймаут авторизации Ely.by: вход не завершён за отведённое время");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Ely.by login failed: network error");
            return AuthResult.Fail("Не удалось связаться с Ely.by. Проверьте подключение к сети.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or UriFormatException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "Ely.by login failed");
            return AuthResult.Fail($"Не удалось войти через Ely.by: {ex.Message}");
        }
        finally
        {
            listener.Close();
        }
    }

    public async Task<AuthResult> RefreshAsync(StoredAccount account, CancellationToken cancellationToken)
    {
        if (!IsConfigured)
            return AuthResult.Fail(ConfigurationHint!);

        if (string.IsNullOrWhiteSpace(account.RefreshToken))
            return AuthResult.Fail("refresh_token отсутствует, требуется повторный вход через Ely.by");

        try
        {
            var token = await RefreshTokenAsync(account.RefreshToken, cancellationToken).ConfigureAwait(false);
            if (token.Error is { } tokenError)
                return AuthResult.Fail(tokenError);

            var refreshed = token.Value! with
            {
                RefreshToken = string.IsNullOrWhiteSpace(token.Value!.RefreshToken)
                    ? account.RefreshToken
                    : token.Value!.RefreshToken
            };

            var profile = await TryGetProfileAsync(refreshed.AccessToken, cancellationToken).ConfigureAwait(false);

            var refreshedAccount = BuildAccount(refreshed, profile.Value, account.Id);

            // A failed profile request must not erase the identity of a working account: the token is still
            // valid, and an empty username/uuid makes the account impossible to launch with.
            if (profile.Error is not null)
            {
                _logger.LogWarning("Ely.by profile refresh failed: {Error}", profile.Error);
                refreshedAccount = refreshedAccount with
                {
                    Username = account.Username,
                    Uuid = account.Uuid,
                    SkinUrl = account.SkinUrl
                };
            }

            return AuthResult.Ok(refreshedAccount);
        }
        catch (OperationCanceledException)
        {
            return AuthResult.Fail("Обновление сессии Ely.by отменено");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Ely.by refresh failed: network error");
            return AuthResult.Fail("Не удалось связаться с Ely.by. Проверьте подключение к сети.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Ely.by refresh failed for {Account}", account.Id);
            return AuthResult.Fail("Требуется повторный вход через Ely.by");
        }
    }

    /// <summary>True when the stored access token expires within the refresh window.</summary>
    public static bool NeedsRefresh(StoredAccount account)
        => account.ExpiresAt is null || account.ExpiresAt - DateTimeOffset.UtcNow < RefreshWindow;

    private string BuildAuthorizeUrl(string state, string? codeChallenge)
        => BuildAuthorizeUrl(_ely.ClientId!, _ely.RedirectUri, state, codeChallenge);

    /// <summary>Pure OAuth 2.0 authorization-request builder, separated for tests.</summary>
    internal static string BuildAuthorizeUrl(string clientId, string redirectUri, string state, string? codeChallenge)
    {
        const string scope = "account_info offline_access minecraft_server_session";
        var url = "https://account.ely.by/oauth2/v1"
                  + $"?client_id={Uri.EscapeDataString(clientId)}"
                  + $"&redirect_uri={Uri.EscapeDataString(redirectUri)}"
                  + "&response_type=code"
                  + $"&scope={Uri.EscapeDataString(scope)}"
                  + $"&state={Uri.EscapeDataString(state)}";

        if (!string.IsNullOrWhiteSpace(codeChallenge))
        {
            url += $"&code_challenge={Uri.EscapeDataString(codeChallenge)}"
                   + "&code_challenge_method=S256";
        }

        return url;
    }

    /// <summary>Cryptographically random, base64url-encoded CSRF state (32 bytes).</summary>
    private static string CreateState()
        => Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// RFC 7636 §4.1–4.2: a 32-byte random verifier (43 base64url chars) and its S256 challenge.
    /// The verifier never leaves the process until the token exchange.
    /// </summary>
    internal static (string Verifier, string Challenge) CreatePkcePair()
    {
        var verifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));
        return (verifier, challenge);
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Parses a single callback request. Returns immediately for non-matching requests (favicon etc.).</summary>
    private async Task<ElyCallback> WaitForCallbackAsync(HttpListener listener, string expectedState, CancellationToken cancellationToken)
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return ElyCallback.Timeout();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ElyCallback.Timeout();
            }
            catch (HttpListenerException)
            {
                return ElyCallback.Timeout();
            }
            catch (ObjectDisposedException)
            {
                return ElyCallback.Timeout();
            }

            var path = context.Request.Url?.AbsolutePath ?? string.Empty;
            if (!string.Equals(path, CallbackPath, StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(context, HttpStatusCode.NotFound, "Not found").ConfigureAwait(false);
                continue;
            }

            var query = context.Request.QueryString;

            var error = query["error"];
            if (!string.IsNullOrEmpty(error))
            {
                var message = query["error_message"] ?? error;
                await WriteResponseAsync(context, HttpStatusCode.OK, "Вход отменён. Можно закрыть эту вкладку.").ConfigureAwait(false);
                return ElyCallback.Failure($"Ely.by отклонил вход: {message}");
            }

            var receivedState = query["state"] ?? string.Empty;
            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(receivedState),
                    Encoding.UTF8.GetBytes(expectedState)))
            {
                await WriteResponseAsync(context, HttpStatusCode.BadRequest, "Некорректный state. Повторите вход.").ConfigureAwait(false);
                return ElyCallback.StateMismatch();
            }

            // The page must answer the browser, otherwise it looks like a broken redirect.
            await WriteResponseAsync(context, HttpStatusCode.OK, "Вход выполнен. Можно закрыть эту вкладку и вернуться в лончер.").ConfigureAwait(false);
            return ElyCallback.Success(query["code"]);
        }
    }

    private static async Task WriteResponseAsync(HttpListenerContext context, HttpStatusCode status, string message)
    {
        try
        {
            var html = "<!doctype html><html lang=\"ru\"><head><meta charset=\"utf-8\"><title>MineLauncher</title></head>"
                       + $"<body style=\"font-family:sans-serif;padding:2em\">{WebUtility.HtmlEncode(message)}</body></html>";
            var bytes = Encoding.UTF8.GetBytes(html);

            context.Response.StatusCode = (int)status;
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException)
        {
            // The browser may have gone away; the OAuth result does not depend on it.
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>Code > tokens. All parameters go to the form body, per the Ely.by documentation.</summary>
    private async Task<Result<ElyToken>> ExchangeCodeAsync(string code, string? codeVerifier, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = _ely.ClientId!,
            ["client_secret"] = _ely.ClientSecret!,
            ["redirect_uri"] = _ely.RedirectUri,
            ["grant_type"] = "authorization_code",
            ["code"] = code
        };

        // Only with the opt-in PKCE flow: a verifier without a challenge is a protocol error for a PKCE server.
        if (!string.IsNullOrWhiteSpace(codeVerifier))
            form["code_verifier"] = codeVerifier;

        return await RequestTokenAsync(form, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// RFC 6749 §6: scope is optional on refresh, so the server reuses the original grant.
    /// The explicit scope is only sent when the server rejects the plain request with <c>invalid_scope</c>.
    /// </summary>
    private async Task<Result<ElyToken>> RefreshTokenAsync(string refreshToken, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = _ely.ClientId!,
            ["client_secret"] = _ely.ClientSecret!,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token"
        };

        var result = await RequestTokenCoreAsync(form, cancellationToken).ConfigureAwait(false);
        if (!result.IsInvalidScope)
        {
            LogRefreshPath("without scope");
            return result.Token;
        }

        LogRefreshPath("without scope rejected with invalid_scope, retrying with scope");
        form["scope"] = "account_info offline_access minecraft_server_session";
        return (await RequestTokenCoreAsync(form, cancellationToken).ConfigureAwait(false)).Token;
    }

    private void LogRefreshPath(string path)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Ely.by refresh succeeded {Path}", path);
    }

    private async Task<Result<ElyToken>> RequestTokenAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
        => (await RequestTokenCoreAsync(form, cancellationToken).ConfigureAwait(false)).Token;

    private async Task<TokenOutcome> RequestTokenCoreAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(ElyHttp.ClientName);
        using var response = await client
            .PostAsync("https://account.ely.by/api/oauth2/v1/token", new FormUrlEncodedContent(form), cancellationToken)
            .ConfigureAwait(false);

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        ElyTokenResponse? token = null;
        try
        {
            token = JsonSerializer.Deserialize<ElyTokenResponse>(body, ElyHttp.JsonOptions);
        }
        catch (JsonException)
        {
            // Handled below as a protocol error.
        }

        if (!response.IsSuccessStatusCode || token is null || string.IsNullOrWhiteSpace(token.AccessToken))
        {
            var reason = token?.ErrorDescription ?? token?.Error ?? $"HTTP {(int)response.StatusCode}";
            _logger.LogWarning("Ely.by token request failed: {Reason}", reason);
            return new TokenOutcome(
                Result<ElyToken>.Fail($"Ely.by не выдал токен: {reason}"),
                IsInvalidScope: string.Equals(token?.Error, "invalid_scope", StringComparison.OrdinalIgnoreCase));
        }

        var expiresAt = token.ExpiresIn > 0
            ? DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn)
            : (DateTimeOffset?)null;

        return new TokenOutcome(Result<ElyToken>.Ok(new ElyToken(token.AccessToken, token.RefreshToken, expiresAt)), false);
    }

    private async Task<Result<ElyProfile>> TryGetProfileAsync(string accessToken, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(ElyHttp.ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://account.ely.by/api/account/v1/info");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return Result<ElyProfile>.Fail($"Ely.by не вернул профиль: HTTP {(int)response.StatusCode}");

        var profile = await response.Content.ReadFromJsonAsync<ElyProfile>(ElyHttp.JsonOptions, cancellationToken).ConfigureAwait(false);
        if (profile is null || string.IsNullOrWhiteSpace(profile.Uuid) || string.IsNullOrWhiteSpace(profile.Username))
            return Result<ElyProfile>.Fail("Ely.by вернул некорректный профиль");

        return Result<ElyProfile>.Ok(profile);
    }

    private async Task<AuthResult> CompleteLoginAsync(ElyToken token, CancellationToken cancellationToken)
    {
        var profile = await TryGetProfileAsync(token.AccessToken, cancellationToken).ConfigureAwait(false);
        if (profile.Error is { } profileError)
            return AuthResult.Fail(profileError);

        return AuthResult.Ok(BuildAccount(token, profile.Value!, accountId: Guid.NewGuid().ToString("N")));
    }

    private StoredAccount BuildAccount(ElyToken token, ElyProfile? profile, string accountId)
        => new(
            Id: accountId,
            ProviderId: Id,
            Username: profile?.Username ?? string.Empty,
            Uuid: profile?.Uuid ?? string.Empty,
            AccessToken: token.AccessToken,
            RefreshToken: token.RefreshToken,
            ExpiresAt: token.ExpiresAt,
            SkinUrl: null,
            TokenPayload: JsonSerializer.Serialize(new ElyTokenPayload
            {
                ClientId = _ely.ClientId,
                RedirectUri = _ely.RedirectUri,
                Scope = "account_info offline_access minecraft_server_session"
            }));

    private sealed class ElyTokenPayload
    {
        public string? ClientId { get; set; }

        public string? RedirectUri { get; set; }

        public string? Scope { get; set; }
    }
}

/// <summary>Values and issues returned by the loopback callback listener.</summary>
internal readonly record struct ElyCallback(string? Code, string? Error, bool IsTimeout, bool IsStateMismatch)
{
    public static ElyCallback Success(string? code) => new(code, null, false, false);

    public static ElyCallback Failure(string error) => new(null, error, false, false);

    public static ElyCallback Timeout() => new(null, null, true, false);

    public static ElyCallback StateMismatch() => new(null, null, false, true);
}

/// <summary>Minimal result type; keeps HTTP error messages out of the exception path.</summary>
internal readonly record struct Result<T>(T? Value, string? Error) where T : class
{
    public static Result<T> Ok(T value) => new(value, null);

    public static Result<T> Fail(string error) => new(null, error);
}

internal sealed record ElyToken(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt);

/// <summary>Token request result plus the error code needed by the refresh fallback.</summary>
internal readonly record struct TokenOutcome(Result<ElyToken> Token, bool IsInvalidScope);

internal sealed record ElyProfile(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("username")] string Username);

internal sealed record ElyTokenResponse(
    [property: JsonPropertyName("access_token")] string? AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("error_description")] string? ErrorDescription);

/// <summary>Shared HTTP bits for the Ely.by endpoints.</summary>
internal static class ElyHttp
{
    public const string ClientName = "ely";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
}

/// <summary>Opens URLs with the system default browser (Core must not reference Avalonia).</summary>
internal static class BrowserLauncher
{
    public static bool Open(string url)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
            {
                UseShellExecute = true
            });

            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
