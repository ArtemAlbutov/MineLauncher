using CmlLib.Core.Installers;

namespace MineLauncher.Core.ModLoaders;

/// <summary>Installs a specific mod loader on top of a vanilla Minecraft version.</summary>
public interface IModLoaderInstaller
{
    /// <summary>Stable key: "forge" or "fabric".</summary>
    string Id { get; }

    string DisplayName { get; }

    /// <summary>Loader versions available for the given Minecraft version, newest first.</summary>
    Task<IReadOnlyList<string>> GetLoaderVersionsAsync(string mcVersion, CancellationToken cancellationToken);

    /// <summary>
    /// Installs the loader and returns the created version name, e.g. <c>1.20.1-forge-47.2.0</c>.
    /// Installing an already installed combination returns the name immediately.
    /// </summary>
    Task<string> InstallAsync(
        string mcVersion,
        string loaderVersion,
        IProgress<InstallerProgressChangedEventArgs>? progress,
        CancellationToken cancellationToken);
}

/// <summary>One installed version together with how it was produced.</summary>
/// <param name="VersionName">Name of the version as known to the launcher.</param>
/// <param name="Kind">"vanilla", "forge" or "fabric".</param>
public sealed record VersionCombination(string VersionName, string McVersion, string Kind, string? LoaderVersion)
{
    public bool IsVanilla => Kind == ModLoaderIds.Vanilla;

    public override string ToString() => IsVanilla
        ? $"{VersionName} (vanilla)"
        : $"{McVersion} · {Kind} {LoaderVersion} ({VersionName})";
}

/// <summary>Dotted-numeric version ordering (47.10.0 &gt; 47.2.0), used for loader version lists.</summary>
/// <summary>Nullable-annotated so the same instance serves <c>ThenBy</c> on <c>string?</c> keys.</summary>
internal sealed class ModLoaderVersionComparer : IComparer<string?>
{
    public static ModLoaderVersionComparer Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (string.IsNullOrWhiteSpace(x) && string.IsNullOrWhiteSpace(y))
            return 0;
        if (string.IsNullOrWhiteSpace(x))
            return -1;
        if (string.IsNullOrWhiteSpace(y))
            return 1;

        var left = Split(x);
        var right = Split(y);

        for (var i = 0; i < Math.Max(left.Count, right.Count); i++)
        {
            var a = i < left.Count ? left[i] : 0;
            var b = i < right.Count ? right[i] : 0;
            if (a != b)
                return a.CompareTo(b);
        }

        return string.CompareOrdinal(x, y);
    }

    private static List<int> Split(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return new List<int>();

        return value
            .Split('.', '-', '_', '+')
            .Select(part => int.TryParse(part, out var number) ? number : 0)
            .ToList();
    }
}

public static class ModLoaderIds
{
    public const string Vanilla = "vanilla";
    public const string Forge = "forge";
    public const string Fabric = "fabric";
}
