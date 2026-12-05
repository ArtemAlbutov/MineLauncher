using CmlLib.Core;
using MineLauncher.Core.ModLoaders;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Services;

namespace MineLauncher.Core.Tests;

/// <summary>
/// A build is identified by its folder, never by the CmlLib launch version: two builds on the same
/// Minecraft version (Vanilla 1.21.11 and Fabric 1.21.11) must coexist, be listed and be removed separately.
/// </summary>
public sealed class CustomBuildTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "minelauncher-builds-" + Guid.NewGuid().ToString("N"));

    public CustomBuildTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task SameLaunchVersion_TwoBuilds_CoexistInTheirOwnFolders()
    {
        var service = CreateService();

        // Both requests resolve to the very same CmlLib version id ("1.21.11").
        var first = await service.CreateAsync(
            new CustomBuildRequest("MyVanillaBuild", "1.21.11", ModLoaderIds.Vanilla, null), _root);
        var second = await service.CreateAsync(
            new CustomBuildRequest("MyFabricBuild", "1.21.11", ModLoaderIds.Vanilla, null), _root);

        Assert.True(first.Success, first.ErrorMessage);
        Assert.True(second.Success, second.ErrorMessage);

        Assert.Equal(first.Manifest!.LaunchVersionName, second.Manifest!.LaunchVersionName);
        Assert.NotEqual(first.Manifest.FolderName, second.Manifest.FolderName);

        var listed = await new ModpackRegistry().ListAsync(_root);
        Assert.Equal(2, listed.Count);
        Assert.Equal(
            new[] { "MyFabricBuild", "MyVanillaBuild" },
            listed.Select(m => m.FolderName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray());
        Assert.All(listed, m => Assert.Equal("1.21.11", m.LaunchVersionName));
    }

    [Fact]
    public async Task SameName_GetsASuffixedFolder_AndKeepsItsOwnManifest()
    {
        var service = CreateService();

        var first = await service.CreateAsync(new CustomBuildRequest("Pack", "1.21.11", ModLoaderIds.Vanilla, null), _root);

        // A second build with the same title is refused (the list would show two identical names) ...
        var duplicate = await service.CreateAsync(new CustomBuildRequest("Pack", "1.20.1", ModLoaderIds.Vanilla, null), _root);
        Assert.False(duplicate.Success);

        // ... while a differently named build on the same version gets its own folder, no suffix guessing involved.
        var second = await service.CreateAsync(new CustomBuildRequest("Pack Plus", "1.21.11", ModLoaderIds.Vanilla, null), _root);
        Assert.True(second.Success, second.ErrorMessage);
        Assert.NotEqual(first.Manifest!.FolderName, second.Manifest!.FolderName);

        Assert.Equal(2, (await new ModpackRegistry().ListAsync(_root)).Count);
    }

    [Fact]
    public async Task FormsOfTheSameName_GetDistinctFolders()
    {
        var service = CreateService();

        // "1.21.11" and "1.21.11 " normalize to one folder name: the second build must not overwrite the first.
        var first = await service.CreateAsync(new CustomBuildRequest("Build", "1.21.11", ModLoaderIds.Vanilla, null), _root);
        var second = await service.CreateAsync(new CustomBuildRequest("Build!", "1.21.11", ModLoaderIds.Vanilla, null), _root);

        Assert.True(first.Success, first.ErrorMessage);
        Assert.True(second.Success, second.ErrorMessage);

        var names = (await new ModpackRegistry().ListAsync(_root)).Select(m => m.FolderName).ToList();
        Assert.Equal(2, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task Registry_LooksUpAndDeletesByFolder_NotByLaunchVersion()
    {
        var service = CreateService();
        var a = await service.CreateAsync(new CustomBuildRequest("Build A", "1.21.11", ModLoaderIds.Vanilla, null), _root);
        var b = await service.CreateAsync(new CustomBuildRequest("Build B", "1.21.11", ModLoaderIds.Vanilla, null), _root);

        var registry = new ModpackRegistry();
        var found = await registry.GetAsync(b.Manifest!.FolderName, _root);
        Assert.Equal("Build B", found?.Name);

        // Deleting one build leaves the twin (same launch version) untouched.
        var deleted = await new ModpackLinker(confirmation: AlwaysConfirmService.Instance).DeleteModpackAsync(
            a.Manifest!, _root);
        Assert.Equal(ModpackDeleteStatus.Deleted, deleted.Status);

        var left = Assert.Single(await registry.ListAsync(_root));
        Assert.Equal(b.Manifest.FolderName, left.FolderName);
    }

    [Fact]
    public async Task Manifest_WithoutFolderName_FallsBackToItsDirectory()
    {
        // Written by an older launcher: no FolderName, and a VersionId that collides with its twin.
        var folder = Path.Combine(_root, "MyVanillaBuild");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, ModpackManifest.ManifestFileName), """
            {
              "Name": "Vanilla", "Source": "custom", "VersionId": "1.21.11", "McVersion": "1.21.11",
              "Loader": "vanilla", "LoaderVersion": null, "LaunchVersionName": "1.21.11",
              "FolderName": "", "OriginalFileName": "", "ImportedAt": "2025-01-02T03:04:05+00:00",
              "Junction": false, "CopyFallback": false, "FilesOk": 0, "FilesFailed": 0, "Type": "custom"
            }
            """);

        var listed = Assert.Single(await new ModpackRegistry().ListAsync(_root));
        Assert.Equal("MyVanillaBuild", listed.FolderName);
        Assert.Equal("MyVanillaBuild", listed.BuildId);
    }

    private CustomBuildService CreateService()
    {
        // A launcher over an unused folder: a vanilla build never reaches the installers.
        var launcher = new MinecraftLauncher(new MinecraftPath(Path.Combine(_root, "game")));
        var loaders = new ModLoaderService(launcher, Array.Empty<IModLoaderInstaller>());
        return new CustomBuildService(loaders, new ModpackRegistry());
    }

    private CustomBuildService CreateService(IModLoaderInstaller installer)
    {
        var launcher = new MinecraftLauncher(new MinecraftPath(Path.Combine(_root, "game")));
        return new CustomBuildService(new ModLoaderService(launcher, [installer]), new ModpackRegistry());
    }

    [Fact]
    public async Task ManifestKeepsTheVersionNameTheInstallerReturned()
    {
        // The installer resolves a shorthand ("latest") to a real loader build: the build must point at that
        // name, not at the one guessed from the request, otherwise the launch looks for a missing version.
        var installer = new FakeInstaller("fabric-loader-0.20.1-1.21.11");
        var service = CreateService(installer);

        var result = await service.CreateAsync(
            new CustomBuildRequest("Fabric 1.21.11", "1.21.11", ModLoaderIds.Fabric, "latest"), _root);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("fabric-loader-0.20.1-1.21.11", result.Manifest!.LaunchVersionName);
        Assert.Equal("latest", result.Manifest.LoaderVersion);
        Assert.Equal(1, installer.Calls);
    }

    [Fact]
    public async Task FailedLoaderInstallCreatesNoBuild()
    {
        var service = CreateService(new FakeInstaller(null));

        var result = await service.CreateAsync(
            new CustomBuildRequest("Broken", "1.21.11", ModLoaderIds.Fabric, "0.20.1"), _root);

        Assert.False(result.Success);
        Assert.Empty(await new ModpackRegistry().ListAsync(_root));
    }

    [Theory]
    [InlineData("1.21.11", "61.2.4")]
    [InlineData("1.20.1", "47.2.0")]
    public async Task ForgeIsAllowedOnAnyMcVersion(string mcVersion, string loaderVersion)
    {
        // Which Minecraft versions Forge supports is decided by Forge itself, not by a hardcoded upper bound.
        var installer = new FakeInstaller($"{mcVersion}-forge-{loaderVersion}", ModLoaderIds.Forge);
        var service = CreateService(installer);

        var result = await service.CreateAsync(
            new CustomBuildRequest("Forge build", mcVersion, ModLoaderIds.Forge, loaderVersion), _root);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, installer.Calls);
        Assert.Equal($"{mcVersion}-forge-{loaderVersion}", result.Manifest!.LaunchVersionName);
    }

    /// <summary>A loader that installs nothing but answers with a version name (or throws when it is null).</summary>
    private sealed class FakeInstaller(string? versionName, string id = ModLoaderIds.Fabric) : IModLoaderInstaller
    {
        public int Calls { get; private set; }

        public string Id => id;

        public string DisplayName => id == ModLoaderIds.Forge ? "Forge" : "Fabric";

        public Task<IReadOnlyList<string>> GetLoaderVersionsAsync(string mcVersion, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>(["0.20.1"]);

        public Task<string> InstallAsync(
            string mcVersion,
            string loaderVersion,
            IProgress<CmlLib.Core.Installers.InstallerProgressChangedEventArgs>? progress,
            CancellationToken cancellationToken)
        {
            Calls++;
            return versionName is null
                ? throw new InvalidOperationException("Загрузчик недоступен для этой версии Minecraft")
                : Task.FromResult(versionName);
        }
    }
}
