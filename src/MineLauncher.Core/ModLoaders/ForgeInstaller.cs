using CmlLib.Core;
using CmlLib.Core.Installers;
using CmlLib.Core.Installer.Forge;
using MineLauncher.Core.Services;
using ForgeInstallerLib = CmlLib.Core.Installer.Forge.ForgeInstaller;
using ForgeOptionsLib = CmlLib.Core.Installer.Forge.ForgeInstallOptions;

namespace MineLauncher.Core.ModLoaders;

/// <summary>Forge loader backed by <c>CmlLib.Core.Installer.Forge</c>.</summary>
public sealed class ForgeInstaller : IModLoaderInstaller
{
    private readonly MinecraftLauncher _launcher;

    public ForgeInstaller(MinecraftLauncher launcher)
    {
        _launcher = launcher;
    }

    public string Id => ModLoaderIds.Forge;

    public string DisplayName => "Forge";

    public Task<IReadOnlyList<string>> GetLoaderVersionsAsync(string mcVersion, CancellationToken cancellationToken)
        => MinecraftLaunchService.RunSerializedAsync<IReadOnlyList<string>>(async () =>
        {
            var installer = new ForgeInstallerLib(_launcher);
            var versions = await installer.GetForgeVersions(mcVersion).WaitAsync(cancellationToken).ConfigureAwait(false);

            // Newest first, using real version ordering (47.2.0 > 47.10.0 is wrong for plain string sorting).
            return versions
                .OrderByDescending(v => v.ForgeVersionName, ModLoaderVersionComparer.Instance)
                .Select(v => v.ForgeVersionName)
                .ToList();
        }, cancellationToken);



    public Task<string> InstallAsync(
        string mcVersion,
        string loaderVersion,
        IProgress<InstallerProgressChangedEventArgs>? progress,
        CancellationToken cancellationToken)
        => MinecraftLaunchService.RunSerializedAsync(async () =>
        {
            // Version ids follow the installer naming: "{mc}-forge-{loader}".
            var existing = FindInstalledVersion(mcVersion, loaderVersion);
            if (existing is not null)
            {
                progress?.Report(new InstallerProgressChangedEventArgs(1, 1, existing, InstallerEventType.Done));
                return existing;
            }

            var installer = new ForgeInstallerLib(_launcher);
            var options = new ForgeOptionsLib
            {
                FileProgress = progress,
                CancellationToken = cancellationToken,
                SkipIfAlreadyInstalled = true
            };

            return await installer.Install(mcVersion, loaderVersion, options).WaitAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Looks for an installed "{mc}-forge-{loader}" version.</summary>
    internal string? FindInstalledVersion(string mcVersion, string loaderVersion)
    {
        var folder = $"{mcVersion}-forge-{loaderVersion}";
        return InstalledVersionLookup.Find(_launcher.MinecraftPath.Versions, folder, folder, mcVersion);
    }
}
