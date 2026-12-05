using System.Net;
using System.Text;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.App.ViewModels;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Modrinth;

namespace MineLauncher.App.Tests;

/// <summary>
/// End-to-end of the catalog commands against a stub Modrinth: the view model must render only the hits of the
/// open tab, and "load more" must append the next page without duplicating a project.
/// </summary>
public sealed class CatalogSearchIntegrationTests
{
    private const string FirstPage = """
        {
          "hits": [
            { "project_id": "a", "project_type": "mod", "title": "A" },
            { "project_id": "b", "project_type": "shader", "title": "B" }
          ],
          "offset": 0, "limit": 20, "total_hits": 3
        }
        """;

    private const string NextPage = """
        {
          "hits": [
            { "project_id": "a", "project_type": "mod", "title": "A again" },
            { "project_id": "c", "project_type": "mod", "title": "C" }
          ],
          "offset": 1, "limit": 20, "total_hits": 3
        }
        """;

    private static ModsCatalogViewModel CreateViewModel(Func<Uri, string> respond)
    {
        var http = new HttpClient(new RoutingHandler(respond));
        var client = new ModrinthClient(http, "test-agent");
        var installer = new ModInstaller(client, new HttpClient(new RoutingHandler(respond)), NullLogger<ModInstaller>.Instance);
        return new ModsCatalogViewModel(client, installer);
    }

    private static ModpackManifest Manifest() => new(
        Name: "My Build",
        Source: "custom",
        VersionId: "1.0.0",
        McVersion: "1.21.1",
        Loader: "fabric",
        LoaderVersion: "0.16.9",
        LaunchVersionName: "fabric-loader-0.16.9-1.21.1",
        FolderName: "my-build",
        OriginalFileName: "my-build.zip",
        ImportedAt: DateTimeOffset.UtcNow,
        Junction: false,
        CopyFallback: false,
        FilesOk: 0,
        FilesFailed: 0);

    private static string Respond(Uri uri)
    {
        if (uri.AbsolutePath.Contains("tag/category", StringComparison.Ordinal))
            return "[]";

        var query = Uri.UnescapeDataString(uri.Query);
        return query.Contains("offset=1", StringComparison.Ordinal) ? NextPage : FirstPage;
    }

    [AvaloniaFact]
    public async Task Search_ShowsOnlyHitsOfTheOpenTab()
    {
        var vm = CreateViewModel(Respond);
        vm.SetModpack(Manifest());

        await vm.SearchCommand.ExecuteAsync(null);

        var card = Assert.Single(vm.Results);
        Assert.Equal("a", card.ProjectId);
        Assert.True(vm.HasResults);
    }

    [AvaloniaFact]
    public async Task LoadMore_AppendsNextPageWithoutDuplicates()
    {
        var vm = CreateViewModel(Respond);
        vm.SetModpack(Manifest());
        await vm.SearchCommand.ExecuteAsync(null);

        Assert.True(vm.HasMoreResults);
        Assert.True(vm.LoadMoreCommand.CanExecute(null));

        await vm.LoadMoreCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "a", "c" }, vm.Results.Select(r => r.ProjectId));
    }

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly Func<Uri, string> _respond;

        public RoutingHandler(Func<Uri, string> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_respond(request.RequestUri!), Encoding.UTF8, "application/json")
            });
    }
}