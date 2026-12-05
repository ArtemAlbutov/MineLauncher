using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.Core.Auth;
using MineLauncher.Core.Configuration;

namespace MineLauncher.Core.Skins;

/// <summary>
/// Skins for Microsoft accounts through the Minecraft services API:
/// <c>GET /minecraft/profile</c> and <c>POST /minecraft/profile/skins</c>.
/// </summary>
public sealed class MicrosoftSkinProvider : ISkinProvider
{
    private const string ProfileUrl = "https://api.minecraftservices.com/minecraft/profile";
    private const string UploadUrl = "https://api.minecraftservices.com/minecraft/profile/skins";
    private static readonly string UserAgent = LauncherVersion.UserAgent;

    private readonly MicrosoftAuthProvider _auth;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<MicrosoftSkinProvider> _logger;

    public MicrosoftSkinProvider(
        MicrosoftAuthProvider auth,
        IHttpClientFactory httpClientFactory,
        ILogger<MicrosoftSkinProvider>? logger = null)
    {
        _auth = auth;
        _httpClientFactory = httpClientFactory;
        _logger = logger ?? NullLogger<MicrosoftSkinProvider>.Instance;
    }

    public string ProviderId => "microsoft";

    /// <summary>The upload endpoint needs a game token: the account must be logged in.</summary>
    public bool CanUpload => true;

    public string? UploadHint => null;

    public async Task<byte[]?> GetSkinPngAsync(StoredAccount account, CancellationToken cancellationToken = default)
    {
        try
        {
            var session = await _auth.CreateSessionAsync(account, cancellationToken).ConfigureAwait(false);
            if (session is null || string.IsNullOrWhiteSpace(session.AccessToken))
                return null;

            var client = _httpClientFactory.CreateClient(nameof(MicrosoftSkinProvider));
            using var request = CreateAuthorized(HttpMethod.Get, ProfileUrl, session.AccessToken);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var profile = await response.Content.ReadFromJsonAsync<MinecraftProfile>(cancellationToken).ConfigureAwait(false);
            var skinUrl = profile?.Skins?
                .FirstOrDefault(s => string.Equals(s.State, "ACTIVE", StringComparison.OrdinalIgnoreCase))?.Url;
            if (string.IsNullOrWhiteSpace(skinUrl))
                return null;

            using var skinResponse = await client.GetAsync(skinUrl, cancellationToken).ConfigureAwait(false);
            if (!skinResponse.IsSuccessStatusCode)
                return null;

            return await SkinResponseReader.ReadLimitedAsync(
                skinResponse, SkinImageValidator.MaxSizeBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            // A missing skin is not an error: the UI falls back to Steve/Alex.
            _logger.LogDebug(ex, "Microsoft skin download failed");
            return null;
        }
    }

    public async Task<SkinUploadResult> UploadSkinAsync(
        StoredAccount account,
        byte[] png,
        SkinVariant variant,
        CancellationToken cancellationToken = default)
    {
        if (!SkinImageValidator.IsValid(png, out _, out _, out var validationError))
            return SkinUploadResult.Fail(validationError ?? "Некорректный файл скина");

        // Mojang rejects anything but a real 64x64 texture; legacy 64x32 files are upgraded, not refused.
        png = SkinRenderer.UpgradeToModern(png);

        try
        {
            var session = await _auth.CreateSessionAsync(account, cancellationToken).ConfigureAwait(false);
            if (session is null || string.IsNullOrWhiteSpace(session.AccessToken))
                return SkinUploadResult.Fail("Требуется повторный вход через Microsoft");

            var client = _httpClientFactory.CreateClient(nameof(MicrosoftSkinProvider));
            using var request = CreateAuthorized(HttpMethod.Post, UploadUrl, session.AccessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var content = new MultipartFormDataContent();
            var variantValue = variant == SkinVariant.Slim ? "slim" : "classic";
            content.Add(new StringContent(variantValue), "variant");

            var file = new ByteArrayContent(png);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            content.Add(file, "file", "skin.png");
            request.Content = content;

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return SkinUploadResult.Ok();

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return SkinUploadResult.Fail("Токен Minecraft отклонён, выполните повторный вход через Microsoft");

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return SkinUploadResult.Fail("Слишком много загрузок скина, попробуйте позже");

            var body = await SafeReadAsync(response, cancellationToken).ConfigureAwait(false);
            return SkinUploadResult.Fail($"Microsoft отклонил скин ({(int)response.StatusCode}){FormatDetails(body)}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Microsoft skin upload failed");
            return SkinUploadResult.Fail($"Не удалось загрузить скин: {ex.Message}");
        }
    }

    private static HttpRequestMessage CreateAuthorized(HttpMethod method, string url, string token)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        return request;
    }

    private static async Task<string?> SafeReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    private static string FormatDetails(string? body)
        => string.IsNullOrWhiteSpace(body) ? string.Empty : ": " + body.Trim();

    private sealed record MinecraftProfile
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("skins")]
        public IReadOnlyList<MinecraftSkin>? Skins { get; init; }
    }

    private sealed record MinecraftSkin
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("state")]
        public string? State { get; init; }

        [JsonPropertyName("url")]
        public string? Url { get; init; }

        [JsonPropertyName("variant")]
        public string? Variant { get; init; }
    }
}

/// <summary>
/// Skins for Ely.by accounts. Textures are served by the public skin system by nickname;
/// the skin-system API has no documented launcher upload endpoint, so uploading is disabled
/// instead of guessing one.
/// </summary>
public sealed class ElySkinProvider : ISkinProvider
{
    private const string SkinUrlFormat = "https://skinsystem.ely.by/skins/{0}.png";
    private static readonly string UserAgent = LauncherVersion.UserAgent;

    private readonly ElyAuthProvider _auth;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ElySkinProvider> _logger;

    public ElySkinProvider(
        ElyAuthProvider auth,
        IHttpClientFactory httpClientFactory,
        ILogger<ElySkinProvider>? logger = null)
    {
        _auth = auth;
        _httpClientFactory = httpClientFactory;
        _logger = logger ?? NullLogger<ElySkinProvider>.Instance;
    }

    public string ProviderId => "ely";

    public bool CanUpload => false;

    public string UploadHint => "Загрузка скина Ely.by через лончер недоступна, используйте сайт ely.by";

    /// <summary>Ely.by manages skins on its skin page; the launcher opens that page instead of uploading.</summary>
    public string? ProfilePageUrl => "https://ely.by/skins";

    public async Task<byte[]?> GetSkinPngAsync(StoredAccount account, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(account.Username))
            return null;

        try
        {
            var client = _httpClientFactory.CreateClient(nameof(ElySkinProvider));

            var url = string.Format(SkinUrlFormat, Uri.EscapeDataString(account.Username));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);

            var redirect = response.StatusCode is HttpStatusCode.MovedPermanently
                or HttpStatusCode.Found
                or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect;

            if (redirect && response.Headers.Location is { } location)
            {
                var target = location.IsAbsoluteUri
                    ? location
                    : new Uri(request.RequestUri!, location);

                if (string.Equals(target.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                    target = new UriBuilder(target) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;

                using var redirected = await client.GetAsync(target, cancellationToken).ConfigureAwait(false);
                if (!redirected.IsSuccessStatusCode)
                    return null;

                var redirectedBytes = await SkinResponseReader.ReadLimitedAsync(
                    redirected, SkinImageValidator.MaxSizeBytes, cancellationToken).ConfigureAwait(false);
                return redirectedBytes is not null && SkinImageValidator.IsValid(redirectedBytes, out _, out _, out _)
                    ? redirectedBytes
                    : null;
            }

            if (!response.IsSuccessStatusCode)
                return null;

            var bytes = await SkinResponseReader.ReadLimitedAsync(
                response, SkinImageValidator.MaxSizeBytes, cancellationToken).ConfigureAwait(false);
            return bytes is not null && SkinImageValidator.IsValid(bytes, out _, out _, out _) ? bytes : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Ely.by skin download failed for {User}", account.Username);
            return null;
        }
    }

    public Task<SkinUploadResult> UploadSkinAsync(
        StoredAccount account,
        byte[] png,
        SkinVariant variant,
        CancellationToken cancellationToken = default)
        => Task.FromResult(SkinUploadResult.Fail(UploadHint));
}

/// <summary>Offline accounts have no skin service: the UI draws Steve/Alex.</summary>
public sealed class OfflineSkinProvider : ISkinProvider
{
    public string ProviderId => "offline";

    public bool CanUpload => false;

    public string UploadHint => "У офлайн-аккаунта нет скина";

    public Task<byte[]?> GetSkinPngAsync(StoredAccount account, CancellationToken cancellationToken = default)
        => Task.FromResult<byte[]?>(null);

    public Task<SkinUploadResult> UploadSkinAsync(
        StoredAccount account,
        byte[] png,
        SkinVariant variant,
        CancellationToken cancellationToken = default)
        => Task.FromResult(SkinUploadResult.Fail(UploadHint));
}

/// <summary>Resolves the provider for an account and caches rendered previews in memory.</summary>
public sealed class SkinService
{
    /// <summary>Textures and avatars are small, but a long session must not keep every account forever.</summary>
    private const int MaxCacheEntries = 512;

    private readonly IReadOnlyList<ISkinProvider> _providers;
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missing = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public SkinService(IEnumerable<ISkinProvider> providers)
    {
        _providers = providers.ToList();
    }

    public ISkinProvider GetProvider(StoredAccount account)
        => _providers.FirstOrDefault(p => string.Equals(p.ProviderId, account.ProviderId, StringComparison.OrdinalIgnoreCase))
           ?? _providers.OfType<OfflineSkinProvider>().First();

    /// <summary>Returns the skin PNG for the account, or null when the account has none.</summary>
    public async Task<byte[]?> GetSkinPngAsync(StoredAccount account, CancellationToken cancellationToken = default)
    {
        var key = $"{account.Id}:{account.SkinUrl}";
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached))
                return cached;
            if (_missing.Contains(key))
                return null;
        }

        var png = await GetProvider(account).GetSkinPngAsync(account, cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            if (png is null)
            {
                _missing.Add(key);
            }
            else
            {
                TrimLocked();
                _cache[key] = png;
            }
        }

        return png;
    }

    /// <summary>Keeps the preview cache bounded: a full clear is cheaper than tracking usage per entry.</summary>
    private void TrimLocked()
    {
        if (_cache.Count + _missing.Count <= MaxCacheEntries)
            return;

        _cache.Clear();
        _missing.Clear();
    }

    /// <summary>Head avatar (PNG) or null. Rendering is cached next to the skin bytes.</summary>
    public async Task<byte[]?> GetHeadAvatarAsync(StoredAccount account, int size, CancellationToken cancellationToken = default)
    {
        var png = await GetSkinPngAsync(account, cancellationToken).ConfigureAwait(false);
        if (png is null)
            return null;

        var key = $"head{size}:{account.Id}";
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached))
                return cached;
        }

        byte[] rendered;
        try
        {
            rendered = SkinRenderer.RenderHead(png, size);
        }
        catch (Exception ex) when (ex is InvalidDataException or SixLabors.ImageSharp.UnknownImageFormatException or ArgumentException)
        {
            return null;
        }

        lock (_gate)
        {
            TrimLocked();
            _cache[key] = rendered;
        }

        return rendered;
    }

    /// <summary>Drops cached textures after an upload so the next request fetches the fresh skin.</summary>
    public void Invalidate(string accountId)
    {
        lock (_gate)
        {
            foreach (var key in _cache.Keys.Where(k => k.StartsWith(accountId + ":", StringComparison.Ordinal) || k.StartsWith("head", StringComparison.Ordinal) && k.EndsWith(":" + accountId, StringComparison.Ordinal)).ToList())
                _cache.Remove(key);

            foreach (var key in _missing.Where(k => k.StartsWith(accountId + ":", StringComparison.Ordinal)).ToList())
                _missing.Remove(key);
        }
    }
}

/// <summary>
/// Reads a skin body with a hard byte limit. A skin is at most a few KB, so a bigger answer is not a skin:
/// buffering it first (the old <c>ReadAsByteArrayAsync</c>) let a hostile or broken endpoint allocate
/// hundreds of megabytes before validation ever ran.
/// </summary>
internal static class SkinResponseReader
{
    public static async Task<byte[]?> ReadLimitedAsync(
        HttpResponseMessage response,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var declared = response.Content.Headers.ContentLength;
        if (declared is > 0 && declared.Value > maxBytes)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream(declared is > 0 ? (int)declared.Value : 0);
        var chunk = new byte[8192];

        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                return null;

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
