using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MineLauncher.Core.Auth;

/// <summary>
/// Downloads and caches the authlib-injector java agent required to launch Ely.by sessions.
/// The version is never hardcoded: it is read from the artifact manifest and the JAR is re-hashed on every start.
/// </summary>
public sealed class AuthlibInjector
{
    private const string ManifestUrl = "https://authlib-injector.yushi.moe/artifact/latest.json";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AuthlibInjector> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public AuthlibInjector(IHttpClientFactory httpClientFactory, string? cacheDirectory = null, ILogger<AuthlibInjector>? logger = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger ?? NullLogger<AuthlibInjector>.Instance;
        CacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory) ? GetDefaultCacheDirectory() : cacheDirectory;
    }

    public string CacheDirectory { get; }

    public static string GetDefaultCacheDirectory()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ".minelauncher",
            "libraries",
            "ely");

    /// <summary>Returns the path of a verified JAR, or null with a human readable reason (never throws).</summary>
    public async Task<AuthlibInjectorResult> EnsureAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var client = _httpClientFactory.CreateClient(ElyHttp.ClientName);

            AuthlibArtifact? artifact;
            try
            {
                using var response = await client.GetAsync(ManifestUrl, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return AuthlibInjectorResult.Fail($"сервер вернул HTTP {(int)response.StatusCode}");

                artifact = await response.Content.ReadFromJsonAsync<AuthlibArtifact>(ElyHttp.JsonOptions, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or System.Net.Http.HttpIOException)
            {
                _logger.LogWarning(ex, "authlib-injector manifest request failed");
                return AuthlibInjectorResult.Fail("не удалось получить манифест authlib-injector");
            }

            if (artifact is null ||
                !IsValidVersion(artifact.Version) ||
                string.IsNullOrWhiteSpace(artifact.DownloadUrl) ||
                string.IsNullOrWhiteSpace(artifact.Checksums?.Sha256))
            {
                return AuthlibInjectorResult.Fail("манифест authlib-injector некорректен");
            }

            Directory.CreateDirectory(CacheDirectory);
            var jarPath = Path.Combine(CacheDirectory, $"authlib-injector-{artifact.Version}.jar");

            // Checked above, copied into locals so the compiler keeps the non-null proof across awaits.
            var expectedSha256 = artifact.Checksums!.Sha256!;
            var downloadUrl = artifact.DownloadUrl!;
            var version = artifact.Version!;

            // Already cached and intact: no network download at all.
            if (File.Exists(jarPath) && string.Equals(await ComputeSha256Async(jarPath, cancellationToken).ConfigureAwait(false),
                    expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return AuthlibInjectorResult.Ok(jarPath, version);
            }

            var tempPath = jarPath + ".download";
            try
            {
                using (var response = await client
                           .GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                           .ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                        return AuthlibInjectorResult.Fail($"не удалось скачать authlib-injector: HTTP {(int)response.StatusCode}");

                    await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                    await using (var target = File.Create(tempPath))
                    {
                        await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                    }
                }

                var actualHash = await ComputeSha256Async(tempPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(tempPath);
                    _logger.LogWarning("authlib-injector sha256 mismatch: expected {Expected}, got {Actual}", expectedSha256, actualHash);
                    return AuthlibInjectorResult.Fail("скачанный authlib-injector не прошёл проверку sha256");
                }

                File.Move(tempPath, jarPath, overwrite: true);
                return AuthlibInjectorResult.Ok(jarPath, version);
            }
            catch (OperationCanceledException)
            {
                TryDelete(tempPath);
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or System.Net.Http.HttpIOException)
            {
                TryDelete(tempPath);
                _logger.LogWarning(ex, "authlib-injector download failed");
                return AuthlibInjectorResult.Fail("не удалось скачать authlib-injector");
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsValidVersion(string? version)
        => !string.IsNullOrWhiteSpace(version)
           && version.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_');

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed record AuthlibArtifact(
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("download_url")] string? DownloadUrl,
        [property: JsonPropertyName("checksums")] AuthlibChecksums? Checksums);

    private sealed record AuthlibChecksums(
        [property: JsonPropertyName("sha256")] string? Sha256);
}

/// <summary>Result of <see cref="AuthlibInjector.EnsureAsync"/>: a verified JAR path or a failure reason for the UI.</summary>
public sealed record AuthlibInjectorResult(string? JarPath, string? Version, string? Error)
{
    public static AuthlibInjectorResult Ok(string jarPath, string version) => new(jarPath, version, null);

    public static AuthlibInjectorResult Fail(string error) => new(null, null, error);
}
