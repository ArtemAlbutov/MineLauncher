using System.Text;
using MineLauncher.Core.Modpacks;

namespace MineLauncher.Core.Tests;

/// <summary>
/// Linking and deleting a modpack must never touch the shared game data: a junction is deleted as a link,
/// an existing copy fallback is never retried as a link, and a real folder is deleted only after confirmation.
/// </summary>
public sealed class ModpackLinkerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "minelauncher-link-" + Guid.NewGuid().ToString("N"));

    public ModpackLinkerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            RemoveTree(_root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Deletes a tree without ever following a link: junctions are unbound (reparse data cleared) and then
    /// removed as an empty folder. Directory.Delete(recursive: true) is not trusted with reparse points here.
    /// </summary>
    private static void RemoveTree(string root)
    {
        if (!Directory.Exists(root))
            return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            if (Directory.Exists(entry))
            {
                if (ModpackLinker.IsDirectoryLink(entry))
                {
                    ModpackLinker.RemoveLinkForCleanup(entry);
                    Directory.Delete(entry, recursive: false);
                    continue;
                }

                RemoveTree(entry);
                continue;
            }

            File.Delete(entry);
        }

        Directory.Delete(root, recursive: false);
    }

    private string ModpacksRoot => Path.Combine(_root, "modpacks");
    private string SharedRoot => Path.Combine(_root, "shared");

    [Fact]
    public async Task EnsureLinks_CreatesJunctions_AndKeepsSharedData()
    {
        var manifest = await ArrangeConsole();
        await WriteSharedAsset();

        var result = await new ModpackLinker().EnsureLinksAsync(manifest, ModpacksRoot, SharedRoot);

        Assert.Equal(ModpackLinkStatus.Linked, result.Status);
        Assert.True(result.Manifest!.Junction);
        Assert.False(result.Manifest.CopyFallback);

        foreach (var folder in ModpackManifest.SharedFolders)
            Assert.True(ModpackLinker.IsReparsePoint(Folder(manifest, folder)), $"{folder} is not a junction");

        // The manifest on disk was updated atomically.
        var reloaded = ModpackManifestJson.TryRead(ModpackFolder(manifest))!;
        Assert.True(reloaded.Junction);
    }

    [Fact]
    public async Task EnsureLinks_IsIdempotent()
    {
        var manifest = await ArrangeConsole();
        var linker = new ModpackLinker();

        var first = await linker.EnsureLinksAsync(manifest, ModpacksRoot, SharedRoot);
        var second = await linker.EnsureLinksAsync(first.Manifest!, ModpacksRoot, SharedRoot);

        Assert.Equal(ModpackLinkStatus.Linked, second.Status);
        Assert.Contains("уже связаны", second.Message);
    }

    [Fact]
    public async Task EnsureLinks_DoesNotRetryJunction_AfterCopyFallback()
    {
        var manifest = await ArrangeConsole();
        var fallback = manifest with { CopyFallback = true };
        await ModpackManifestJson.WriteAsync(ModpackFolder(manifest), fallback, CancellationToken.None);

        var result = await new ModpackLinker().EnsureLinksAsync(fallback, ModpacksRoot, SharedRoot);

        Assert.Equal(ModpackLinkStatus.Copied, result.Status);
        Assert.False(ModpackLinker.IsReparsePoint(Folder(manifest, "libraries")));
    }

    [Fact]
    public async Task EnsureLinks_CreatesEmptySharedFolders()
    {
        var manifest = await ArrangeConsole();

        await new ModpackLinker().EnsureLinksAsync(manifest, ModpacksRoot, SharedRoot);

        foreach (var folder in ModpackManifest.SharedFolders)
            Assert.True(Directory.Exists(Path.Combine(SharedRoot, folder)), $"{folder} was not created in the shared root");
    }

    [Fact]
    public async Task DeleteModpack_KeepsSharedData()
    {
        var manifest = await ArrangeConsole();
        await WriteSharedAsset();
        var linker = new ModpackLinker();
        var linked = (await linker.EnsureLinksAsync(manifest, ModpacksRoot, SharedRoot)).Manifest!;
        Directory.CreateDirectory(Path.Combine(ModpackFolder(linked), "mods"));
        await File.WriteAllTextAsync(Path.Combine(ModpackFolder(linked), "mods", "x.jar"), "mod");

        var result = await linker.DeleteModpackAsync(linked, ModpacksRoot);

        Assert.True(result.Success);
        Assert.False(Directory.Exists(ModpackFolder(linked)));
        var asset = Path.Combine(SharedRoot, "assets", "objects", "aa", "marker");
        Assert.True(File.Exists(asset), "shared assets were deleted together with the modpack");
    }

    [Fact]
    public async Task DeleteModpack_NonLinkFolder_RequiresConfirmation()
    {
        var manifest = await ArrangeConsole();
        // A real folder instead of a junction, e.g. replaced by hand.
        Directory.CreateDirectory(Folder(manifest, "libraries"));
        await File.WriteAllTextAsync(Path.Combine(Folder(manifest, "libraries"), "lib.jar"), "data");

        var result = await new ModpackLinker(confirmation: NeverConfirmService.Instance)
            .DeleteModpackAsync(manifest, ModpacksRoot);

        Assert.Equal(ModpackDeleteStatus.Cancelled, result.Status);
        Assert.Contains(result.Warnings, w => w.Contains("libraries/"));
        Assert.True(Directory.Exists(ModpackFolder(manifest)), "modpack must survive a declined confirmation");
        Assert.True(File.Exists(Path.Combine(Folder(manifest, "libraries"), "lib.jar")));
    }

    [Fact]
    public async Task DeleteModpack_NonLinkFolder_DeletesAfterConfirmation()
    {
        var manifest = await ArrangeConsole();
        Directory.CreateDirectory(Folder(manifest, "libraries"));
        await File.WriteAllTextAsync(Path.Combine(Folder(manifest, "libraries"), "lib.jar"), "data");

        var result = await new ModpackLinker(confirmation: AlwaysConfirmService.Instance)
            .DeleteModpackAsync(manifest, ModpacksRoot);

        Assert.True(result.Success);
        Assert.False(Directory.Exists(ModpackFolder(manifest)));
    }

    [Fact]
    public async Task EnsureLinks_KeepsExistingDanglingJunction()
    {
        var manifest = await ArrangeConsole();
        var sharedAssets = Path.Combine(SharedRoot, "assets");
        Directory.CreateDirectory(sharedAssets);
        var linkPath = Folder(manifest, "assets");
        Assert.True(ModpackLinker.TryCreateJunction(linkPath, sharedAssets, out var error), error);

        // The target is gone, but the link is still there (Directory.Exists may resolve the plain folder name
        // of a dangling junction on some systems, so only the reparse check is meaningful here).
        Directory.Delete(sharedAssets, recursive: true);
        Assert.True(ModpackLinker.IsDirectoryLink(linkPath));

        await new ModpackLinker().EnsureLinksAsync(manifest, ModpacksRoot, SharedRoot);

        Assert.True(ModpackLinker.IsDirectoryLink(linkPath), "dangling junction was replaced instead of being kept");
        Assert.True(Directory.Exists(Path.Combine(SharedRoot, "assets")));
    }

    [Fact]
    public async Task ReleaseForeignLinks_DropsLinkToAnotherGameFolder_AndKeepsItsContent()
    {
        var manifest = await ArrangeConsole();

        // versions/ linked to a folder that is not this launcher's own game directory (another launcher).
        var foreignVersions = Path.Combine(_root, "other-launcher", "versions");
        Directory.CreateDirectory(Path.Combine(foreignVersions, "fabric-loader-0.16.10-1.20.1"));
        var linkPath = Folder(manifest, "versions");
        Assert.True(ModpackLinker.TryCreateJunction(linkPath, foreignVersions, out var error), error);

        var updated = await new ModpackLinker().ReleaseForeignLinksAsync(
            manifest with { Junction = true }, ModpacksRoot, SharedRoot);

        Assert.False(ModpackLinker.IsDirectoryLink(linkPath));
        Assert.False(updated.Junction);
        Assert.True(Directory.Exists(Path.Combine(foreignVersions, "fabric-loader-0.16.10-1.20.1")),
            "the linked folder is not the launcher's and must never be deleted");

        // The next launch then links it to the launcher's own game directory.
        var result = await new ModpackLinker().EnsureLinksAsync(updated, ModpacksRoot, SharedRoot);
        Assert.Equal(ModpackLinkStatus.Linked, result.Status);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(SharedRoot, "versions")),
            Path.GetFullPath(new DirectoryInfo(linkPath).LinkTarget!),
            ignoreCase: true);
    }

    [Fact]
    public async Task ReleaseForeignLinks_KeepsLinksIntoTheOwnGameFolder()
    {
        var manifest = await ArrangeConsole();
        var own = await new ModpackLinker().EnsureLinksAsync(manifest, ModpacksRoot, SharedRoot);

        var unchanged = await new ModpackLinker().ReleaseForeignLinksAsync(
            own.Manifest!, ModpacksRoot, SharedRoot);

        Assert.True(unchanged.Junction);
        Assert.True(ModpackLinker.IsDirectoryLink(Folder(manifest, "versions")));
    }

    [Fact]
    public async Task DeleteModpack_MissingFolder_IsReported()
    {
        // Not Arranged: the folder itself has to be absent.
        var manifest = await ArrangeConsole();
        Directory.Delete(ModpackFolder(manifest), recursive: true);

        var result = await new ModpackLinker().DeleteModpackAsync(manifest, ModpacksRoot);

        Assert.Equal(ModpackDeleteStatus.MissingModpack, result.Status);
    }

    // ---------- helpers ----------

    private async Task<ModpackManifest> ArrangeConsole()
    {
        var manifest = new ModpackManifest(
            // A fresh version id per test: FolderName is the key the manifest is looked up by.
            Name: "Test", Source: "modrinth", VersionId: Guid.NewGuid().ToString("N"), McVersion: "1.20.1",
            Loader: "fabric", LoaderVersion: "0.16.10", LaunchVersionName: "fabric-loader-0.16.10-1.20.1",
            FolderName: "mp-1", OriginalFileName: "mp.mrpack", ImportedAt: DateTimeOffset.UtcNow,
            Junction: false, CopyFallback: false, FilesOk: 0, FilesFailed: 0);

        await ModpackManifestJson.WriteAsync(ModpackFolder(manifest), manifest, CancellationToken.None);
        return manifest;
    }

    private async Task WriteSharedAsset()
    {
        var dir = Path.Combine(SharedRoot, "assets", "objects", "aa");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "marker"), "shared", Encoding.UTF8);
    }

    private static void RemoveLinks(string root)
    {
        if (!Directory.Exists(root))
            return;

        foreach (var child in Directory.GetDirectories(root))
        {
            if (!ModpackLinker.IsDirectoryLink(child))
                continue;

            ModpackLinker.RemoveLinkForCleanup(child);

            // The unbind only clears the reparse data; the now-empty folder entry is still there.
            try
            {
                Directory.Delete(child, recursive: false);
            }
            catch (IOException)
            {
            }
        }
    }

    private string ModpackFolder(ModpackManifest manifest) => Path.Combine(ModpacksRoot, manifest.FolderName);

    private string Folder(ModpackManifest manifest, string name) => Path.Combine(ModpackFolder(manifest), name);
}
