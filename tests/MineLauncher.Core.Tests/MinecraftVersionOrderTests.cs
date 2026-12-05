using MineLauncher.Core.Services;
using Xunit;

namespace MineLauncher.Core.Tests;

/// <summary>
/// The vanilla version picker sorts numerically: "1.21.11" is newer than "1.21.10", which is newer than "1.21.9".
/// A string sort or the manifest order put 1.21.9 first and mixed in the releases of older lines.
/// </summary>
public sealed class MinecraftVersionOrderTests
{
    [Fact]
    public void PatchNumbersAreComparedAsNumbers()
    {
        var versions = new[] { "1.21.9", "1.21.11", "1.21.10", "1.21.2", "1.21.1", "1.20.6" };

        var sorted = versions.OrderBy(v => v, MinecraftVersionOrder.NewestFirst).ToList();

        Assert.Equal(["1.21.11", "1.21.10", "1.21.9", "1.21.2", "1.21.1", "1.20.6"], sorted);
    }

    [Fact]
    public void AVersionWithAnExtraPartIsNewerThanItsPrefix()
    {
        var versions = new[] { "1.21", "1.21.1", "1.20", "1.20.6" };

        var sorted = versions.OrderBy(v => v, MinecraftVersionOrder.NewestFirst).ToList();

        Assert.Equal(["1.21.1", "1.21", "1.20.6", "1.20"], sorted);
    }

    [Fact]
    public void OrderedListKeepsOnlyOfficialReleases()
    {
        // What the build dialog offers: a release name always starts with a digit, and loader builds or old
        // alphas ("fabric-loader-0.16.9-1.21.1", "1.21.11-forge-...", "rd-132211") are never offered.
        var versions = new[]
        {
            "1.21.11", "1.21.10", "1.21.9", "fabric-loader-0.16.9-1.21.11", "1.21.11-forge-58.0.1", "rd-132211",
        };

        var picked = versions
            .Where(MinecraftVersionOrder.IsReleaseName)
            .OrderBy(name => name, MinecraftVersionOrder.NewestFirst)
            .ToList();

        Assert.Equal(["1.21.11", "1.21.10", "1.21.9"], picked);
    }

    [Fact]
    public void AlreadyDownloadedVersionStaysInThePicker()
    {
        // Two builds may share one version (a clean 1.21.11 and a modded one). The picker is built from the manifest
        // only, so a version that already sits in versions/ must survive untouched.
        using var game = new TempGameDirectory();
        var local = Path.Combine(game.Path, "versions", "1.21.11");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "1.21.11.json"), "{}");

        var remote = new[] { "26.1", "1.21.11", "1.21.10", "1.21.9" };
        var picker = MinecraftVersionOrder.OrderForPicker(remote);

        Assert.Contains("1.21.11", picker);
        Assert.Equal(["26.1", "1.21.11", "1.21.10", "1.21.9"], picker);
        // The folder was there the whole time; the list does not depend on it.
        Assert.True(Directory.Exists(local));
    }

    [Fact]
    public void PickerDropsAlphasAndLoaderBuildsOnly()
    {
        var remote = new[]
        {
            "26.3", "26.2", "1.21.11", "1.21.10", "rd-132211", "13w41b", "1.21.11-forge-58.0.1", "fabric-loader-0.16.9-1.21.11",
        };

        Assert.Equal(["26.3", "26.2", "1.21.11", "1.21.10"], MinecraftVersionOrder.OrderForPicker(remote));
    }

    /// <summary>A throwaway game folder with the <c>versions/</c> layout, never the real one.</summary>
    private sealed class TempGameDirectory : IDisposable
    {
        public TempGameDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minelauncher-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void CalendarSchemeIsNewerThanTheOldOne()
    {
        // Mojang moved to a year-based scheme: 26.1 is the first release of 2026 and therefore newer than
        // 1.21.11, the last patch of the old line.
        var versions = new[] { "1.21.11", "26.1", "1.21.10", "26.3", "1.21.9", "26.2" };

        var sorted = versions.OrderBy(v => v, MinecraftVersionOrder.NewestFirst).ToList();

        Assert.Equal(["26.3", "26.2", "26.1", "1.21.11", "1.21.10", "1.21.9"], sorted);
    }

    [Fact]
    public void PatchNumbersOfTheOldSchemeStayNumericNextToTheCalendarScheme()
    {
        Assert.True(MinecraftVersionOrder.NewestFirst.Compare("1.21.11", "1.21.10") < 0);
        Assert.True(MinecraftVersionOrder.NewestFirst.Compare("26.1", "1.21.11") < 0);
        Assert.True(MinecraftVersionOrder.NewestFirst.Compare("1.21.10", "26.1") > 0);
    }

    [Theory]
    [InlineData("26.1", true)]
    [InlineData("26.3", true)]
    [InlineData("1.21.11", true)]
    [InlineData("1.21", true)]
    [InlineData("1.7.10", true)]
    [InlineData("rd-132211", false)]
    [InlineData("13w41b", false)]
    [InlineData("fabric-loader-0.16.9-1.21.11", false)]
    [InlineData("1.21.11-forge-58.0.1", false)]
    [InlineData("OptiFine 1.21.10", false)]
    [InlineData("", false)]
    public void ReleaseNameIsPlainDigitsAndDots(string version, bool expected)
        => Assert.Equal(expected, MinecraftVersionOrder.IsReleaseName(version));

    [Fact]
    public void ReleasesAndLoaderBuildsKeepTheirReadyBlock()
    {
        // A pure id order of another caller still must not break on a loader build.
        var versions = new[] { "1.21.1", "fabric-loader-0.16.9-1.21.1", "1.21.11" };

        var sorted = versions.OrderBy(v => v, MinecraftVersionOrder.NewestFirst).ToList();

        Assert.Equal("1.21.11", sorted[0]);
        Assert.Contains("fabric-loader-0.16.9-1.21.1", sorted);
    }
}
