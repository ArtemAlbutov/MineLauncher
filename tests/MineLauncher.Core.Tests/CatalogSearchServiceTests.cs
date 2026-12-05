using System.Net;
using System.Text;
using MineLauncher.Core.Modrinth;

namespace MineLauncher.Core.Tests;

/// <summary>
/// The rules that turn a tab + build into a Modrinth query, and the client-side filtering of a page. These
/// used to be inline in the view model, where a wrong loader facet or a duplicate project was invisible.
/// </summary>
public sealed class CatalogSearchServiceTests
{
    private const string PageJson = """
        {
          "hits": [
            { "project_id": "a", "project_type": "mod", "title": "A" },
            { "project_id": "b", "project_type": "shader", "title": "B" },
            { "project_id": "a", "project_type": "mod", "title": "A duplicate" },
            { "project_id": "c", "project_type": "mod", "title": "C" },
            { "project_id": "d", "project_type": "resourcepack", "all_project_types": ["resourcepack", "shader"], "title": "D" }
          ],
          "offset": 0,
          "limit": 20,
          "total_hits": 42
        }
        """;

    private static (CatalogSearchService Service, RecordingHandler Handler) Create(string json = PageJson)
    {
        var handler = new RecordingHandler(json);
        var client = new ModrinthClient(new HttpClient(handler), "test-agent");
        return (new CatalogSearchService(client), handler);
    }

    private static CatalogSearchRequest Request(
        string projectType = ModrinthProjectTypes.Mod,
        string? loader = "fabric") => new(
            Query: "sodium",
            ProjectType: projectType,
            Category: null,
            SortIndex: "relevance",
            McVersion: "1.21.1",
            ModpackLoader: loader);

    [Theory]
    [InlineData(ModrinthProjectTypes.Mod, "fabric", "fabric")]
    [InlineData(ModrinthProjectTypes.Mod, "  Fabric  ", "Fabric")]
    [InlineData(ModrinthProjectTypes.Mod, "vanilla", null)]
    [InlineData(ModrinthProjectTypes.Mod, "VANILLA", null)]
    [InlineData(ModrinthProjectTypes.Mod, null, null)]
    [InlineData(ModrinthProjectTypes.Mod, "  ", null)]
    [InlineData(ModrinthProjectTypes.ResourcePack, "fabric", null)]
    [InlineData(ModrinthProjectTypes.Shader, "fabric", null)]
    public void LoaderFilter_AppliesOnlyToModsAndSkipsVanilla(string projectType, string? loader, string? expected)
        => Assert.Equal(expected, CatalogSearchService.LoaderFilter(projectType, loader));

    [Fact]
    public async Task FetchPage_KeepsOnlySelectedTypeAndSkipsKnownAndDuplicates()
    {
        var (service, _) = Create();

        var page = await service.FetchPageAsync(Request(), offset: 0, knownProjectIds: new[] { "c" });

        // "b" is a shader, the second "a" is a duplicate, "c" is already known.
        Assert.Equal(new[] { "a" }, page.Hits.Select(h => h.ProjectId));
        Assert.Equal(42, page.TotalHits);
    }

    [Fact]
    public async Task FetchPage_AcceptsHitsTaggedWithTheTypeInAllProjectTypes()
    {
        var (service, _) = Create();

        var page = await service.FetchPageAsync(
            Request(projectType: ModrinthProjectTypes.Shader),
            offset: 0);

        // "b" is a shader by its primary type; "d" is primarily a resource pack but also tagged as a shader.
        Assert.Equal(new[] { "b", "d" }, page.Hits.Select(h => h.ProjectId));
    }

    [Fact]
    public async Task FetchPage_SendsLoaderFacetForMods()
    {
        var (service, handler) = Create();

        await service.FetchPageAsync(Request(), offset: 0);

        var query = Uri.UnescapeDataString(handler.LastRequest!.Query);
        Assert.Contains("categories:fabric", query, StringComparison.Ordinal);
        Assert.Contains("project_type:mod", query, StringComparison.Ordinal);
        Assert.Contains("versions:1.21.1", query, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ModrinthProjectTypes.ResourcePack, "fabric")]
    [InlineData(ModrinthProjectTypes.Shader, "fabric")]
    [InlineData(ModrinthProjectTypes.Mod, "vanilla")]
    public async Task FetchPage_OmitsLoaderFacetForPacksAndVanilla(string projectType, string loader)
    {
        var (service, handler) = Create();

        await service.FetchPageAsync(Request(projectType, loader), offset: 0);

        var query = Uri.UnescapeDataString(handler.LastRequest!.Query);
        Assert.DoesNotContain("categories:fabric", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FetchPage_PassesOffsetAndClampsNegative()
    {
        var (service, handler) = Create();

        await service.FetchPageAsync(Request(), offset: -5);

        Assert.Contains("offset=0", handler.LastRequest!.Query, StringComparison.Ordinal);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly string _json;

        public RecordingHandler(string json) => _json = json;

        public Uri? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json")
            });
        }
    }
}