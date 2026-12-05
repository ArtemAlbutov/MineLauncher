namespace MineLauncher.Core.Modrinth;

/// <summary>
/// Everything a catalog page needs to be requested. The view model fills it from the selected build and tab;
/// the service turns it into a Modrinth query.
/// </summary>
public sealed record CatalogSearchRequest(
    string Query,
    string ProjectType,
    string? Category,
    string SortIndex,
    string McVersion,
    string? ModpackLoader,
    int PageSize = CatalogSearchService.DefaultPageSize);

/// <summary>One page after the client-side rules (type match, no duplicates) have been applied.</summary>
/// <param name="TotalHits">Modrinth's total for the query; drives "load more".</param>
public sealed record CatalogSearchPage(IReadOnlyList<ModrinthSearchHit> Hits, int TotalHits);

/// <summary>
/// Catalog search rules that are easy to get wrong and must not live in the view model: which loader filter
/// applies to a tab, which hits belong to the open tab, and deduplicating projects across pages.
/// </summary>
public sealed class CatalogSearchService
{
    /// <summary>Modrinth's default page size; "load more" appends the next page.</summary>
    public const int DefaultPageSize = 20;

    private readonly ModrinthClient _client;

    public CatalogSearchService(ModrinthClient client)
        => _client = client ?? throw new ArgumentNullException(nameof(client));

    /// <summary>
    /// Mods are filtered by loader; resource packs and shaders are not published per loader ("iris"/"optifine"/
    /// "minecraft"), so only the game version narrows those searches. Vanilla is not a Modrinth category and
    /// would return zero hits for every vanilla build.
    /// </summary>
    public static string? LoaderFilter(string? projectType, string? modpackLoader)
    {
        if (!string.Equals(projectType?.Trim(), ModrinthProjectTypes.Mod, StringComparison.OrdinalIgnoreCase))
            return null;

        var loader = modpackLoader?.Trim();
        if (string.IsNullOrWhiteSpace(loader) ||
            string.Equals(loader, "vanilla", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return loader;
    }

    /// <summary>
    /// Fetches one page for <paramref name="request"/> and applies the catalog rules: only hits of the open
    /// project type, and never a project that is already on screen or listed in
    /// <paramref name="knownProjectIds"/> (Modrinth can repeat a project across pages).
    /// </summary>
    public async Task<CatalogSearchPage> FetchPageAsync(
        CatalogSearchRequest request,
        int offset,
        IReadOnlyCollection<string>? knownProjectIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var results = await _client.SearchAsync(
            request.Query,
            request.McVersion,
            LoaderFilter(request.ProjectType, request.ModpackLoader),
            string.IsNullOrWhiteSpace(request.Category) ? null : request.Category,
            Math.Max(0, offset),
            request.PageSize,
            request.SortIndex,
            request.ProjectType,
            cancellationToken).ConfigureAwait(false);

        var known = new HashSet<string>(knownProjectIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var hits = new List<ModrinthSearchHit>(results.Hits.Count);

        foreach (var hit in results.Hits)
        {
            if (!CatalogSemantics.MatchesHit(hit, request.ProjectType) || !known.Add(hit.ProjectId))
                continue;

            hits.Add(hit);
        }

        return new CatalogSearchPage(hits, results.TotalHits);
    }
}