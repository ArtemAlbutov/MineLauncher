using MineLauncher.Core.Modpacks;
using Xunit;

namespace MineLauncher.Core.Tests;

public sealed class AttachedBuildTests
{
    private static string TempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "ml-attach-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string InstanceWithVersion(string root, string versionId, string? json = null)
    {
        var instance = Path.Combine(root, "instance");
        var versionDir = Path.Combine(instance, "versions", versionId);
        Directory.CreateDirectory(versionDir);
        File.WriteAllText(Path.Combine(versionDir, versionId + ".json"), json ?? $$"""{"id":"{{versionId}}"}""");
        return instance;
    }

    [Fact]
    public void VersionFolderBecomesLinkedBuild()
    {
        var root = TempDir();
        try
        {
            var instance = InstanceWithVersion(root, "1.21.1");

            var manifest = AttachedBuildService.TryCreateManifest(instance, "my-build");

            Assert.NotNull(manifest);
            Assert.True(manifest!.IsLinked);
            Assert.Equal("my-build", manifest.FolderName);
            Assert.Equal("1.21.1", manifest.LaunchVersionName);
            Assert.Equal("1.21.1", manifest.McVersion);
            Assert.Equal("vanilla", manifest.Loader);
            Assert.Equal(Path.GetFullPath(instance), manifest.SourcePath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LoaderIsReadFromVersionJson()
    {
        var root = TempDir();
        try
        {
            const string id = "fabric-loader-0.16.5-1.21.1";
            var instance = InstanceWithVersion(root, id, """
                {
                  "id": "fabric-loader-0.16.5-1.21.1",
                  "inheritsFrom": "1.21.1",
                  "libraries": [ { "name": "net.fabricmc:fabric-loader:0.16.5" } ]
                }
                """);

            var manifest = AttachedBuildService.TryCreateManifest(instance, "fabric-build");

            Assert.NotNull(manifest);
            Assert.Equal("1.21.1", manifest!.McVersion);
            Assert.Equal("fabric", manifest.Loader);
            Assert.Equal(id, manifest.LaunchVersionName);
            Assert.True(manifest.IsLinked);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ExistingLauncherBuildKeepsItsData()
    {
        var root = TempDir();
        try
        {
            var instance = Path.Combine(root, "old-build");
            Directory.CreateDirectory(instance);
            File.WriteAllText(Path.Combine(instance, ModpackManifest.ManifestFileName), """
                {
                  "Name": "Старая сборка",
                  "Source": "modrinth",
                  "VersionId": "fabric-loader-0.15.0-1.20.1",
                  "McVersion": "1.20.1",
                  "Loader": "fabric",
                  "LoaderVersion": "0.15.0",
                  "LaunchVersionName": "fabric-loader-0.15.0-1.20.1",
                  "FolderName": "old-build",
                  "OriginalFileName": "pack.mrpack",
                  "ImportedAt": "2026-01-01T00:00:00+00:00",
                  "Junction": true,
                  "CopyFallback": false,
                  "FilesOk": 10,
                  "FilesFailed": 0,
                  "Type": "imported",
                  "MaxRamMb": 6144
                }
                """);

            var manifest = AttachedBuildService.TryCreateManifest(instance, "adopted");

            Assert.NotNull(manifest);
            Assert.Equal("adopted", manifest!.FolderName);
            Assert.Equal("Старая сборка", manifest.Name);
            Assert.Equal("fabric-loader-0.15.0-1.20.1", manifest.LaunchVersionName);
            Assert.Equal(6144, manifest.MaxRamMb);
            Assert.Equal("1.20.1", manifest.McVersion);
            Assert.True(manifest.IsLinked);
            Assert.False(manifest.Junction);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AttachWritesManifestHolderAndKeepsFilesInPlace()
    {
        var root = TempDir();
        try
        {
            var modpacksRoot = Path.Combine(root, "modpacks");
            Directory.CreateDirectory(modpacksRoot);
            var instance = InstanceWithVersion(root, "1.21.1");

            var service = new AttachedBuildService();
            var manifest = await service.AttachAsync(modpacksRoot, instance);

            Assert.NotNull(manifest);
            var holder = Path.Combine(modpacksRoot, manifest!.FolderName);
            Assert.True(Directory.Exists(holder));
            Assert.True(File.Exists(Path.Combine(holder, ModpackManifest.ManifestFileName)));

            // The files were not copied: the version still lives only in the attached folder.
            Assert.True(Directory.Exists(Path.Combine(instance, "versions", "1.21.1")));
            Assert.False(Directory.Exists(Path.Combine(holder, "versions")));

            // A second attach of the same folder gets its own holder instead of overwriting the first one.
            var second = await service.AttachAsync(modpacksRoot, instance);
            Assert.NotNull(second);
            Assert.NotEqual(manifest.FolderName, second!.FolderName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void EmptyFolderAndNestedRootAreRejected()
    {
        var root = TempDir();
        try
        {
            var empty = Path.Combine(root, "empty");
            Directory.CreateDirectory(empty);

            Assert.Null(AttachedBuildService.TryCreateManifest(empty, "empty"));

            // Attaching a folder from inside the modpacks root would nest one build in another.
            Assert.True(AttachedBuildService.IsInside(root, Path.Combine(root, "sub")));
            Assert.False(AttachedBuildService.IsInside(root, root + "-other"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
