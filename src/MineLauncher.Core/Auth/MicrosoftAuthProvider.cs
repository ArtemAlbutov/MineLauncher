using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CmlLib.Core.Auth;
using CmlLib.Core.Auth.Microsoft;
using CmlLib.Core.Auth.Microsoft.Sessions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using XboxAuthNet.Game.Accounts;
using XboxAuthNet.Game.OAuth;
using XboxAuthNet.Game.SessionStorages;
using XboxAuthNet.OAuth;

namespace MineLauncher.Core.Auth;

/// <summary>
/// Microsoft (Xbox Live) login backed by CmlLib.Core.Auth.Microsoft.
/// The OAuth flow itself is run by the library through the system browser (loopback redirect).
/// Tokens are additionally mirrored into <see cref="StoredAccount"/> so the launcher can persist them
/// DPAPI-encrypted inside accounts.json.
/// </summary>
public sealed class MicrosoftAuthProvider : IAuthProvider
{
    private const string BrowserName = "MineLauncher";
    private const string BrowserVersion = "1.0";

    private readonly JELoginHandler _loginHandler;
    private readonly ILogger<MicrosoftAuthProvider> _logger;

    public MicrosoftAuthProvider(ILogger<MicrosoftAuthProvider>? logger = null)
    {
        _logger = logger ?? NullLogger<MicrosoftAuthProvider>.Instance;

        // Accounts live only in memory: persistence is handled by AccountStore.
        var accountManager = new InMemoryXboxGameAccountManager(JEGameAccount.FromSessionStorage);

        _loginHandler = new JELoginHandlerBuilder()
            .WithAccountManager(accountManager)
            .WithLogger(_logger)
            .Build();
    }

    public string Id => "microsoft";

    public string DisplayName => "Microsoft";

    public bool CanRefresh => true;

    public async Task<AuthResult> LoginAsync(CancellationToken cancellationToken)
    {
        try
        {
            var session = await _loginHandler
                .AuthenticateInteractively(cancellationToken)
                .ConfigureAwait(false);

            // AuthenticateInteractively adds the freshly logged in account to the (in-memory) manager.
            var account = _loginHandler.AccountManager.GetAccounts()
                .OfType<JEGameAccount>()
                .LastOrDefault(a => string.Equals(a.Profile?.Username, session.Username, StringComparison.OrdinalIgnoreCase))
                ?? _loginHandler.AccountManager.GetAccounts().OfType<JEGameAccount>().LastOrDefault();

            if (account is null)
                return AuthResult.Fail("Microsoft не вернул профиль Minecraft");

            return AuthResult.Ok(ToStoredAccount(account, session));
        }
        catch (OperationCanceledException)
        {
            return AuthResult.Fail("Вход через Microsoft отменён");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Microsoft interactive login failed");
            return AuthResult.Fail($"Не удалось войти через Microsoft: {ex.Message}");
        }
    }

    public async Task<AuthResult> RefreshAsync(StoredAccount account, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(account.TokenPayload))
            return AuthResult.Fail("Требуется повторный вход через Microsoft");

        string? refreshToken;
        string? loginHint;
        try
        {
            var payload = JsonNode.Parse(account.TokenPayload)?.AsObject();
            refreshToken = payload?["RefreshToken"]?.GetValue<string>();
            loginHint = payload?["LoginHint"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return AuthResult.Fail("Требуется повторный вход через Microsoft");
        }

        if (string.IsNullOrWhiteSpace(refreshToken))
            return AuthResult.Fail("Требуется повторный вход через Microsoft");

        try
        {
            var gameAccount = CreateGameAccount(account, refreshToken, loginHint);
            var session = await _loginHandler.AuthenticateSilently(gameAccount, cancellationToken).ConfigureAwait(false);

            var result = ToStoredAccount(gameAccount, session) with
            {
                Id = account.Id,
                ProviderId = Id
            };

            // The library may rotate only the access token; an empty refresh token would make the next
            // silent refresh impossible, so the previous one is kept.
            if (string.IsNullOrWhiteSpace(result.RefreshToken))
                result = result with { RefreshToken = account.RefreshToken };

            // Keep the old profile data if the silent flow did not refresh it.
            if (string.IsNullOrWhiteSpace(result.Username))
                result = result with { Username = account.Username };
            if (string.IsNullOrWhiteSpace(result.Uuid))
                result = result with { Uuid = account.Uuid };

            return AuthResult.Ok(result);
        }
        catch (OperationCanceledException)
        {
            return AuthResult.Fail("Обновление сессии отменено");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Microsoft silent refresh failed for {Account}", account.Id);
            return AuthResult.Fail("Требуется повторный вход через Microsoft");
        }
    }

    /// <summary>Builds the launch session (MSession) for the given account.</summary>
    public async Task<MSession?> CreateSessionAsync(StoredAccount account, CancellationToken cancellationToken)
    {
        var (refreshToken, loginHint) = ReadPayload(account);
        if (string.IsNullOrWhiteSpace(refreshToken))
            return null;

        try
        {
            var gameAccount = CreateGameAccount(account, refreshToken, loginHint);
            return await _loginHandler.AuthenticateSilently(gameAccount, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Microsoft session creation failed for {Account}", account.Id);
            return null;
        }
    }

    private static (string? RefreshToken, string? LoginHint) ReadPayload(StoredAccount account)
    {
        if (string.IsNullOrWhiteSpace(account.TokenPayload))
            return (account.RefreshToken, null);

        try
        {
            var payload = JsonNode.Parse(account.TokenPayload)?.AsObject();
            return (
                payload?["RefreshToken"]?.GetValue<string>() ?? account.RefreshToken,
                payload?["LoginHint"]?.GetValue<string>());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return (account.RefreshToken, null);
        }
    }

    private static JEGameAccount CreateGameAccount(StoredAccount account, string refreshToken, string? loginHint)
    {
        var storage = new InMemorySessionStorage();
        storage.Set(MicrosoftOAuthSessionSource.KeyName, new MicrosoftOAuthResponse
        {
            RefreshToken = refreshToken,
            AccessToken = account.AccessToken ?? string.Empty
        });

        if (!string.IsNullOrWhiteSpace(loginHint))
            storage.Set(MicrosoftOAuthLoginHintSource.KeyName, loginHint);

        return JEGameAccount.FromSessionStorage(storage);
    }

    private StoredAccount ToStoredAccount(JEGameAccount account, MSession session)
    {
        var profile = account.Profile;
        var skin = profile?.Skins?.FirstOrDefault()?.Url;

        var refreshToken = ReadRefreshToken(account);
        var payload = JsonSerializer.Serialize(new MicrosoftTokenPayload
        {
            RefreshToken = refreshToken,
            LoginHint = profile?.Username
        });

        return new StoredAccount(
            Id: Guid.NewGuid().ToString("N"),
            ProviderId: Id,
            Username: profile?.Username ?? session.Username ?? string.Empty,
            Uuid: profile?.UUID ?? session.UUID ?? string.Empty,
            AccessToken: account.Token?.AccessToken ?? session.AccessToken,
            RefreshToken: refreshToken,
            ExpiresAt: account.Token?.ExpiresOn is { } expires ? new DateTimeOffset(expires, TimeSpan.Zero) : null,
            SkinUrl: skin,
            TokenPayload: payload);
    }

    /// <summary>The library keeps the OAuth response (with the refresh token) in the account's session storage.</summary>
    private static string? ReadRefreshToken(JEGameAccount account)
    {
        if (account.SessionStorage.TryGetValue<MicrosoftOAuthResponse>(MicrosoftOAuthSessionSource.KeyName, out var response) &&
            !string.IsNullOrWhiteSpace(response?.RefreshToken))
        {
            return response.RefreshToken;
        }

        return null;
    }

    private sealed class MicrosoftTokenPayload
    {
        public string? RefreshToken { get; set; }

        public string? LoginHint { get; set; }
    }
}
