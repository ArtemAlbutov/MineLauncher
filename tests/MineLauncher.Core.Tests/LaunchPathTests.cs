using CmlLib.Core;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Services;
using Xunit;

namespace MineLauncher.Core.Tests;

/// <summary>
/// The launcher must work on the folder it is given. CmlLib's CreateDefault() points at %APPDATA%\.minecraft and
/// an explicit VersionLoader makes that default final, which used to install and launch from ".minecraft" while
/// the launcher reported its own folder.
/// </summary>
public sealed class LaunchPathTests
{
    [Fact]
    public void SharedLauncher_StaysOnTheRequestedGameFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "ml-launchpath-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = new MinecraftPath(root);
            var launcher = MinecraftLaunchService.CreateSharedLauncher(path);

            Assert.Equal(path.BasePath, launcher.MinecraftPath.BasePath, ignoreCase: true);
            Assert.Equal(path.Versions, launcher.MinecraftPath.Versions, ignoreCase: true);
            Assert.DoesNotContain(".minecraft", launcher.MinecraftPath.Versions, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Service_UsesTheGameFolderItWasGiven()
    {
        var root = Path.Combine(Path.GetTempPath(), "ml-launchpath-" + Guid.NewGuid().ToString("N"));
        try
        {
            var service = new MinecraftLaunchService(root);
            Assert.Equal(Path.GetFullPath(root), service.GameDirectory, ignoreCase: true);
            Assert.Equal(Path.Combine(root, "versions"), service.Launcher.MinecraftPath.Versions, ignoreCase: true);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SharedFolder_KeepsRealInstanceContent()
    {
        // An attached instance owns its versions/: the launcher's own list must not replace it, otherwise a
        // version installed only in that folder can never be launched.
        var root = Path.Combine(Path.GetTempPath(), "ml-shared-" + Guid.NewGuid().ToString("N"));
        try
        {
            var local = Path.Combine(root, "instance", "versions");
            var shared = Path.Combine(root, "main", "versions");
            Directory.CreateDirectory(local);
            File.WriteAllText(Path.Combine(local, "1.21.1.json"), "{}");

            Assert.Equal(local, MinecraftLaunchService.ChooseSharedFolder(local, shared));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SharedFolder_UsesTheMainRoot_WhenLocalIsMissingOrEmpty()
    {
        var root = Path.Combine(Path.GetTempPath(), "ml-shared-" + Guid.NewGuid().ToString("N"));
        try
        {
            var shared = Path.Combine(root, "main", "versions");
            var empty = Path.Combine(root, "instance", "versions");
            Directory.CreateDirectory(empty);

            Assert.Equal(shared, MinecraftLaunchService.ChooseSharedFolder(Path.Combine(root, "missing"), shared));
            Assert.Equal(shared, MinecraftLaunchService.ChooseSharedFolder(empty, shared));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SharedFolder_UsesTheMainRoot_WhenLocalIsJunction()
    {
        // An imported modpack links versions/ to the main game directory: a junction is shared, not local.
        var root = Path.Combine(Path.GetTempPath(), "ml-shared-" + Guid.NewGuid().ToString("N"));
        var link = Path.Combine(root, "instance", "versions");
        try
        {
            var target = Path.Combine(root, "main", "versions");
            var shared = Path.Combine(root, "configured", "versions");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "1.21.1.json"), "{}");

            Assert.True(ModpackLinker.TryCreateJunction(link, target, out var error), error);

            Assert.Equal(shared, MinecraftLaunchService.ChooseSharedFolder(link, shared));
        }
        finally
        {
            if (ModpackLinker.IsDirectoryLink(link))
            {
                ModpackLinker.RemoveLinkForCleanup(link);
                if (Directory.Exists(link))
                    Directory.Delete(link, recursive: false);
            }

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
