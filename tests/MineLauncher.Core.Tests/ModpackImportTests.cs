using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using MineLauncher.Core.Modpacks;

namespace MineLauncher.Core.Tests;

/// <summary>
/// Import rules that must hold before anything touches the disk: unknown loaders are rejected and
/// leave no folder behind, version ids match what CmlLib actually installs, manifests round-trip and
/// a broken manifest never breaks the list.
/// </summary>
public sealed class ModpackImportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "minelauncher-mp-" + Guid.NewGuid().ToString("N"));

    public ModpackImportTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string ModpacksRoot => Path.Combine(_root, "modpacks");

    // ---------- launch version names (verified against a real Forge/Fabric install) ----------

    [Theory]
    [InlineData("vanilla", null, "1.20.1", "1.20.1")]
    [InlineData("fabric", "0.16.10", "1.20.1", "fabric-loader-0.16.10-1.20.1")]
    [InlineData("forge", "47.2.0", "1.20.1", "1.20.1-forge-47.2.0")]
    public void BuildLaunchVersionName_UsesCmlLibNaming(string loader, string? loaderVersion, string mc, string expected)
    {
        var data = new ModpackImporter.IndexData { Loader = loader, LoaderVersion = loaderVersion, McVersion = mc };

        var name = ModpackImporter.BuildLaunchVersionName(data, out var error);

        Assert.Null(error);
        Assert.Equal(expected, name);
    }

    // ---------- rejections: no folder must be created ----------

    [Theory]
    [InlineData("\"neoforge\": \"21.1.80\"", "NeoForge не поддерживается")]
    [InlineData("\"quilt-loader\": \"0.20.0\"", "модпак использует quilt-loader, поддержка которого не реализована")]
    public async Task UnsupportedLoader_IsRejected_AndCreatesNoFolder(string extraDependency, string expected)
    {
        var path = CreateMrpack("version-1", new[]
        {
            ("\"minecraft\": \"1.20.1\"", extraDependency)
        });

        var result = await CreateImporter().ImportAsync(path, ModpacksRoot);

        Assert.False(result.Success);
        Assert.Contains(expected, result.ErrorMessage);
        AssertNoFolders();
    }

    [Fact]
    public async Task TwoLoaders_IsRejected()
    {
        var path = CreateMrpack("version-1", new[]
        {
            ("\"minecraft\": \"1.20.1\"", "\"fabric-loader\": \"0.16.10\""),
            ("\"minecraft\": \"1.20.1\"", "\"forge\": \"47.2.0\"")
        });

        var result = await CreateImporter().ImportAsync(path, ModpacksRoot);

        Assert.False(result.Success);
        Assert.Contains("некорректный модпак", result.ErrorMessage);
        AssertNoFolders();
    }

    [Fact]
    public async Task LoaderNotInstalled_IsRejected_WithInstallHint()
    {
        var path = CreateMrpack("version-1", new[]
        {
            ("\"minecraft\": \"1.20.1\"", "\"fabric-loader\": \"0.16.10\"")
        });

        var result = await CreateImporter(versionInstalled: false).ImportAsync(path, ModpacksRoot);

        Assert.False(result.Success);
        Assert.Contains("требуется сначала установить fabric 0.16.10 для 1.20.1", result.ErrorMessage);
        AssertNoFolders();
    }

    [Fact]
    public async Task CorruptZip_IsRejected()
    {
        var path = Path.Combine(_root, "broken.mrpack");
        await File.WriteAllTextAsync(path, "not a zip");

        var result = await CreateImporter().ImportAsync(path, ModpacksRoot);

        Assert.False(result.Success);
        AssertNoFolders();
    }

    // ---------- successful import ----------

    [Fact]
    public async Task FabricModpack_ImportsManifestAndOverrides()
    {
        var path = CreateMrpack(
            "SodiumPack",
            new[] { ("\"minecraft\": \"1.20.1\"", "\"fabric-loader\": \"0.16.10\"") },
            overrides: new[] { ("config/mod.toml", "a=1"), ("options.txt", "lang:ru") },
            clientOverrides: new[] { ("options.txt", "lang:en") });

        var result = await CreateImporter().ImportAsync(path, ModpacksRoot);

        Assert.True(result.Success, result.ErrorMessage);
        var manifest = result.Manifest!;
        Assert.Equal("1.0.0", manifest.FolderName);
        Assert.Equal("fabric", manifest.Loader);
        Assert.Equal("0.16.10", manifest.LoaderVersion);
        Assert.Equal("fabric-loader-0.16.10-1.20.1", manifest.LaunchVersionName);
        Assert.Equal("SodiumPack", manifest.Name);
        Assert.False(manifest.Junction);
        Assert.False(manifest.CopyFallback);
        Assert.Equal(0, manifest.FilesOk);
        Assert.Equal(0, manifest.FilesFailed);
        Assert.Equal(TimeSpan.Zero, manifest.ImportedAt.Offset);

        var folder = Path.Combine(ModpacksRoot, manifest.FolderName);
        Assert.Equal("a=1", await File.ReadAllTextAsync(Path.Combine(folder, "config", "mod.toml")));
        Assert.Equal("lang:en", await File.ReadAllTextAsync(Path.Combine(folder, "options.txt")));
        Assert.True(File.Exists(Path.Combine(folder, ModpackManifest.ManifestFileName)));

        // The stored copy must be identical to the returned one, including the UTC timestamp.
        var listed = await new ModpackRegistry().ListAsync(ModpacksRoot);
        Assert.Equal(manifest, Assert.Single(listed));
    }

    [Fact]
    public async Task VanillaModpack_LaunchNameIsMcVersion()
    {
        var path = CreateMrpack("VanillaPack", new[] { ("\"minecraft\": \"1.20.4\"", "") });

        var result = await CreateImporter().ImportAsync(path, ModpacksRoot);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("vanilla", result.Manifest!.Loader);
        Assert.Equal("1.20.4", result.Manifest.LaunchVersionName);
        Assert.Null(result.Manifest.LoaderVersion);
    }

    [Fact]
    public async Task Reimport_TheSameVersion_IsRejected_NotOverwritten()
    {
        var path = CreateMrpack("Pack", new[] { ("\"minecraft\": \"1.20.1\"", "") });

        var first = await CreateImporter().ImportAsync(path, ModpacksRoot);
        var second = await CreateImporter().ImportAsync(path, ModpacksRoot);

        Assert.True(first.Success, first.ErrorMessage);
        Assert.False(second.Success);
        Assert.Contains("уже импортирован", second.ErrorMessage);
        Assert.Single(Directory.GetDirectories(ModpacksRoot));
    }

    // ---------- registry robustness ----------

    [Fact]
    public async Task Registry_SkipsBrokenManifest()
    {
        // The manifest must name the folder it lives in: a build in the modpacks root is identified by its folder.
        await ModpackManifestJson.WriteAsync(Path.Combine(ModpacksRoot, "pack-1"), SampleManifest(), CancellationToken.None);
        var broken = Path.Combine(ModpacksRoot, "broken");
        Directory.CreateDirectory(broken);
        await File.WriteAllTextAsync(Path.Combine(broken, ModpackManifest.ManifestFileName), "{ \"Name\": ");

        var listed = await new ModpackRegistry().ListAsync(ModpacksRoot);

        Assert.Equal("pack-1", Assert.Single(listed).FolderName);
    }

    [Fact]
    public async Task Registry_RejectsManifestThatNamesAnotherFolder()
    {
        // A hand-edited manifest in "other" claims to be "pack-1": listing it would let a delete or a move
        // touch the real pack-1 folder instead of the folder the user selected.
        await ModpackManifestJson.WriteAsync(Path.Combine(ModpacksRoot, "pack-1"), SampleManifest(), CancellationToken.None);
        var impostor = Path.Combine(ModpacksRoot, "other");
        Directory.CreateDirectory(impostor);
        await File.WriteAllTextAsync(
            Path.Combine(impostor, ModpackManifest.ManifestFileName),
            JsonSerializer.Serialize(SampleManifest()));

        var listed = await new ModpackRegistry().ListAsync(ModpacksRoot);

        Assert.Equal("pack-1", Assert.Single(listed).FolderName);
    }

    [Fact]
    public async Task Manifest_WriteIsAtomic_AndRoundTrips()
    {
        var folder = Path.Combine(ModpacksRoot, "mp");
        var manifest = SampleManifest();

        await ModpackManifestJson.WriteAsync(folder, manifest, CancellationToken.None);

        Assert.Equal(manifest, ModpackManifestJson.TryRead(folder));
        Assert.False(File.Exists(Path.Combine(folder, ModpackManifest.ManifestFileName + ".tmp")));
        Assert.Contains("\"ImportedAt\"", await File.ReadAllTextAsync(Path.Combine(folder, ModpackManifest.ManifestFileName)));
    }

    // ---------- helpers ----------

    private static ModpackManifest SampleManifest() => new(
        Name: "Pack",
        Source: "modrinth",
        VersionId: "pack-1",
        McVersion: "1.20.1",
        Loader: "fabric",
        LoaderVersion: "0.16.10",
        LaunchVersionName: "fabric-loader-0.16.10-1.20.1",
        FolderName: "pack-1",
        OriginalFileName: "pack.mrpack",
        ImportedAt: new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero),
        Junction: false,
        CopyFallback: false,
        FilesOk: 3,
        FilesFailed: 0);

    private ModpackImporter CreateImporter(bool versionInstalled = true)
        => new(new HttpClient(new RecordingHandler()), _ => versionInstalled);

    private void AssertNoFolders()
        => Assert.False(Directory.Exists(ModpacksRoot) && Directory.EnumerateFileSystemEntries(ModpacksRoot).Any(),
            "a rejected import must not create anything in the modpacks root");

    private string CreateMrpack(
        string name,
        IEnumerable<(string Mine, string Extra)> dependencies,
        IEnumerable<(string Path, string Content)>? overrides = null,
        IEnumerable<(string Path, string Content)>? clientOverrides = null)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".mrpack");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        var dependencyJson = dependencies.Select(d => d.Mine + (string.IsNullOrEmpty(d.Extra) ? "" : "," + d.Extra));
        var index = $$"""
        {
          "formatVersion": 1,
          "game": "minecraft",
          "versionId": "1.0.0",
          "name": "{{name}}",
          "files": [],
          "dependencies": { {{string.Join(",", dependencyJson)}} }
        }
        """;
        WriteEntry(zip, "modrinth.index.json", index);

        foreach (var (p, content) in overrides ?? Array.Empty<(string, string)>())
            WriteEntry(zip, "overrides/" + p, content);

        foreach (var (p, content) in clientOverrides ?? Array.Empty<(string, string)>())
            WriteEntry(zip, "client-overrides/" + p, content);

        return path;
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
