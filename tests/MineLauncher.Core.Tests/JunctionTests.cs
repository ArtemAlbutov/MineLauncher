using System.Diagnostics;
using System.Runtime.InteropServices;
using MineLauncher.Core.Modpacks;

namespace MineLauncher.Core.Tests;

/// <summary>
/// Modpack folders are junctions into a shared game directory. Deleting a modpack must delete the link,
/// never walk into the target — otherwise "delete modpack" would wipe the shared libraries/assets.
/// This pins the .NET behaviour we rely on down with a real junction created by <c>mklink /J</c>.
/// </summary>
public sealed class JunctionTests
{
    private static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    [Fact]
    public void DeleteRecursive_OnJunction_KeepsTarget()
    {
        if (!IsWindows)
            return;

        var root = Path.Combine(Path.GetTempPath(), "minelauncher-junction-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(root, "target");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(target);
        var marker = Path.Combine(target, "marker.txt");
        File.WriteAllText(marker, "shared-assets");

        try
        {
            CreateJunction(link, target);

            Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint),
                "setup failed: link is not a reparse point");

            Directory.Delete(link, recursive: true);

            Assert.False(Directory.Exists(link));
            Assert.True(Directory.Exists(target), "target was deleted together with the junction");
            Assert.True(File.Exists(marker), "target content was deleted together with the junction");
        }
        finally
        {
            // Safety: never let the test itself follow the link when cleaning up.
            if (Directory.Exists(link) && new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(link, recursive: false);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryCreateJunction_LinksFolderWithoutCmd()
    {
        if (!IsWindows)
            return;

        var root = Path.Combine(Path.GetTempPath(), "minelauncher-junction-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(root, "target");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(target);
        var marker = Path.Combine(target, "marker.txt");
        File.WriteAllText(marker, "shared-assets");

        try
        {
            Assert.True(ModpackLinker.TryCreateJunction(link, target, out var error), error);
            Assert.True(ModpackLinker.IsDirectoryLink(link), "created entry is not a junction");
            Assert.True(File.Exists(Path.Combine(link, "marker.txt")), "junction does not resolve to the target");

            ModpackLinker.RemoveLinkForCleanup(link);

            // The unbind clears the reparse data and leaves a plain empty folder; the target is untouched.
            Assert.False(ModpackLinker.IsDirectoryLink(link));
            if (Directory.Exists(link))
                Directory.Delete(link, recursive: false);

            Assert.False(Directory.Exists(link));
            Assert.True(Directory.Exists(target), "target was deleted together with the junction");
            Assert.True(File.Exists(marker), "target content was deleted together with the junction");
        }
        finally
        {
            if (Directory.Exists(link) && new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(link, recursive: false);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void CreateJunction(string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(process.ExitCode == 0, $"mklink /J failed: {stdout}{stderr}");
    }
}
