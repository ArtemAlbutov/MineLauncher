using System.Net;
using System.Text;
using System.Text.Json;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Modrinth;

namespace MineLauncher.Core.Tests;

public sealed class ModUpdateCheckTests
{
    [Fact]
    public async Task UpdateCheck_PostsSha1HashesAndReturnsOnlyNewerVersions()
    {
        var handler = new RoutingHandler(_ => Json(HttpStatusCode.OK, """
            {
              "aaa": {
                "id": "v3", "project_id": "p1", "name": "Mod A 3", "version_number": "3.0",
                "game_versions": ["1.21.1"], "loaders": ["fabric"],
                "files": [{
                  "url": "https://cdn.example/a-3.jar", "filename": "mod-a-3.jar", "primary": true,
                  "size": 10, "hashes": { "sha1": "new-a", "sha512": "new-a-512" }
                }],
                "dependencies": []
              },
              "bbb": {
                "id": "v2", "project_id": "p2", "name": "Mod B 2", "version_number": "2.0",
                "game_versions": ["1.21.1"], "loaders": ["fabric"],
                "files": [{
                  "url": "https://cdn.example/b-2.jar", "filename": "mod-b-2.jar", "primary": true,
                  "size": 10, "hashes": { "sha1": "same-b" }
                }],
                "dependencies": []
              }
            }
            """));

        using var http = new HttpClient(handler);
        var client = new ModrinthClient(http, "MineLauncher.Tests/1.0");

        var updates = await client.CheckUpdatesAsync(
            new[]
            {
                Mod("p1", "v1", "mod-a-1.jar", "aaa"),
                Mod("p2", "v2", "mod-b-2.jar", "bbb")
            },
            "1.21.1",
            "fabric");

        // p2 is already on the newest version the API answered: only p1 is an update.
        var update = Assert.Single(updates);
        Assert.Equal("p1", update.ProjectId);
        Assert.Equal("v3", update.VersionId);
        Assert.Equal("mod-a-3.jar", update.NewFileName);
        Assert.Equal("mod-a-1.jar", update.CurrentFileName);
        Assert.Equal("3.0", update.VersionNumber);

        var call = Assert.Single(handler.Calls);
        Assert.Equal("POST", call.Method);
        Assert.Equal("https://api.modrinth.com/v2/version_files/update", call.Url);

        using var body = JsonDocument.Parse(call.Body!);
        var root = body.RootElement;
        Assert.Equal("sha1", root.GetProperty("algorithm").GetString());
        Assert.Equal(
            new[] { "aaa", "bbb" },
            root.GetProperty("hashes").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal("fabric", root.GetProperty("loaders")[0].GetString());
        Assert.Equal("1.21.1", root.GetProperty("game_versions")[0].GetString());
    }

    [Fact]
    public async Task UpdateCheck_DoesNotSendLoaderFacetForResourcePacks()
    {
        var handler = new RoutingHandler(_ => Json(HttpStatusCode.OK, """
            {
              "ccc": {
                "id": "rp2", "project_id": "rp", "name": "Pack 2", "version_number": "2.0",
                "game_versions": ["1.21.1"], "loaders": ["minecraft"],
                "files": [{
                  "url": "https://cdn.example/pack-2.zip", "filename": "pack-2.zip", "primary": true,
                  "size": 10, "hashes": { "sha1": "rp-new" }
                }],
                "dependencies": []
              }
            }
            """));

        using var http = new HttpClient(handler);
        var client = new ModrinthClient(http, "MineLauncher.Tests/1.0");

        var updates = await client.CheckUpdatesAsync(
            new[] { Mod("rp", "rp1", "pack-1.zip", "ccc", ModrinthProjectTypes.ResourcePack) },
            "1.21.1",
            "fabric");

        Assert.Single(updates);

        using var body = JsonDocument.Parse(handler.Calls.Single().Body!);
        Assert.False(body.RootElement.TryGetProperty("loaders", out _));
        Assert.Equal("1.21.1", body.RootElement.GetProperty("game_versions")[0].GetString());
    }

    [Fact]
    public async Task UpdateCheck_FallsBackToProjectVersionsWhenTheHashIsUnknown()
    {
        var handler = new RoutingHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.StartsWith("https://api.modrinth.com/v2/project/p3/version?", url);
            Assert.Contains("game_versions=", url);

            return Json(HttpStatusCode.OK, """
                [{
                  "id": "v9", "project_id": "p3", "name": "Mod C 9", "version_number": "9.0",
                  "game_versions": ["1.21.1"], "loaders": ["fabric"],
                  "files": [{
                    "url": "https://cdn.example/c-9.jar", "filename": "mod-c-9.jar", "primary": true,
                    "size": 10, "hashes": { "sha1": "c9" }
                  }],
                  "dependencies": []
                }]
                """);
        });

        using var http = new HttpClient(handler);
        var client = new ModrinthClient(http, "MineLauncher.Tests/1.0");

        // An entry written by an older build has no SHA-1: it must still be checkable.
        var updates = await client.CheckUpdatesAsync(
            new[] { Mod("p3", "v1", "mod-c-1.jar", sha1: null) },
            "1.21.1",
            "fabric");

        Assert.Single(updates);
        Assert.Equal("v9", updates[0].VersionId);
    }

    [Fact]
    public async Task UpdateCheck_MatchesHashesThatDifferInCase()
    {
        // The registry may hold an uppercase SHA-1 (hand-written or from another tool), the answer comes lowercase.
        var handler = new RoutingHandler(_ => Json(HttpStatusCode.OK, """
            {
              "abcdef": {
                "id": "v2", "project_id": "p4", "name": "Mod D 2", "version_number": "2.0",
                "game_versions": ["1.21.1"], "loaders": ["fabric"],
                "files": [{
                  "url": "https://cdn.example/d-2.jar", "filename": "mod-d-2.jar", "primary": true,
                  "size": 10, "hashes": { "sha1": "abcdef" }
                }],
                "dependencies": []
              }
            }
            """));

        using var http = new HttpClient(handler);
        var client = new ModrinthClient(http, "MineLauncher.Tests/1.0");

        var updates = await client.CheckUpdatesAsync(
            new[] { Mod("p4", "v1", "mod-d-1.jar", "ABCDEF") },
            "1.21.1",
            "fabric");

        var update = Assert.Single(updates);
        Assert.Equal("v2", update.VersionId);

        // One bulk request only: the project answered by hash must never fall back to a per-project lookup.
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task UpdateCheck_SkipsLocalFilesAndUnchangedProjects()
    {
        var handler = new RoutingHandler(_ => Json(HttpStatusCode.OK, "{}"));
        using var http = new HttpClient(handler);
        var client = new ModrinthClient(http, "MineLauncher.Tests/1.0");

        var updates = await client.CheckUpdatesAsync(
            new[] { Mod("local:file.jar", "local:file.jar", "file.jar", "ddd", isLocal: true) },
            "1.21.1",
            "fabric");

        Assert.Empty(updates);
        Assert.Empty(handler.Calls);
    }

    private static InstalledMod Mod(
        string projectId,
        string versionId,
        string fileName,
        string? sha1,
        string projectType = ModrinthProjectTypes.Mod,
        bool isLocal = false)
        => new(projectId, versionId, fileName, projectId, DateTimeOffset.UtcNow,
            ProjectType: projectType, IsLocal: isLocal ? true : null, Sha1: sha1);

    internal static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>Answers by URL and records method, address and body of every call.</summary>
    internal sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _router;

        public RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> router) => _router = router;

        public List<(string Method, string Url, string? Body)> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            Calls.Add((request.Method.Method, request.RequestUri?.ToString() ?? string.Empty, body));
            return _router(request);
        }
    }
}

public sealed class ModUpdateInstallTests
{
    [Fact]
    public async Task Update_InstallsThePinnedVersionAndRemovesTheOldFile()
    {
        var modpackDir = Path.Combine(Path.GetTempPath(), $"ml-update-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(modpackDir, "mods"));

        try
        {
            var oldFile = Path.Combine(modpackDir, "mods", "mod-a-1.jar");
            await File.WriteAllTextAsync(oldFile, "old");
            await ModInstaller.WriteRegistryAsync(modpackDir, new[]
            {
                new InstalledMod("p1", "v1", "mod-a-1.jar", "Mod A", DateTimeOffset.UtcNow,
                    ProjectType: ModrinthProjectTypes.Mod)
            }, CancellationToken.None);

            var handler = new ModUpdateCheckTests.RoutingHandler(request =>
            {
                var url = request.RequestUri!.ToString();
                if (url.Contains("/version/v3", StringComparison.Ordinal))
                {
                    return ModUpdateCheckTests.Json(HttpStatusCode.OK, """
                        {
                          "id": "v3", "project_id": "p1", "name": "Mod A 3", "version_number": "3.0",
                          "game_versions": ["1.21.1"], "loaders": ["fabric"],
                          "files": [{
                            "url": "https://cdn.example/a-3.jar", "filename": "mod-a-3.jar", "primary": true,
                            "size": 3, "hashes": {}
                          }],
                          "dependencies": []
                        }
                        """);
                }

                if (url.Contains("/project/p1", StringComparison.Ordinal))
                {
                    return ModUpdateCheckTests.Json(HttpStatusCode.OK, """
                        {
                          "id": "p1", "title": "Mod A", "description": "", "downloads": 1,
                          "categories": [], "game_versions": ["1.21.1"], "loaders": ["fabric"],
                          "project_type": "mod", "gallery": []
                        }
                        """);
                }

                if (url == "https://cdn.example/a-3.jar")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("new"u8.ToArray()) };

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var client = new ModrinthClient(http, "MineLauncher.Tests/1.0");
            var installer = new ModInstaller(client, http);

            var result = await installer.InstallModAsync(
                "p1",
                modpackDir,
                new ModpackContext("1.21.1", "fabric"),
                progress: null,
                CancellationToken.None,
                ModrinthProjectTypes.Mod,
                force: true,
                versionId: "v3");

            Assert.True(result.Success, result.ErrorMessage);

            // The new version ships under a new name: the old jar must be gone, not left next to it.
            Assert.True(File.Exists(Path.Combine(modpackDir, "mods", "mod-a-3.jar")));
            Assert.False(File.Exists(oldFile));

            var registry = await ModInstaller.ReadRegistryAsync(modpackDir, CancellationToken.None);
            var entry = Assert.Single(registry);
            Assert.Equal("p1", entry.ProjectId);
            Assert.Equal("v3", entry.VersionId);
            Assert.Equal("mod-a-3.jar", entry.FileName);
        }
        finally
        {
            TryDeleteDirectory(modpackDir);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of the temp folder.
        }
    }
}
