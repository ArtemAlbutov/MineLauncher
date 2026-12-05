using System.Net;
using System.Security.Cryptography;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Modrinth;
using Xunit;

namespace MineLauncher.Core.Tests;

/// <summary>
/// "Обновить из папки": files copied into a modpack by hand are registered, Modrinth files with their real
/// title/icon, everything else as local entries.
/// </summary>
public sealed class LocalContentScanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "minelauncher-tests", Guid.NewGuid().ToString("N"));

    public LocalContentScanTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string AddFile(string folder, string name, string content)
    {
        var dir = Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name), content);
        return Sha1(content);
    }

    private static string Sha1(string content) => Sha1Hex(content);

    /// <summary>SHA-1 in the form Modrinth uses (lowercase hex); also used by the force-install tests.</summary>
    internal static string Sha1Hex(string content)
        => Convert.ToHexString(SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static ModInstaller CreateInstaller(HttpMessageHandler handler)
        => new(new ModrinthClient(new HttpClient(handler)), new HttpClient(handler));

    [Fact]
    public async Task KnownHash_AddsProjectWithTitleAndIcon()
    {
        var sha1 = AddFile("mods", "sodium-0.5.11.jar", "sodium-bytes");
        var installer = CreateInstaller(new FakeModrinth(sha1));

        var result = await installer.ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Recognized);
        Assert.Equal(0, result.Local);
        Assert.Null(result.Error);

        var entry = Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
        Assert.Equal("AANobbMI", entry.ProjectId);
        Assert.Equal("V1rAbcd", entry.VersionId);
        Assert.Equal("Sodium", entry.Title);
        Assert.Equal("https://cdn.modrinth.com/sodium.png", entry.IconUrl);
        Assert.Equal(ModrinthProjectTypes.Mod, entry.ProjectType);
        Assert.False(entry.IsLocalFile);
        Assert.Equal("sodium-0.5.11.jar", entry.FileName);
    }

    [Fact]
    public async Task UnknownFile_IsAddedAsLocalWithFileStem()
    {
        AddFile("resourcepacks", "MyPack.zip", "custom-bytes");
        var installer = CreateInstaller(new FakeModrinth(knownSha1: null));

        var result = await installer.ScanLocalContentAsync(_root, ModrinthProjectTypes.ResourcePack);

        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Local);

        var entry = Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
        Assert.True(entry.IsLocalFile);
        Assert.Equal("MyPack", entry.Title);
        Assert.Equal("MyPack.zip", entry.FileName);
        Assert.Equal(ModrinthProjectTypes.ResourcePack, entry.ProjectType);
        Assert.Equal(ModInstaller.LocalProjectId("MyPack.zip"), entry.ProjectId);
        Assert.Null(entry.IconUrl);
    }

    [Fact]
    public async Task ShadersFolder_TakesZipOnly_AndSkipsAlreadyTrackedFiles()
    {
        AddFile("shaderpacks", "ComplementaryReimagined.zip", "shader-bytes");
        AddFile("shaderpacks", "notes.txt", "not a shader");
        Directory.CreateDirectory(Path.Combine(_root, "shaderpacks", "extra"));
        await ModInstaller.WriteRegistryAsync(_root, new[]
        {
            new InstalledMod("abc", "v1", "ComplementaryReimagined.zip", "Complementary Reimagined",
                DateTimeOffset.UtcNow, null, ModrinthProjectTypes.Shader)
        });

        var installer = CreateInstaller(new FakeModrinth(knownSha1: null));
        var result = await installer.ScanLocalContentAsync(_root, ModrinthProjectTypes.Shader);

        // The file is already listed, the .txt is not shader content: nothing new.
        Assert.Equal(0, result.Added);
        Assert.Equal(1, result.AlreadyTracked);
        Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
    }

    [Fact]
    public async Task ModsFolder_IgnoresZipFiles()
    {
        AddFile("mods", "pack.zip", "zip-in-mods");

        var installer = CreateInstaller(new FakeModrinth(knownSha1: null));
        var result = await installer.ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        Assert.Equal(0, result.Added);
        Assert.Empty(await ModInstaller.ReadRegistryAsync(_root));
    }

    [Fact]
    public async Task MissingFolder_IsNotAnError()
    {
        var installer = CreateInstaller(new FakeModrinth(knownSha1: null));

        var result = await installer.ScanLocalContentAsync(_root, ModrinthProjectTypes.ResourcePack);

        Assert.Null(result.Error);
        Assert.Equal(0, result.Added);
    }

    [Fact]
    public async Task MissingModpackDirectory_ReportsError()
    {
        var installer = CreateInstaller(new FakeModrinth(knownSha1: null));

        var result = await installer.ScanLocalContentAsync(Path.Combine(_root, "nope"), ModrinthProjectTypes.Mod);

        Assert.NotNull(result.Error);
        Assert.Equal(0, result.Added);
    }

    [Fact]
    public async Task BothFiles_AreRegisteredInOneScan()
    {
        var known = AddFile("mods", "sodium.jar", "sodium");
        AddFile("mods", "other.jar", "other");

        var installer = CreateInstaller(new FakeModrinth(known));
        var result = await installer.ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        Assert.Equal(2, result.Added);
        Assert.Equal(1, result.Recognized);
        Assert.Equal(1, result.Local);
        Assert.Equal(2, (await ModInstaller.ReadRegistryAsync(_root)).Count);
    }

    [Fact]
    public async Task BulkEndpointWithoutContext_FallsBackToSingleLookup()
    {
        var sha1 = AddFile("mods", "sodium.jar", "sodium-bytes");
        var handler = new FakeModrinth(sha1) { BulkWithoutContext = true };

        var result = await CreateInstaller(handler).ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        Assert.Equal(1, result.Recognized);
        var entry = Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
        Assert.Equal("AANobbMI", entry.ProjectId);
        Assert.Equal("V1rAbcd", entry.VersionId);
    }

    [Fact]
    public async Task BulkFailure_StillRecognizesFilesThroughSingleLookups()
    {
        var sha1 = AddFile("mods", "sodium.jar", "sodium-bytes");
        var handler = new FakeModrinth(sha1) { BulkFails = true };

        var result = await CreateInstaller(handler).ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        Assert.Equal(1, result.Recognized);
        Assert.Equal("Sodium", (await ModInstaller.ReadRegistryAsync(_root)).Single().Title);
    }

    [Fact]
    public async Task LocalEntry_KnownByHash_IsUpgradedInPlace()
    {
        // A file that was local once (Modrinth was unreachable / the entry predates the hash index).
        var sha1 = AddFile("mods", "sodium-0.5.11.jar", "sodium-bytes");
        await ModInstaller.WriteRegistryAsync(_root, new[]
        {
            new InstalledMod(ModInstaller.LocalProjectId("sodium-0.5.11.jar"), string.Empty, "sodium-0.5.11.jar",
                "sodium-0.5.11", DateTimeOffset.UtcNow, Sha1: sha1, IsLocal: true)
        });

        var result = await CreateInstaller(new FakeModrinth(sha1)).ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        // Nothing new: the existing entry was rewritten as a regular installed project.
        Assert.Equal(0, result.Added);
        Assert.Equal(1, result.Upgraded);
        Assert.True(result.HasChanges);

        var entry = Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
        Assert.Equal("AANobbMI", entry.ProjectId);
        Assert.Equal("V1rAbcd", entry.VersionId);
        Assert.Equal("Sodium", entry.Title);
        Assert.Equal("https://cdn.modrinth.com/sodium.png", entry.IconUrl);
        Assert.False(entry.IsLocalFile);
        Assert.Equal("sodium-0.5.11.jar", entry.FileName);
        Assert.Equal(sha1, entry.Sha1);
    }

    [Fact]
    public async Task SecondCopyOfInstalledProject_IsIgnored()
    {
        // The project is installed (its own file is on disk) and the same mod is copied in again under a new name.
        var sha1 = AddFile("mods", "sodium-renamed.jar", "sodium-bytes");
        File.WriteAllText(Path.Combine(_root, "mods", "sodium-0.5.11.jar"), "sodium-old-bytes");
        await ModInstaller.WriteRegistryAsync(_root, new[]
        {
            new InstalledMod("AANobbMI", "V1rAbcd", "sodium-0.5.11.jar", "Sodium",
                DateTimeOffset.UtcNow, "https://cdn.modrinth.com/sodium.png", ModrinthProjectTypes.Mod, IsLocal: false)
        });

        var result = await CreateInstaller(new FakeModrinth(sha1)).ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.Upgraded);
        Assert.False(result.HasChanges);
        Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
    }

    [Fact]
    public async Task RecognizedProject_IsNotDownloadedAgain()
    {
        // Dropped in by hand, recognized by the scan: the catalog install must not add a second copy.
        var sha1 = AddFile("mods", "sodium.jar", "sodium-bytes");
        var handler = new FakeModrinth(sha1);
        var installer = CreateInstaller(handler);
        await installer.ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        var install = await installer.InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"));

        Assert.True(install.Success);
        Assert.Empty(install.InstalledMods!);
        Assert.Single(install.SkippedMods!);
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "mods"), "*.jar"));
        Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
    }

    [Fact]
    public async Task Rescan_OfRecognizedFile_ChangesNothing()
    {
        var sha1 = AddFile("mods", "sodium.jar", "sodium-bytes");
        var installer = CreateInstaller(new FakeModrinth(sha1));

        await installer.ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);
        var second = await installer.ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        Assert.Equal(0, second.Added);
        Assert.Equal(0, second.Upgraded);
        Assert.Equal(1, second.AlreadyTracked);
        Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
    }

    [Fact]
    public async Task EntryWithoutFile_IsDroppedByScan()
    {
        // The .jar was deleted in Explorer but the registry entry is still there.
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        Directory.CreateDirectory(Path.Combine(_root, "resourcepacks"));
        File.WriteAllText(Path.Combine(_root, "resourcepacks", "pack.zip"), "pack");
        await ModInstaller.WriteRegistryAsync(_root, new[]
        {
            new InstalledMod("AANobbMI", "V1rAbcd", "sodium.jar", "Sodium", DateTimeOffset.UtcNow,
                IsLibrary: false),
            new InstalledMod("abc", "v1", "pack.zip", "Pack", DateTimeOffset.UtcNow, ProjectType: ModrinthProjectTypes.ResourcePack)
        });

        var result = await CreateInstaller(new FakeModrinth(knownSha1: null))
            .ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        Assert.Equal(1, result.Removed);
        Assert.True(result.HasChanges);

        // Only the phantom mod entry of mods/ is gone; the resource pack entry of the modpack stays.
        var entry = Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
        Assert.Equal(ModrinthProjectTypes.ResourcePack, entry.ProjectType);
    }

    [Fact]
    public async Task PhantomEntry_IsNotTreatedAsInstalled_InstallDownloadsTheFile()
    {
        // The registry says "Sodium is installed", the folder is empty: the install must download, not skip.
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        await ModInstaller.WriteRegistryAsync(_root, new[]
        {
            new InstalledMod("AANobbMI", "V1rAbcd", "sodium-0.5.11.jar", "Sodium", DateTimeOffset.UtcNow, IsLibrary: false)
        });

        var installer = CreateInstaller(new FakeModrinth(knownSha1: null));
        var install = await installer.InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"));

        Assert.True(install.Success, install.ErrorMessage);
        Assert.Single(install.InstalledMods!);
        Assert.True(File.Exists(Path.Combine(_root, "mods", "sodium-0.5.11.jar")));

        var entry = Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
        Assert.Equal("AANobbMI", entry.ProjectId);
    }

    [Fact]
    public async Task OtherFileOfInstalledProject_IsNotAddedTwice()
    {
        // Same project, a different published file (another build name): still the same mod for the folder.
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        File.WriteAllText(Path.Combine(_root, "mods", "sodium-0.5.10.jar"), "older-sodium");
        await ModInstaller.WriteRegistryAsync(_root, new[]
        {
            new InstalledMod("AANobbMI", "V0lder", "sodium-0.5.10.jar", "Sodium", DateTimeOffset.UtcNow, IsLibrary: false)
        });

        var install = await CreateInstaller(new FakeModrinth(knownSha1: null))
            .InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"));

        Assert.True(install.Success);
        Assert.Empty(install.InstalledMods!);
        Assert.Single(install.SkippedMods!);

        var entry = Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
        Assert.Equal("sodium-0.5.10.jar", entry.FileName);
    }

    [Fact]
    public async Task PhantomEntry_IsPrunedOnScanAndNeverDuplicatedByProjectId()
    {
        // Entry of the same project whose file was renamed on disk: the stale entry is dropped, the project is
        // recognized again through the new file without creating a second entry for it.
        var sha1 = AddFile("mods", "sodium-0.5.11.jar", "sodium-bytes");
        await ModInstaller.WriteRegistryAsync(_root, new[]
        {
            new InstalledMod("AANobbMI", "V1rAbcd", "sodium-old.jar", "Sodium", DateTimeOffset.UtcNow, IsLibrary: false)
        });

        // The stale entry is gone, so the folder no longer knows this project: the new file resolves to it.
        var result = await CreateInstaller(new FakeModrinth(sha1))
            .ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        Assert.Equal(1, result.Removed);
        Assert.Equal(1, result.Added);

        var entry = Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
        Assert.Equal("sodium-0.5.11.jar", entry.FileName);
    }

    [Fact]
    public async Task LibraryCategory_DecidesTheList_NotTheInstallSource()
    {
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        var installer = CreateInstaller(new FakeModrinth(knownSha1: null));

        // Installed through the catalog, but Sodium is not a library.
        var sodium = await installer.InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"));
        Assert.True(sodium.Success, sodium.ErrorMessage);

        var fabricApi = await installer.InstallModAsync("P7dR8mSH", _root, new ModpackContext("1.20.1", "fabric"));
        Assert.True(fabricApi.Success, fabricApi.ErrorMessage);

        var registry = await ModInstaller.ReadRegistryAsync(_root);
        Assert.False(registry.Single(m => m.ProjectId == "AANobbMI").Library);
        Assert.True(registry.Single(m => m.ProjectId == "P7dR8mSH").Library);
    }

    [Fact]
    public async Task LocalFile_IsNeverALibrary()
    {
        AddFile("mods", "Unknown.jar", "unknown-bytes");

        await CreateInstaller(new FakeModrinth(knownSha1: null)).ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        var entry = Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
        Assert.True(entry.IsLocalFile);
        Assert.False(entry.Library);
        Assert.False(entry.NeedsLibraryLookup);
    }

    [Fact]
    public async Task OldEntries_GetTheirLibraryFlagFromModrinth()
    {
        // Registries written before the flag existed: IsLibrary is null for both entries.
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        File.WriteAllText(Path.Combine(_root, "mods", "sodium.jar"), "sodium");
        File.WriteAllText(Path.Combine(_root, "mods", "fabric-api.jar"), "api");
        await ModInstaller.WriteRegistryAsync(_root, new[]
        {
            // A library arrives as a dependency (the old heuristic got this one right)…
            new InstalledMod("AANobbMI", "V1rAbcd", "sodium.jar", "Sodium", DateTimeOffset.UtcNow),
            // …and this one was installed by hand before, so the old heuristic filed it under "Моды".
            new InstalledMod("P7dR8mSH", "FabricV1", "fabric-api.jar", "Fabric API", DateTimeOffset.UtcNow)
        });

        var installer = CreateInstaller(new FakeModrinth(knownSha1: null));
        var synced = await installer.LoadSyncedRegistryAsync(_root);

        Assert.False(synced.Single(m => m.ProjectId == "AANobbMI").Library);
        Assert.True(synced.Single(m => m.ProjectId == "P7dR8mSH").Library);

        // The migration is written back: the next read needs no lookups.
        var persisted = await ModInstaller.ReadRegistryAsync(_root);
        Assert.All(persisted, m => Assert.False(m.NeedsLibraryLookup));
    }

    [Fact]
    public async Task InstalledProject_WithSameBytes_IsNotDownloadedTwice()
    {
        // A file copied by hand that Modrinth does not know, then the same project attempted from the catalog.
        var content = "sodium-bytes";
        AddFile("mods", "sodium-renamed.jar", content);
        var sha1 = Sha1(content);
        var handler = new FakeModrinth(sha1);
        var installer = CreateInstaller(handler);

        await installer.ScanLocalContentAsync(_root, ModrinthProjectTypes.Mod);

        var versionCallsBefore = handler.VersionCalls;
        var install = await installer.InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"));

        Assert.True(install.Success);
        Assert.Empty(install.InstalledMods!);
        Assert.Single(install.SkippedMods!);

        // Resolving the project is fine; downloading the artifact again is what must not happen.
        Assert.Equal(versionCallsBefore, handler.VersionCalls);
        Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
    }

    [Fact]
    public async Task ConcurrentInstalls_KeepBothRegistryEntries()
    {
        // Two installs into one build: without the per-folder gate both read the same registry and the second
        // write replaces the first entry. With the gate each read sees what the previous install wrote.
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        var installer = CreateInstaller(new FakeModrinth(knownSha1: null));
        var context = new ModpackContext("1.20.1", "fabric");

        var results = await Task.WhenAll(
            installer.InstallModAsync("AANobbMI", _root, context),
            installer.InstallModAsync("P7dR8mSH", _root, context));

        Assert.All(results, result => Assert.True(result.Success, result.ErrorMessage));
        var registry = await ModInstaller.ReadRegistryAsync(_root);
        Assert.Equal(2, registry.Count);
        Assert.Contains(registry, m => m.ProjectId == "AANobbMI");
        Assert.Contains(registry, m => m.ProjectId == "P7dR8mSH");
    }

    /// <summary>Answers the Modrinth endpoints the scan and the installer use; unknown hashes are "not found".</summary>
    internal sealed class FakeModrinth : HttpMessageHandler
    {
        private readonly string? _knownSha1;

        public FakeModrinth(string? knownSha1) => _knownSha1 = knownSha1;

        /// <summary>Bulk endpoint unavailable: the scan falls back to single lookups.</summary>
        public bool BulkFails { get; init; }

        /// <summary>Bulk endpoint answers without project/version context: the scan re-checks each hash.</summary>
        public bool BulkWithoutContext { get; init; }

        /// <summary>The artifact download serves these bytes instead of an empty file.</summary>
        public byte[]? ArtifactBytes { get; init; }

        /// <summary>Sodium declares Fabric API as a required dependency (the Iris-like tree).</summary>
        public bool SodiumRequiresFabricApi { get; init; }

        public int Requests { get; private set; }

        /// <summary>GETs of a version file, i.e. the download step of an install.</summary>
        public int VersionCalls { get; private set; }

        /// <summary>GETs of a published artifact (the actual download of a mod file).</summary>
        public int ArtifactCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;

            if (path.EndsWith("/version/V1rAbcd", StringComparison.Ordinal))
                VersionCalls++;

            // Project resolution of the catalog installs (exact paths, not a suffix match on "/project/...").
            if (path.EndsWith("/project/AANobbMI/version", StringComparison.Ordinal))
            {
                return Json("[" + VersionBody() + "]");
            }

            if (path.EndsWith("/project/P7dR8mSH/version", StringComparison.Ordinal))
            {
                return Json("[" + FabricApiVersionBody() + "]");
            }

            // Iris Shaders: a root mod whose only required dependency is Sodium (the reported case).
            if (path.EndsWith("/project/YL57xq9U/version", StringComparison.Ordinal))
            {
                return Json("[" + IrisVersionBody() + "]");
            }

            // The artifacts themselves: the download target of an install. The version body publishes an empty
            // SHA-1, which the installer accepts (nothing to verify), so any bytes are fine here.
            if (path.EndsWith("/sodium.jar", StringComparison.Ordinal))
            {
                ArtifactCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(ArtifactBytes ?? System.Text.Encoding.UTF8.GetBytes("sodium"))
                });
            }

            if (path.EndsWith("/fabric-api.jar", StringComparison.Ordinal))
            {
                ArtifactCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Array.Empty<byte>())
                });
            }

            if (path.EndsWith("/iris-1.6.5.jar", StringComparison.Ordinal))
            {
                ArtifactCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("iris"))
                });
            }

            if (path.Contains("/version_file/", StringComparison.Ordinal))
            {
                var hash = path[(path.IndexOf("/version_file/", StringComparison.Ordinal) + "/version_file/".Length)..];
                if (_knownSha1 is null || !string.Equals(hash, _knownSha1, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

                return Json(VersionBody());
            }

            // Bulk lookup: sha1 → version object; unknown hashes are simply left out of the map.
            var isBulk = request.Method == HttpMethod.Post && path.EndsWith("/version_files", StringComparison.Ordinal);
            if (isBulk && (BulkFails || BulkWithoutContext))
            {
                if (BulkFails)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

                // A server that answers with the bare artifact: no project/version ids, so the scan must re-check.
                return Json($"{{\"{_knownSha1}\":{{\"url\":\"https://cdn.example/sodium.jar\",\"filename\":\"sodium-0.5.11.jar\",\"primary\":true,\"size\":1,\"hashes\":{{\"sha1\":\"\",\"sha512\":\"\"}}}}}}");
            }

            if (isBulk)
            {
                return _knownSha1 is null
                    ? Json("{}")
                    : Json($"{{\"{_knownSha1}\":{VersionBody()}}}");
            }

            if (path.EndsWith("/project/AANobbMI", StringComparison.Ordinal))
            {
                return Json("""{"id":"AANobbMI","title":"Sodium","description":"FPS","icon_url":"https://cdn.modrinth.com/sodium.png","project_type":"mod","categories":["optimization"]}""");
            }

            // A library project (Fabric API shape): the category decides the "Библиотеки" list.
            if (path.EndsWith("/project/P7dR8mSH", StringComparison.Ordinal))
            {
                return Json("""{"id":"P7dR8mSH","title":"Fabric API","description":"Core API","icon_url":"https://cdn.modrinth.com/fabric-api.png","project_type":"mod","categories":["library","fabric"]}""");
            }

            if (path.EndsWith("/project/YL57xq9U", StringComparison.Ordinal))
            {
                return Json("""{"id":"YL57xq9U","title":"Iris Shaders","description":"Shaders","icon_url":"https://cdn.modrinth.com/iris.png","project_type":"mod","categories":["shaders"]}""");
            }



            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        /// <summary>A version of the library project, same shape.</summary>
        private static string FabricApiVersionBody()
            => """{"id":"FabricV1","project_id":"P7dR8mSH","name":"Fabric API 0.92","version_number":"0.92","game_versions":["1.20.1"],"loaders":["fabric"],"dependencies":[],"files":[{"url":"https://cdn.example/fabric-api.jar","filename":"fabric-api-0.92.jar","primary":true,"size":11,"hashes":{"sha1":"","sha512":""}}]}""";

        /// <summary>Iris requires Sodium: the dependency that is already installed must not refuse the root.</summary>
        private static string IrisVersionBody()
            => """{"id":"IrisV1","project_id":"YL57xq9U","name":"Iris 1.6.5","version_number":"1.6.5","game_versions":["1.20.1"],"loaders":["fabric"],"dependencies":[{"project_id":"AANobbMI","dependency_type":"required"}],"files":[{"url":"https://cdn.example/iris-1.6.5.jar","filename":"iris-1.6.5.jar","primary":true,"size":4,"hashes":{"sha1":"","sha512":""}}]}""";

        /// <summary>The real shape: a whole version object with the artifact inside <c>files</c>.</summary>
        private string VersionBody()
        {
            var dependencies = SodiumRequiresFabricApi
                ? "[{\"project_id\":\"P7dR8mSH\",\"dependency_type\":\"required\"}]"
                : "[]";

            return """{"id":"V1rAbcd","project_id":"AANobbMI","name":"Sodium 0.5.11","version_number":"0.5.11","game_versions":["1.20.1"],"loaders":["fabric"],"dependencies":DEPENDENCIES,"files":[{"url":"https://cdn.example/sodium.jar","filename":"sodium-0.5.11.jar","primary":true,"size":1,"hashes":{"sha1":"PLACEHOLDER","sha512":""}}]}"""
                .Replace("PLACEHOLDER", _knownSha1 ?? string.Empty)
                .Replace("DEPENDENCIES", dependencies);
        }

        private static Task<HttpResponseMessage> Json(string body)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
    }
}

/// <summary>
/// "Фантомные" записи реестра: файл удалён руками (или лежит в другой папке лаунчера), а карточка
/// продолжает утверждать "уже установлен". Проверяется жёстко: отсутствие файла по точному пути
/// означает, что установка идёт заново.
/// </summary>
public sealed class PhantomEntryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "minelauncher-tests", Guid.NewGuid().ToString("N"));

    public PhantomEntryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static ModInstaller CreateInstaller(HttpMessageHandler handler)
        => new(new ModrinthClient(new HttpClient(handler)), new HttpClient(handler));

    private static InstalledMod Entry(string fileName = "sodium-0.5.11.jar")
        => new("AANobbMI", "V1rAbcd", fileName, "Sodium", DateTimeOffset.UtcNow, IsLibrary: false);

    [Fact]
    public async Task DeletedFile_IsDroppedFromRegistryBeforeInstall()
    {
        // The .jar is gone from mods/, the entry stays: the install must not be refused and must refill the folder.
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        await ModInstaller.WriteRegistryAsync(_root, new[] { Entry() });

        var install = await CreateInstaller(new LocalContentScanTests.FakeModrinth(knownSha1: null))
            .InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"));

        Assert.True(install.Success, install.ErrorMessage);
        Assert.Single(install.InstalledMods!);
        Assert.True(File.Exists(Path.Combine(_root, "mods", "sodium-0.5.11.jar")));
        Assert.False(ModInstaller.IsPhantomEntry(Assert.Single(await ModInstaller.ReadRegistryAsync(_root)), _root));
    }

    [Fact]
    public async Task FileOfAnotherBuild_DoesNotMakeTheEntryInstalled()
    {
        // Same named file exists only in a sibling build folder: File.Exists on a wrong path would say "installed".
        var other = Path.Combine(_root, "other-build", "mods");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "sodium-0.5.11.jar"), "elsewhere");
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        await ModInstaller.WriteRegistryAsync(_root, new[] { Entry() });

        var install = await CreateInstaller(new LocalContentScanTests.FakeModrinth(knownSha1: null))
            .InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"));

        Assert.True(install.Success, install.ErrorMessage);
        Assert.Single(install.InstalledMods!);
        Assert.True(File.Exists(Path.Combine(_root, "mods", "sodium-0.5.11.jar")));
    }

    [Fact]
    public void FileInWrongFolderOfTheSameBuild_IsNotInstalled()
    {
        // A resource pack entry pointing into mods/ (or the other way round) must be resolved by its own folder.
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        Directory.CreateDirectory(Path.Combine(_root, "resourcepacks"));
        File.WriteAllText(Path.Combine(_root, "mods", "pack.zip"), "pack");
        var pack = new InstalledMod("abc", "v1", "pack.zip", "Pack", DateTimeOffset.UtcNow,
            ProjectType: ModrinthProjectTypes.ResourcePack);

        Assert.True(ModInstaller.IsPhantomEntry(pack, _root));
    }

    [Fact]
    public async Task PrunePhantomEntriesAsync_RewritesTheRegistry()
    {
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        Directory.CreateDirectory(Path.Combine(_root, "resourcepacks"));
        File.WriteAllText(Path.Combine(_root, "resourcepacks", "pack.zip"), "pack");
        await ModInstaller.WriteRegistryAsync(_root, new[]
        {
            Entry(),
            new InstalledMod("abc", "v1", "pack.zip", "Pack", DateTimeOffset.UtcNow, ProjectType: ModrinthProjectTypes.ResourcePack)
        });

        var kept = await CreateInstaller(new LocalContentScanTests.FakeModrinth(knownSha1: null))
            .PrunePhantomEntriesAsync(_root);

        Assert.Equal(ModrinthProjectTypes.ResourcePack, Assert.Single(kept).ProjectType);
        Assert.Equal(ModrinthProjectTypes.ResourcePack,
            Assert.Single(await ModInstaller.ReadRegistryAsync(_root)).ProjectType);
    }

    [Fact]
    public async Task PresentFile_IsStillReportedAsInstalled()
    {
        // The reverse has to hold too: an existing file keeps the "already installed" answer and nothing is fetched.
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        File.WriteAllText(Path.Combine(_root, "mods", "sodium-0.5.11.jar"), "sodium");
        await ModInstaller.WriteRegistryAsync(_root, new[] { Entry() });

        var install = await CreateInstaller(new LocalContentScanTests.FakeModrinth(knownSha1: null))
            .InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"));

        Assert.True(install.Success, install.ErrorMessage);
        Assert.Empty(install.InstalledMods!);
        Assert.Single(install.SkippedMods!);
    }

    // ---------- "Переустановить": force ----------

    [Fact]
    public async Task Force_RedownloadsOverPresentFile()
    {
        // The user clicks "Переустановить" on an installed mod: the file is fetched again and overwritten.
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        File.WriteAllText(Path.Combine(_root, "mods", "sodium-0.5.11.jar"), "broken-download");
        await ModInstaller.WriteRegistryAsync(_root, new[] { Entry() });

        var handler = new LocalContentScanTests.FakeModrinth(knownSha1: null)
        {
            ArtifactBytes = System.Text.Encoding.UTF8.GetBytes("fresh-sodium")
        };

        var install = await CreateInstaller(handler)
            .InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"), force: true);

        Assert.True(install.Success, install.ErrorMessage);
        Assert.Single(install.InstalledMods!);
        Assert.Empty(install.SkippedMods!);
        Assert.Equal(1, handler.ArtifactCalls);
        Assert.Equal("fresh-sodium", File.ReadAllText(Path.Combine(_root, "mods", "sodium-0.5.11.jar")));

        var entry = Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
        Assert.Equal("sodium-0.5.11.jar", entry.FileName);
    }

    [Fact]
    public async Task Force_ReplacesOlderFileOfSameProject()
    {
        // "Обновить": an older published file of the project sits in the folder, force installs the newest one
        // and the old file is dropped by the registry (the entry is replaced, not duplicated).
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        File.WriteAllText(Path.Combine(_root, "mods", "sodium-0.5.10.jar"), "older-sodium");
        await ModInstaller.WriteRegistryAsync(_root, new[]
        {
            new InstalledMod("AANobbMI", "V0lder", "sodium-0.5.10.jar", "Sodium", DateTimeOffset.UtcNow, IsLibrary: false)
        });

        var install = await CreateInstaller(new LocalContentScanTests.FakeModrinth(knownSha1: null))
            .InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"), force: true);

        Assert.True(install.Success, install.ErrorMessage);
        Assert.Single(install.InstalledMods!);
        Assert.True(File.Exists(Path.Combine(_root, "mods", "sodium-0.5.11.jar")));

        var entry = Assert.Single(await ModInstaller.ReadRegistryAsync(_root));
        Assert.Equal("V1rAbcd", entry.VersionId);
        Assert.Equal("sodium-0.5.11.jar", entry.FileName);
    }

    [Fact]
    public async Task Force_StillReportsSuccessWhenTheSameFileIsThere()
    {
        // Even when the very same bytes lie in the folder (the bundle hash matches), force downloads and writes.
        var content = "sodium-bytes";
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        File.WriteAllText(Path.Combine(_root, "mods", "sodium-0.5.11.jar"), content);
        await ModInstaller.WriteRegistryAsync(_root, new[] { Entry() });

        var handler = new LocalContentScanTests.FakeModrinth(knownSha1: LocalContentScanTests.Sha1Hex(content));
        var install = await CreateInstaller(handler)
            .InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"), force: true);

        Assert.True(install.Success, install.ErrorMessage);
        Assert.Single(install.InstalledMods!);
        Assert.Empty(install.SkippedMods!);
        Assert.Equal(1, handler.ArtifactCalls);
    }

    [Fact]
    public async Task Force_DoesNotTouchAnIntactDependency()
    {
        // A dependency whose file is really in the folder is left alone: only the forced project is downloaded.
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        File.WriteAllText(Path.Combine(_root, "mods", "fabric-api-0.92.jar"), "api");
        await ModInstaller.WriteRegistryAsync(_root, new[]
        {
            new InstalledMod("P7dR8mSH", "FabricV1", "fabric-api-0.92.jar", "Fabric API", DateTimeOffset.UtcNow,
                IsLibrary: true)
        });

        var handler = new LocalContentScanTests.FakeModrinth(knownSha1: null) { SodiumRequiresFabricApi = true };
        var install = await CreateInstaller(handler)
            .InstallModAsync("AANobbMI", _root, new ModpackContext("1.20.1", "fabric"), force: true);

        Assert.True(install.Success, install.ErrorMessage);
        Assert.Single(install.InstalledMods!);
        Assert.Equal("Sodium", install.InstalledMods![0]);

        // The dependency artifact is never requested; only Sodium's file is fetched.
        Assert.Equal(1, handler.ArtifactCalls);
        Assert.True(File.Exists(Path.Combine(_root, "mods", "sodium-0.5.11.jar")));
        Assert.Equal(2, (await ModInstaller.ReadRegistryAsync(_root)).Count);
    }

    [Fact]
    public async Task InstallRoot_WithInstalledDependency_DownloadsTheRootAndSkipsTheDependency()
    {
        // Reported bug: Sodium is already installed as an Iris dependency, and installing Iris was refused with
        // "файл уже находится в сборке". The root must be judged by its own project id, not by its dependency.
        var context = new ModpackContext("1.20.1", "fabric");
        var handler = new LocalContentScanTests.FakeModrinth(knownSha1: null);
        var installer = CreateInstaller(handler);

        var sodium = await installer.InstallModAsync("AANobbMI", _root, context);
        Assert.True(sodium.Success, sodium.ErrorMessage);
        Assert.Equal(1, handler.ArtifactCalls);

        var iris = await installer.InstallModAsync("YL57xq9U", _root, context);

        Assert.True(iris.Success, iris.ErrorMessage);
        Assert.Contains("Iris Shaders", iris.InstalledMods!);
        Assert.DoesNotContain("Sodium", iris.InstalledMods!);
        Assert.Contains("Sodium", iris.SkippedMods!);

        // Exactly one download (Iris itself), and Sodium was neither fetched nor duplicated.
        Assert.Equal(2, handler.ArtifactCalls);
        Assert.True(File.Exists(Path.Combine(_root, "mods", "iris-1.6.5.jar")));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "mods"), "sodium-*.jar"));

        var registry = await ModInstaller.ReadRegistryAsync(_root);
        Assert.Equal(2, registry.Count);
        Assert.Contains(registry, m => m.ProjectId == "AANobbMI");
        Assert.Contains(registry, m => m.ProjectId == "YL57xq9U");
    }

    [Fact]
    public void EntryPath_IsAbsoluteAndInsideThisBuild()
    {
        // The check the installer performs is always <modpackDir>/<folder>/<file>, normalized.
        var entry = new InstalledMod("abc", "v1", "iris.zip", "Iris", DateTimeOffset.UtcNow,
            ProjectType: ModrinthProjectTypes.Shader);

        var path = ModInstaller.GetEntryPath(entry, _root + Path.DirectorySeparatorChar);

        Assert.True(Path.IsPathFullyQualified(path));
        Assert.Equal(Path.Combine(_root, "shaderpacks", "iris.zip"), path);
        Assert.True(ModInstaller.IsSamePath(path, Path.Combine(_root, "shaderpacks", ".", "iris.zip")));
        Assert.False(ModInstaller.IsSamePath(path, Path.Combine(_root, "other-build", "shaderpacks", "iris.zip")));
    }
}
