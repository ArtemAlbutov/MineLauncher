using System.Text.RegularExpressions;
using CmlLib.Core;
using CmlLib.Core.Installers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.Core.Services;

namespace MineLauncher.Core.ModLoaders;

/// <summary>
/// Facade over the mod loader installers: exposes them to the UI and classifies installed versions
/// into vanilla / loader combinations.
/// </summary>
public sealed partial class ModLoaderService
{
    private readonly MinecraftLauncher _launcher;
    private readonly IReadOnlyList<IModLoaderInstaller> _installers;
    private readonly ILogger<ModLoaderService> _logger;

    public ModLoaderService(MinecraftLauncher launcher, IEnumerable<IModLoaderInstaller> installers, ILogger<ModLoaderService>? logger = null)
    {
        _launcher = launcher;
        _installers = installers.ToList();
        _logger = logger ?? NullLogger<ModLoaderService>.Instance;
    }

    public IReadOnlyList<IModLoaderInstaller> GetInstallers() => _installers;

    public IModLoaderInstaller? FindInstaller(string id)
        => _installers.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Installs a loader through the matching installer and returns the CmlLib version id it created.
    /// Reinstalling an installed combination is a cheap no-op inside the installer.
    /// </summary>
    public async Task<string> InstallAsync(
        string loaderId,
        string mcVersion,
        string loaderVersion,
        IProgress<InstallerProgressChangedEventArgs>? progress,
        CancellationToken cancellationToken)
    {
        var installer = FindInstaller(loaderId)
                        ?? throw new InvalidOperationException($"Загрузчик {loaderId} не поддерживается");

        _logger.LogInformation(
            "Установка загрузчика {Loader} {LoaderVersion} для Minecraft {McVersion}...",
            loaderId, loaderVersion, mcVersion);

        // The version is entered with its real game version: the hub entry names what is being downloaded.
        var installKey = $"loader:{loaderId}-{loaderVersion}-{mcVersion}";
        var stageLabel = $"{loaderId} {loaderVersion} для {mcVersion}";

        string versionName;
        using (MinecraftLaunchService.ProgressHub.Begin(installKey, stageLabel, $"Загрузчик {loaderId}"))
        {
            var hubProgress = new HubProgress(MinecraftLaunchService.ProgressHub, installKey, stageLabel, progress);
            versionName = await installer.InstallAsync(mcVersion, loaderVersion, hubProgress, cancellationToken)
                .ConfigureAwait(false);
        }

        // The name written into the manifest is the one CmlLib answered with, never a name built by hand: when an
        // installer rewrites a loader version (or a shorthand like "latest" resolves differently), the two differ
        // and the launch then looks for a version that does not exist.
        _logger.LogInformation("Загрузчик {Loader} установлен как версия «{VersionName}»", loaderId, versionName);
        if (string.IsNullOrWhiteSpace(versionName))
            throw new InvalidOperationException($"Загрузчик {loaderId} не вернул имя версии");

        return versionName;
    }

    /// <summary>Vanilla versions plus every installed loader version, newest names first.</summary>
    public Task<IReadOnlyList<VersionCombination>> ListCombinationsAsync(CancellationToken cancellationToken)
        => MinecraftLaunchService.RunSerializedAsync<IReadOnlyList<VersionCombination>>(async () =>
    {
        var collection = await _launcher.GetAllVersionsAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<VersionCombination>();

        foreach (var metadata in collection)
        {
            try
            {
                result.Add(Classify(metadata.Name, InheritsFrom: null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A broken version json must not hide the rest of the list.
                _logger.LogWarning(ex, "Cannot read version {Version}", metadata.Name);
            }
        }

        return result
            .OrderBy(c => c.IsVanilla ? 1 : 0)
            .ThenByDescending(c => c.McVersion, VersionComparer.Instance)
            .ThenBy(c => c.VersionName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }, cancellationToken);

    /// <summary>
    /// Fabric ids are <c>fabric-loader-{loader}-{mc}</c>. A loader version may itself contain hyphens
    /// (<c>0.16.0-beta.1</c>), so the loader group is non-greedy and the game version is the anchored tail:
    /// a release id (<c>1.21.11</c>), a snapshot (<c>24w14a</c>) or a pre-release (<c>1.21.11-pre1</c>).
    /// </summary>
    [GeneratedRegex(@"^fabric-loader-(?<loader>.+?)-(?<mc>\d+(?:\.\d+)+(?:[.-][0-9A-Za-z]+)*|\d{2}w\d{2}[a-z])$", RegexOptions.IgnoreCase)]
    private static partial Regex FabricPattern();

    [GeneratedRegex(@"^(?<mc>[^\-]+)-forge-(?<loader>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ForgePattern();

    /// <summary>
    /// Version ids follow the installers' naming: <c>fabric-loader-&lt;l&gt;-&lt;mc&gt;</c> and <c>&lt;mc&gt;-forge-&lt;l&gt;</c>.
    /// Anything else is treated as vanilla.
    /// </summary>
    internal static VersionCombination Classify(string id, string? InheritsFrom)
    {
        var fabric = FabricPattern().Match(id);
        if (fabric.Success)
            return new VersionCombination(id, fabric.Groups["mc"].Value, ModLoaderIds.Fabric, fabric.Groups["loader"].Value);

        var forge = ForgePattern().Match(id);
        if (forge.Success)
            return new VersionCombination(id, forge.Groups["mc"].Value, ModLoaderIds.Forge, forge.Groups["loader"].Value);

        return new VersionCombination(id, InheritsFrom ?? id, ModLoaderIds.Vanilla, null);
    }

    private sealed class VersionComparer : IComparer<string>
    {
        public static VersionComparer Instance { get; } = new();

        public int Compare(string? x, string? y)
        {
            var left = Split(x);
            var right = Split(y);

            for (var i = 0; i < Math.Max(left.Count, right.Count); i++)
            {
                var a = i < left.Count ? left[i] : 0;
                var b = i < right.Count ? right[i] : 0;
                if (a != b)
                    return a.CompareTo(b);
            }

            return 0;
        }

        private static List<int> Split(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return new List<int>();

            return value
                .Split('.', '-', '_')
                .Select(part => int.TryParse(part, out var number) ? number : 0)
                .ToList();
        }
    }
}
