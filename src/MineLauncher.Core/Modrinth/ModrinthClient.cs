using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.Core.Modpacks;

namespace MineLauncher.Core.Modrinth;

/// <summary>
/// Minimal Modrinth v2 client. 404 means "not found" and is returned as <c>null</c>;
/// everything else is wrapped in <see cref="ModrinthException"/>. Server errors (5xx) and timeouts
/// are retried twice with a short pause, client errors (4xx) are not.
/// </summary>
public sealed class ModrinthClient
{
    private static readonly TimeSpan[] RetryDelays = { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) };

    /// <summary>Pause before each per-project fallback request during an update check (rate limit is 300/min).</summary>
    private static readonly TimeSpan FallbackLookupDelay = TimeSpan.FromMilliseconds(100);

    private readonly HttpClient _httpClient;
    private readonly ILogger<ModrinthClient> _logger;

    public ModrinthClient(HttpClient httpClient, string? userAgent = null, ILogger<ModrinthClient>? logger = null)
    {
        _httpClient = httpClient;
        _logger = logger ?? NullLogger<ModrinthClient>.Instance;

        if (_httpClient.BaseAddress is null)
            _httpClient.BaseAddress = new Uri("https://api.modrinth.com/v2/");

        // Modrinth asks every client to identify itself; a generic library UA is not accepted well.
        // TryAddWithoutValidation: a hand-written launcher.json value with an illegal character must not crash
        // the launcher at startup (ParseAdd throws FormatException).
        _httpClient.DefaultRequestHeaders.Remove("User-Agent");
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            string.IsNullOrWhiteSpace(userAgent) ? LauncherVersion.UserAgent : userAgent);
    }

    /// <summary><c>GET /version/{id}</c>. Returns <c>null</c> for an unknown version.</summary>
    public Task<ModrinthVersion?> GetVersionAsync(string versionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(versionId))
            return Task.FromResult<ModrinthVersion?>(null);

        return GetAsync<ModrinthVersion>($"version/{Uri.EscapeDataString(versionId)}", cancellationToken);
    }

    /// <summary><c>GET /project/{id|slug}</c>. Returns <c>null</c> for an unknown project.</summary>
    public Task<ModrinthProject?> GetProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return Task.FromResult<ModrinthProject?>(null);

        return GetAsync<ModrinthProject>($"project/{Uri.EscapeDataString(projectId)}", cancellationToken);
    }

    /// <summary>
    /// <c>GET /search</c>: searches projects of the given type (<see cref="ModrinthProjectTypes"/>). Facets are ORed
    /// inside one group (<c>["versions:1.20.1","versions:1.20.2"]</c>), while groups are ANDed
    /// (project type AND version AND loader AND category).
    /// </summary>
    public async Task<ModrinthSearchResults> SearchAsync(
        string query,
        string? mcVersion = null,
        string? loader = null,
        string? category = null,
        int offset = 0,
        int limit = 20,
        string sortBy = "relevance",
        string projectType = ModrinthProjectTypes.Mod,
        CancellationToken cancellationToken = default)
    {
        var facets = new List<string>();

        // Strict project type: without it a shader search also returns resource packs that are tagged as both.
        if (!string.IsNullOrWhiteSpace(projectType))
            facets.Add(Facet("project_type", projectType));

        if (!string.IsNullOrWhiteSpace(loader))
            facets.Add(Facet("categories", loader));

        if (!string.IsNullOrWhiteSpace(category))
            facets.Add(Facet("categories", category));

        if (!string.IsNullOrWhiteSpace(mcVersion))
            facets.Add(Facet("versions", mcVersion));

        var url = $"search?query={Uri.EscapeDataString(query ?? string.Empty)}"
                  + $"&index={Uri.EscapeDataString(sortBy)}"
                  + $"&offset={Math.Max(0, offset)}"
                  + $"&limit={Math.Clamp(limit, 1, 100)}";

        if (facets.Count > 0)
            url += $"&facets={Uri.EscapeDataString("[" + string.Join(",", facets) + "]")}";

        return await GetAsync<ModrinthSearchResults>(url, cancellationToken).ConfigureAwait(false)
               ?? new ModrinthSearchResults();
    }

    /// <summary>
    /// <c>GET /project/{id}/version</c> filtered by game version and loader, newest first.
    /// An empty answer for a filtered request falls back to the same game version without the loader.
    /// </summary>
    public async Task<IReadOnlyList<ModrinthVersion>> GetProjectVersionsAsync(
        string projectId,
        string? mcVersion = null,
        string? loader = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return Array.Empty<ModrinthVersion>();

        var url = $"project/{Uri.EscapeDataString(projectId)}/version";
        var versions = await QueryVersionsAsync(url, mcVersion, loader, cancellationToken).ConfigureAwait(false);

        // Resource packs and shaders are not published under the mod loader ("iris"/"optifine"/"minecraft"),
        // so a loader filter there answers with an empty list: the newest compatible version is what matters.
        if (versions.Count == 0 && !string.IsNullOrWhiteSpace(loader))
            versions = await QueryVersionsAsync(url, mcVersion, null, cancellationToken).ConfigureAwait(false);

        return versions;
    }

    private async Task<IReadOnlyList<ModrinthVersion>> QueryVersionsAsync(
        string url,
        string? mcVersion,
        string? loader,
        CancellationToken cancellationToken)
    {
        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(loader))
            filters.Add($"loaders={Uri.EscapeDataString("[\"" + loader + "\"]")}");
        if (!string.IsNullOrWhiteSpace(mcVersion))
            filters.Add($"game_versions={Uri.EscapeDataString("[\"" + mcVersion + "\"]")}");

        var fullUrl = filters.Count > 0 ? url + "?" + string.Join("&", filters) : url;
        var versions = await GetAsync<List<ModrinthVersion>>(fullUrl, cancellationToken).ConfigureAwait(false);
        return versions ?? (IReadOnlyList<ModrinthVersion>)Array.Empty<ModrinthVersion>();
    }

    /// <summary><c>GET /team/{id}/members</c>: resolve the owner of a project into a display name.</summary>
    public async Task<string?> GetTeamOwnerAsync(string teamId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teamId))
            return null;

        var members = await GetAsync<List<ModrinthTeamMember>>($"team/{Uri.EscapeDataString(teamId)}/members", cancellationToken)
            .ConfigureAwait(false);

        var owner = members?
            .OrderByDescending(m => string.Equals(m.Role, "Owner", StringComparison.OrdinalIgnoreCase))
            .ThenBy(m => m.Ordering)
            .FirstOrDefault();

        return owner?.User.Name is { Length: > 0 } name ? name : owner?.User.Username;
    }

    /// <summary><c>GET /tag/category</c>: all categories, optionally narrowed to one project type.</summary>
    public async Task<IReadOnlyList<ModrinthCategory>> GetCategoriesAsync(
        string? projectType = null,
        CancellationToken cancellationToken = default)
    {
        var categories = await GetAsync<List<ModrinthCategory>>("tag/category", cancellationToken).ConfigureAwait(false)
                         ?? new List<ModrinthCategory>();

        if (string.IsNullOrWhiteSpace(projectType))
            return categories;

        return categories
            .Where(c => string.Equals(c.ProjectType, projectType, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// <c>POST /version_files/update</c>: the newest version of every installed project that still matches the
    /// build's Minecraft version (and loader, for mods). Installed files are matched by their SHA-1, so a renamed
    /// jar is still recognized; entries written by older builds without a hash fall back to one project request.
    /// </summary>
    /// <returns>Only projects whose newest version differs from the installed one.</returns>
    public async Task<IReadOnlyList<ModUpdate>> CheckUpdatesAsync(
        IReadOnlyList<InstalledMod> installedMods,
        string mcVersion,
        string loader,
        CancellationToken cancellationToken = default)
    {
        var candidates = installedMods
            .Where(m => !m.IsLocalFile && !string.IsNullOrWhiteSpace(m.ProjectId))
            .GroupBy(m => m.ProjectId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(m => m.FileName, StringComparer.OrdinalIgnoreCase).First())
            .ToList();

        if (candidates.Count == 0)
            return Array.Empty<ModUpdate>();

        var result = new Dictionary<string, ModUpdate>(StringComparer.OrdinalIgnoreCase);
        var answered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Resource packs and shaders are not published per mod loader ("minecraft"/"iris"/"optifine"), so the
        // loader facet is only sent for mods. Two bulk requests at most, whatever the folder contains.
        foreach (var group in candidates.GroupBy(IsLoaderSpecific))
        {
            // Two projects may publish the very same file (a fork, a re-upload): a duplicate hash must not
            // throw and kill the whole update check.
            var byHash = new Dictionary<string, InstalledMod>(StringComparer.Ordinal);
            foreach (var mod in group.Where(m => m.HasSha1))
                byHash.TryAdd(mod.Sha1!.Trim().ToLowerInvariant(), mod);

            if (byHash.Count == 0)
                continue;

            var loaderFilter = group.Key && !string.IsNullOrWhiteSpace(loader) &&
                               !string.Equals(loader, "vanilla", StringComparison.OrdinalIgnoreCase)
                ? loader
                : null;

            var answers = await QueryUpdatedVersionsAsync(byHash.Keys, loaderFilter, mcVersion, cancellationToken)
                .ConfigureAwait(false);

            foreach (var (hash, version) in answers)
            {
                // The request lowercases the hashes; a registry written with uppercase SHA-1 must still match.
                if (!byHash.TryGetValue(hash, out var installed))
                    continue;

                answered.Add(installed.ProjectId);
                var update = BuildUpdate(installed, version);
                if (update is not null)
                    result[installed.ProjectId] = update;
            }
        }

        // Older registries carry no hash: one request per such project, newest compatible version first.
        foreach (var installed in candidates.Where(m => !answered.Contains(m.ProjectId)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The API allows ~300 requests a minute; a build of a hundred hash-less entries used to fire
            // all of them back to back, which ends in 429 and a check that reports nothing.
            await Task.Delay(FallbackLookupDelay, cancellationToken).ConfigureAwait(false);

            var versions = await GetProjectVersionsAsync(
                    installed.ProjectId,
                    mcVersion,
                    IsLoaderSpecific(installed) && !string.Equals(loader, "vanilla", StringComparison.OrdinalIgnoreCase)
                        ? loader
                        : null,
                    cancellationToken)
                .ConfigureAwait(false);

            var update = versions.Count > 0 ? BuildUpdate(installed, versions[0]) : null;
            if (update is not null)
                result[installed.ProjectId] = update;
        }

        _logger.LogInformation(
            "Update check for {Count} installed projects: {Updates} updates available",
            candidates.Count, result.Count);

        return result.Values
            .OrderBy(u => u.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static bool IsLoaderSpecific(InstalledMod mod)
        => string.IsNullOrWhiteSpace(mod.ProjectType) ||
           string.Equals(mod.ProjectType, ModrinthProjectTypes.Mod, StringComparison.OrdinalIgnoreCase);

    /// <summary>An update exists only when Modrinth answered with a version other than the installed one.</summary>
    private static ModUpdate? BuildUpdate(InstalledMod installed, ModrinthVersion version)
    {
        if (string.Equals(version.Id, installed.VersionId, StringComparison.OrdinalIgnoreCase))
            return null;

        var file = version.Files.FirstOrDefault(f => f.Primary) ?? version.Files.FirstOrDefault();
        return file is null ? null : new ModUpdate(installed, version, file);
    }

    private async Task<Dictionary<string, ModrinthVersion>> QueryUpdatedVersionsAsync(
        IEnumerable<string> sha1Hashes,
        string? loader,
        string? mcVersion,
        CancellationToken cancellationToken)
    {
        var hashes = sha1Hashes
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (hashes.Count == 0)
            return new Dictionary<string, ModrinthVersion>(StringComparer.OrdinalIgnoreCase);

        var body = new Dictionary<string, object>
        {
            ["hashes"] = hashes,
            ["algorithm"] = "sha1"
        };

        if (!string.IsNullOrWhiteSpace(loader))
            body["loaders"] = new[] { loader };

        if (!string.IsNullOrWhiteSpace(mcVersion))
            body["game_versions"] = new[] { mcVersion };

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "version_files/update")
                {
                    Content = JsonContent.Create(body)
                };

                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if ((int)response.StatusCode >= 500 && attempt < RetryDelays.Length)
                    {
                        await Task.Delay(RetryDelays[attempt], cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    throw new ModrinthException(
                        $"Modrinth вернул ошибку {(int)response.StatusCode} для version_files/update");
                }

                var answer = await response.Content
                    .ReadFromJsonAsync<Dictionary<string, ModrinthVersion>>(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                return new Dictionary<string, ModrinthVersion>(
                    answer ?? new Dictionary<string, ModrinthVersion>(),
                    StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                if (attempt < RetryDelays.Length && ex is not JsonException)
                {
                    await Task.Delay(RetryDelays[attempt], cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new ModrinthException($"Нет связи с Modrinth: {ex.Message}", ex);
            }
        }
    }

    private static string Facet(string kind, string value)
        => "[\"" + kind + ":" + value.Replace("\"", string.Empty) + "\"]";

    /// <summary>
    /// <c>GET /version_file/{hash}?algorithm=sha1</c>: the version a file belongs to.
    /// Returns <c>null</c> when Modrinth does not know the file.
    /// </summary>
    public Task<ModrinthVersionFile?> GetVersionFileByHashAsync(string sha1, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sha1))
            return Task.FromResult<ModrinthVersionFile?>(null);

        // The answer is a whole version object: the artifact lives in its files[], the project and version
        // ids at the top level. Deserializing it as a lone file would lose all of that.
        var version = GetAsync<ModrinthVersion>(
            $"version_file/{Uri.EscapeDataString(sha1)}?algorithm=sha1",
            cancellationToken);

        return MapAsync(version, sha1, cancellationToken);
    }

    private static async Task<ModrinthVersionFile?> MapAsync(
        Task<ModrinthVersion?> versionTask,
        string sha1,
        CancellationToken cancellationToken)
    {
        var version = await versionTask.ConfigureAwait(false);
        if (version is null)
            return null;

        var file = version.Files.FirstOrDefault(f =>
                       string.Equals(f.Hashes.Sha1, sha1, StringComparison.OrdinalIgnoreCase))
                   ?? version.Files.FirstOrDefault();

        return file is null
            ? null
            : file with { ProjectId = version.ProjectId, VersionId = version.Id };
    }

    /// <summary>
    /// <c>POST /version_files</c> with a body of hashes: one request resolves many local files at once.
    /// The answer maps <c>sha1 → version</c> (the whole version object); hashes Modrinth does not know are
    /// simply missing from it. The project and version ids are filled in on the returned file.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, ModrinthVersionFile>> GetVersionFilesAsync(
        IEnumerable<string> sha1Hashes,
        CancellationToken cancellationToken = default)
    {
        var hashes = sha1Hashes
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (hashes.Count == 0)
            return new Dictionary<string, ModrinthVersionFile>(StringComparer.Ordinal);

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "version_files")
                {
                    Content = JsonContent.Create(new { hashes = hashes, algorithm = "sha1" })
                };

                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if ((int)response.StatusCode >= 500 && attempt < RetryDelays.Length)
                    {
                        await Task.Delay(RetryDelays[attempt], cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    throw new ModrinthException($"Modrinth вернул ошибку {(int)response.StatusCode} для version_files");
                }

                var answer = await response.Content
                    .ReadFromJsonAsync<Dictionary<string, ModrinthVersion>>(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                var result = new Dictionary<string, ModrinthVersionFile>(StringComparer.OrdinalIgnoreCase);
                foreach (var (hash, version) in answer ?? new Dictionary<string, ModrinthVersion>())
                {
                    if (version is null)
                        continue;

                    var file = version.Files.FirstOrDefault(f =>
                                   string.Equals(f.Hashes.Sha1, hash, StringComparison.OrdinalIgnoreCase))
                               ?? version.Files.FirstOrDefault();

                    if (file is not null)
                        result[hash] = file with { ProjectId = version.ProjectId, VersionId = version.Id };
                }

                return result;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                if (attempt < RetryDelays.Length && ex is not JsonException)
                {
                    await Task.Delay(RetryDelays[attempt], cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new ModrinthException($"Нет связи с Modrinth: {ex.Message}", ex);
            }
        }
    }

    private async Task<T?> GetAsync<T>(string relativeUrl, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var response = await _httpClient
                    .GetAsync(relativeUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotFound)
                    return null;

                if (!response.IsSuccessStatusCode)
                {
                    if ((int)response.StatusCode >= 500 && attempt < RetryDelays.Length)
                    {
                        _logger.LogWarning("Modrinth {Url} returned {Status}, retrying", relativeUrl, (int)response.StatusCode);
                        await Task.Delay(RetryDelays[attempt], cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    throw new ModrinthException(
                        $"Modrinth вернул ошибку {(int)response.StatusCode} для {relativeUrl}");
                }

                var result = await response.Content
                    .ReadFromJsonAsync<T>(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                return result;
            }
            catch (TimeoutException ex) when (attempt < RetryDelays.Length)
            {
                _logger.LogWarning(ex, "Modrinth {Url} timed out, retrying", relativeUrl);
                await Task.Delay(RetryDelays[attempt], cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempt < RetryDelays.Length && IsTimeout(ex))
            {
                _logger.LogWarning(ex, "Modrinth {Url} timed out, retrying", relativeUrl);
                await Task.Delay(RetryDelays[attempt], cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException)
            {
                throw new ModrinthException($"Нет связи с Modrinth: {ex.Message}", ex);
            }
        }
    }

    private static bool IsTimeout(HttpRequestException ex)
        => ex.InnerException is TimeoutException ||
           ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError;
}
