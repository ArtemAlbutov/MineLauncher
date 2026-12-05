using CmlLib.Core;
using CmlLib.Core.Installers;
using CmlLib.Core.ModLoaders.FabricMC;
using MineLauncher.Core.Services;

namespace MineLauncher.Core.ModLoaders;

/// <summary>
/// Fabric loader. <see cref="FabricInstaller"/> ships inside CmlLib.Core itself,
/// there is no separate CmlLib.Core.Installer.Fabric package.
/// </summary>
public sealed class FabricInstaller : IModLoaderInstaller
{
    private readonly MinecraftPath _path;
    private readonly MinecraftLauncher _launcher;
    private readonly HttpClient _httpClient;

    public FabricInstaller(MinecraftPath path, HttpClient httpClient, MinecraftLauncher? launcher = null)
    {
        _path = path;
        _httpClient = httpClient;
        // Shared with the launch service: its cached version list replaces the extra "is it installed" read.
        _launcher = launcher ?? MinecraftLaunchService.CreateSharedLauncher(path);
    }

    public string Id => ModLoaderIds.Fabric;

    public string DisplayName => "Fabric";

    public async Task<IReadOnlyList<string>> GetLoaderVersionsAsync(string mcVersion, CancellationToken cancellationToken)
    {
        var installers = await new CmlLib.Core.ModLoaders.FabricMC.FabricInstaller(_httpClient)
            .GetLoaders(mcVersion)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        // Stable builds first, then by real version order (0.20.0 is newer than 0.9.3, plain strings disagree).
        // The Fabric API may report a null version for partially published builds; those cannot be installed.
        return installers
            .OrderByDescending(l => l.Stable)
            .ThenByDescending(l => l.Version, ModLoaderVersionComparer.Instance)
            .Select(l => l.Version)
            .Where(version => !string.IsNullOrWhiteSpace(version))
            .Select(version => version!)
            .ToList();
    }

    public Task<string> InstallAsync(
        string mcVersion,
        string loaderVersion,
        IProgress<InstallerProgressChangedEventArgs>? progress,
        CancellationToken cancellationToken)
        => MinecraftLaunchService.RunSerializedAsync(async () =>
        {
            var versionName = CmlLib.Core.ModLoaders.FabricMC.FabricInstaller.GetVersionName(mcVersion, loaderVersion);
            cancellationToken.ThrowIfCancellationRequested();

            // Already installed: the installer would rewrite identical files, just report the name.
            var versions = await _launcher.GetAllVersionsAsync(cancellationToken).ConfigureAwait(false);
            if (versions.Contains(versionName))
            {
                progress?.Report(new InstallerProgressChangedEventArgs(1, 1, versionName, InstallerEventType.Done));
                return versionName;
            }

            var installer = new CmlLib.Core.ModLoaders.FabricMC.FabricInstaller(_httpClient);
            return await installer.Install(mcVersion, loaderVersion, _path).WaitAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
}
