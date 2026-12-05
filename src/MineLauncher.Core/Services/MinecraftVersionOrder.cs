using System.Globalization;
using System.Text.RegularExpressions;

namespace MineLauncher.Core.Services;

/// <summary>
/// Orders Minecraft version names, newest first, over <b>both</b> numbering schemes Mojang has used:
/// <list type="bullet">
/// <item>the old <c>1.x</c> scheme: <c>1.21.11</c> &gt; <c>1.21.10</c> &gt; <c>1.21.9</c> &gt; <c>1.21</c> &gt; <c>1.20.6</c>;</item>
/// <item>the calendar scheme that replaced it (<c>26.1</c> is the first release of 2026), which is newer than
/// every <c>1.x</c> version: <c>26.3</c> &gt; <c>26.2</c> &gt; <c>26.1</c> &gt; <c>1.21.11</c>.</item>
/// </list>
/// A plain string sort puts "1.21.9" above "1.21.11" and a naive numeric one puts "1.21.11" above "26.1", so the
/// comparison is made on the parts: the major number decides between schemes, the rest as numbers.
/// </summary>
public sealed partial class MinecraftVersionOrder : IComparer<string>
{
    public static MinecraftVersionOrder NewestFirst { get; } = new();

    /// <summary>
    /// A vanilla release name: digits and dots only ("1.21.11", "26.1", "1.7.10"). Snapshots, old alphas
    /// ("rd-132211", "13w41b") and loader builds ("fabric-loader-0.16.9-1.21.11", "1.21.11-forge-58.0.1") are
    /// not releases of the manifest picker.
    /// </summary>
    public static bool IsReleaseName(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;

        var name = version.Trim();
        if (!char.IsAsciiDigit(name[0]))
            return false;

        return name.All(c => char.IsAsciiDigit(c) || c == '.');
    }

    /// <summary>
    /// The version dropdown of "Create build": every official release of the manifest, filtered and sorted.
    /// Being already downloaded into <c>versions/</c> must never remove an entry — several builds may share one
    /// version — and no local folder is consulted here at all.
    /// </summary>
    public static IReadOnlyList<string> OrderForPicker(IEnumerable<string?> remoteVersions)
        => remoteVersions
            .Where(IsReleaseName)
            .Select(name => name!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, NewestFirst)
            .ToList();

    /// <summary>Newest first.</summary>
    public int Compare(string? x, string? y)
    {
        var left = Numbers(x);
        var right = Numbers(y);

        // The major number alone decides between the two schemes: 26.1 (2026) is newer than any 1.x.
        for (var i = 0; i < Math.Min(left.Count, right.Count); i++)
        {
            var compared = right[i].CompareTo(left[i]);
            if (compared != 0)
                return compared;
        }

        // A version with an extra part sorts above its own prefix: 1.21.1 is newer than 1.21.
        return right.Count.CompareTo(left.Count);
    }

    /// <summary>Every number of the name, in order (<c>"1.21.11"</c> -> 1, 21, 11).</summary>
    private static List<int> Numbers(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return [];

        return NumberRegex().Matches(value).Select(match =>
            int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number
                : 0).ToList();
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();
}
