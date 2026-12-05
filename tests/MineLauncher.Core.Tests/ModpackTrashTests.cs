using MineLauncher.Core.Modpacks;
using Xunit;

namespace MineLauncher.Core.Tests;

/// <summary>
/// The trash list must show the moment the build was deleted. Directory.Move keeps the source creation time,
/// so the date comes from the timestamp prefix of the trash folder name.
/// </summary>
public sealed class ModpackTrashTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ml-trash-" + Guid.NewGuid().ToString("N"));

    public ModpackTrashTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            // A junction left by a test must be unbound, not walked into by Directory.Delete(recursive: true).
            if (Directory.Exists(_root))
                ModpackLinker.DeleteDirectoryTree(_root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task List_UsesTheTimestampPrefix_AsDeletionTime()
    {
        var folder = Path.Combine(_root, "20260101-120000-build");
        await WriteManifestAsync(folder);

        var entries = await new ModpackTrashService(trashRoot: _root, backupsRoot: Path.Combine(_root, "backups")).ListAsync();

        var entry = Assert.Single(entries);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 1, 1, 12, 0, 0))), entry.DeletedAt);
    }

    [Fact]
    public async Task List_FallsBackToCreationTime_ForOldFolders()
    {
        var folder = Path.Combine(_root, "legacy-build");
        await WriteManifestAsync(folder);
        var created = new DateTime(2020, 5, 4, 3, 2, 1, DateTimeKind.Utc);
        Directory.SetCreationTimeUtc(folder, created);

        var entries = await new ModpackTrashService(trashRoot: _root, backupsRoot: Path.Combine(_root, "backups")).ListAsync();

        Assert.Equal(2020, Assert.Single(entries).DeletedAt.UtcDateTime.Year);
    }

    [Fact]
    public async Task DeletePermanently_UnlinksJunctions_AndKeepsSharedContent()
    {
        // The shared target lives outside the trash root: EmptyAsync deletes every folder under it.
        var target = Path.Combine(Path.GetTempPath(), "ml-trash-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        try
        {
            var marker = Path.Combine(target, "level.dat");
            await File.WriteAllTextAsync(marker, "world");

            var folder = Path.Combine(_root, "20260101-120000-build");
            await WriteManifestAsync(folder);
            Assert.True(ModpackLinker.TryCreateJunction(Path.Combine(folder, "saves"), target, out var error), error);

            var manifest = ModpackManifestJson.TryRead(folder)!;
            var service = new ModpackTrashService(trashRoot: _root, backupsRoot: Path.Combine(_root, "backups"));

            await service.DeletePermanentlyAsync(new TrashedModpack(folder, manifest, DateTimeOffset.UtcNow));

            Assert.False(Directory.Exists(folder));
            Assert.True(File.Exists(marker), "the junction target was deleted together with the trashed build");
        }
        finally
        {
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
        }
    }

    [Fact]
    public async Task Empty_UnlinksJunctions_AndKeepsSharedContent()
    {
        var target = Path.Combine(Path.GetTempPath(), "ml-trash-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        try
        {
            var marker = Path.Combine(target, "library.jar");
            await File.WriteAllTextAsync(marker, "library");

            var folder = Path.Combine(_root, "20260101-120000-build");
            await WriteManifestAsync(folder);
            Assert.True(ModpackLinker.TryCreateJunction(Path.Combine(folder, "libraries"), target, out var error), error);

            var service = new ModpackTrashService(trashRoot: _root, backupsRoot: Path.Combine(_root, "backups"));
            await service.EmptyAsync();

            Assert.False(Directory.Exists(folder));
            Assert.True(File.Exists(marker), "the junction target was deleted together with the trashed build");
        }
        finally
        {
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
        }
    }

    [Fact]
    public void SafeDirectoryMove_CopiesRealFilesAndKeepsJunctionsAsLinks()
    {
        // This is the cross-volume fallback: shared folders must stay links, never become copies of the target.
        var source = Path.Combine(_root, "source");
        var destination = Path.Combine(_root, "destination");
        var shared = Path.Combine(_root, "shared");
        Directory.CreateDirectory(Path.Combine(source, "mods"));
        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(source, "mods", "mod.jar"), "mod");
        File.WriteAllText(Path.Combine(shared, "world.dat"), "world");
        Assert.True(ModpackLinker.TryCreateJunction(Path.Combine(source, "saves"), shared, out var error), error);

        SafeDirectoryMove.CopyTree(source, destination);

        Assert.Equal("mod", File.ReadAllText(Path.Combine(destination, "mods", "mod.jar")));
        Assert.True(ModpackLinker.IsDirectoryLink(Path.Combine(destination, "saves")));
        Assert.True(File.Exists(Path.Combine(shared, "world.dat")), "the shared target must not be copied or removed");
        Assert.Equal("world", File.ReadAllText(Path.Combine(destination, "saves", "world.dat")));
    }

    [Fact]
    public void SafeDirectoryMove_MoveKeepsWorkingOnOneVolume()
    {
        var source = Path.Combine(_root, "source");
        var destination = Path.Combine(_root, "destination");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "file.txt"), "data");

        SafeDirectoryMove.Move(source, destination);

        Assert.False(Directory.Exists(source));
        Assert.Equal("data", File.ReadAllText(Path.Combine(destination, "file.txt")));
    }

    private static Task WriteManifestAsync(string folder)
    {
        var manifest = new ModpackManifest(
            Name: "Build",
            Source: "custom",
            VersionId: "build",
            McVersion: "1.21.1",
            Loader: "vanilla",
            LoaderVersion: null,
            LaunchVersionName: "1.21.1",
            FolderName: "build",
            OriginalFileName: string.Empty,
            ImportedAt: DateTimeOffset.UtcNow,
            Junction: false,
            CopyFallback: false,
            FilesOk: 0,
            FilesFailed: 0);

        return ModpackManifestJson.WriteAsync(folder, manifest, CancellationToken.None);
    }
}
