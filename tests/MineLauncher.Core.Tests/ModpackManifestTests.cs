using System.Text.Json;
using MineLauncher.Core.Modpacks;

namespace MineLauncher.Core.Tests;

/// <summary>
/// The manifest is user data and can be hand-edited. Its FolderName decides which folder a delete or a move
/// touches, so it must only ever be a plain child of the modpacks root.
/// </summary>
public sealed class ModpackManifestTests
{
    [Theory]
    [InlineData("My build")]
    [InlineData("Моя сборка (2)")]
    [InlineData("build_2026-01")]
    [InlineData("COM10")]
    public void IsValidFolderName_AcceptsPlainNames(string name)
        => Assert.True(ModpackManifest.IsValidFolderName(name));

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../evil")]
    [InlineData(@"..\evil")]
    [InlineData(@"C:\Windows")]
    [InlineData("sub/dir")]
    [InlineData(@"sub\dir")]
    [InlineData("name.")]
    [InlineData(" name")]
    public void IsValidFolderName_RejectsTraversalAndPaths(string name)
        => Assert.False(ModpackManifest.IsValidFolderName(name));

    [Theory]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("NUL")]
    [InlineData("PRN.log")]
    [InlineData("COM1")]
    [InlineData("LPT9")]
    public void IsValidFolderName_RejectsWindowsDeviceNames(string name)
        => Assert.False(ModpackManifest.IsValidFolderName(name));

    [Fact]
    public void ResolveFolder_StaysInsideRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "minelauncher-manifest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var expected = Path.Combine(Path.GetFullPath(root), "build");
            Assert.Equal(expected, ModpackManifest.ResolveFolder(root, "build"));

            Assert.Null(ModpackManifest.ResolveFolder(root, ".."));
            Assert.Null(ModpackManifest.ResolveFolder(root, @"..\..\Windows"));
            Assert.Null(ModpackManifest.ResolveFolder(root, @"C:\Windows"));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryRead_RejectsManifestWithTraversalFolderName()
    {
        var folder = Path.Combine(Path.GetTempPath(), "minelauncher-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var manifest = new ModpackManifest(
                "Evil", "custom", "v1", "1.21.1", "vanilla", null, "1.21.1",
                @"..\..\Windows", string.Empty, DateTimeOffset.UtcNow, false, false, 0, 0);

            File.WriteAllText(
                Path.Combine(folder, ModpackManifest.ManifestFileName),
                JsonSerializer.Serialize(manifest));

            Assert.Null(ModpackManifestJson.TryRead(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("1.21.11")]
    [InlineData("fabric-loader-0.16.9-1.21.1")]
    [InlineData("1.20.1-forge-47.2.20")]
    public void IsValidVersionName_AcceptsCmlLibIds(string name)
        => Assert.True(ModpackManifest.IsValidVersionName(name));

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData(@"..\evil")]
    [InlineData("sub/dir")]
    [InlineData(@"C:\Windows")]
    [InlineData("1.21.1 ")]
    public void IsValidVersionName_RejectsPaths(string name)
        => Assert.False(ModpackManifest.IsValidVersionName(name));

    [Theory]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("COM7")]
    public void IsValidVersionName_RejectsWindowsDeviceNames(string name)
        => Assert.False(ModpackManifest.IsValidVersionName(name));

    [Fact]
    public void TryRead_WithMatchRequired_RejectsAnotherFolderName()
    {
        var folder = Path.Combine(Path.GetTempPath(), "minelauncher-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var manifest = new ModpackManifest(
                "Good", "custom", "v1", "1.21.1", "vanilla", null, "1.21.1",
                "another-folder", string.Empty, DateTimeOffset.UtcNow, false, false, 0, 0);

            File.WriteAllText(
                Path.Combine(folder, ModpackManifest.ManifestFileName),
                JsonSerializer.Serialize(manifest));

            Assert.NotNull(ModpackManifestJson.TryRead(folder));
            Assert.Null(ModpackManifestJson.TryRead(folder, requireFolderNameMatch: true));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TryRead_FallsBackToTheContainingFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "minelauncher-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var manifest = new ModpackManifest(
                "Good", "custom", "v1", "1.21.1", "vanilla", null, "1.21.1",
                string.Empty, string.Empty, DateTimeOffset.UtcNow, false, false, 0, 0);

            File.WriteAllText(
                Path.Combine(folder, ModpackManifest.ManifestFileName),
                JsonSerializer.Serialize(manifest));

            var read = ModpackManifestJson.TryRead(folder);
            Assert.NotNull(read);
            Assert.Equal(Path.GetFileName(folder), read!.FolderName);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
