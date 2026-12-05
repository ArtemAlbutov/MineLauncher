using CmlLib.Core;
using CmlLib.Core.Files;
using CmlLib.Core.Installers;
using MineLauncher.Core.Services;
using Xunit;

namespace MineLauncher.Core.Tests;

/// <summary>
/// A version that is already on disk must not be downloaded again. CmlLib's default installer verifies the
/// SHA-1 of every file on every install, which turned launching an installed version into minutes of disk work
/// and re-downloaded files whose hash did not match. The launcher therefore sizes the download pipeline up and
/// accepts an existing file by size only.
/// </summary>
public sealed class InstallerTuningTests
{
    [Fact]
    public void SharedLauncher_UsesTunedInstaller_ThatTrustsExistingFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "ml-installer-" + Guid.NewGuid().ToString("N"));
        try
        {
            var launcher = MinecraftLaunchService.CreateSharedLauncher(new MinecraftPath(root));

            var installer = Assert.IsType<ParallelGameInstaller>(launcher.GameInstaller);
            Assert.Equal(MinecraftLaunchService.InstallCheckerCount, installer.MaxChecker);
            Assert.Equal(MinecraftLaunchService.InstallDownloaderCount, installer.MaxDownloader);
            Assert.Equal(MinecraftLaunchService.InstallQueueCapacity, installer.BoundedCapacity);

            // The "already downloaded" decision: file exists and has the expected length.
            Assert.True(installer.CheckFileSize);
            Assert.False(installer.CheckFileChecksum);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Installer_DoesNotTouchExistingFile_EvenWhenItsHashWouldNotMatch()
    {
        var root = Path.Combine(Path.GetTempPath(), "ml-installer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "client.jar");
            await File.WriteAllBytesAsync(file, new byte[64]);
            var before = File.GetLastWriteTimeUtc(file);

            var installer = new ParallelGameInstaller(
                MinecraftLaunchService.InstallCheckerCount,
                MinecraftLaunchService.InstallDownloaderCount,
                MinecraftLaunchService.InstallQueueCapacity,
                new HttpClient())
            {
                CheckFileSize = true,
                CheckFileChecksum = false
            };

            var gameFile = new GameFile("client.jar")
            {
                Path = file,
                // Deliberately wrong: with checksum checking on, this file would be re-downloaded from the
                // unreachable URL below and the test would fail with a connection error.
                Hash = new string('0', 40),
                Size = 64,
                Url = "http://127.0.0.1:1/never"
            };

            await installer.Install(new[] { gameFile }, null, null, CancellationToken.None);

            Assert.Equal(64, new FileInfo(file).Length);
            Assert.Equal(before, File.GetLastWriteTimeUtc(file));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
