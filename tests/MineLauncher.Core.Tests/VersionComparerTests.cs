using MineLauncher.Core.ModLoaders;

namespace MineLauncher.Core.Tests;

/// <summary>
/// Loader version lists are sorted for the picker, so a string-compare regression would show the wrong
/// "newest" version first. 47.2 vs 47.10 and 21.1.9 vs 21.1.80 are the classic traps.
/// </summary>
public sealed class VersionComparerTests
{
    private static ModLoaderVersionComparer C => ModLoaderVersionComparer.Instance;

    [Theory]
    [InlineData("47.10.0", "47.2.0")]   // Forge
    [InlineData("47.2.0", "47.1.0")]
    [InlineData("47.10.0", "47.9.0")]
    [InlineData("0.17.2", "0.9.3")]     // Fabric
    [InlineData("0.17.2", "0.17.1")]
    [InlineData("0.16.10", "0.16.9")]
    public void NewerVersion_ComparesGreater(string newer, string older)
    {
        Assert.True(C.Compare(newer, older) > 0, $"{newer} should be > {older}");
        Assert.True(C.Compare(older, newer) < 0, $"{older} should be < {newer}");
    }

    [Theory]
    [InlineData("1.20.1", "1.20.1")]
    [InlineData("47.2.0", "47.2.0")]
    [InlineData("", "")]
    public void EqualVersions_CompareZero(string left, string right)
    {
        Assert.Equal(0, C.Compare(left, right));
        Assert.Equal(0, C.Compare(right, left));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("1.2.3-beta.1")]
    [InlineData("47.2.0-beta")]
    [InlineData("0.17.2+build.5")]
    [InlineData("1..2")]
    [InlineData("...")]
    public void OddInput_DoesNotThrow(string? input)
    {
        Assert.NotEqual(0, C.Compare(input, "1.20.1"));
        Assert.Equal(0, C.Compare(input, input));
    }

    [Fact]
    public void Sorting_Ascending_PlacesNewestLast()
    {
        string[] forge = { "47.1.0", "47.10.0", "47.2.0", "47.9.0" };
        string[] fabric = { "0.9.3", "0.17.1", "0.16.10", "0.17.2", "0.10.0" };
        string[] patches = { "47.9.0", "47.10.0", "47.2.0" };

        Assert.Equal(new[] { "47.1.0", "47.2.0", "47.9.0", "47.10.0" }, forge.OrderBy(v => v, C).ToArray());
        Assert.Equal(new[] { "0.9.3", "0.10.0", "0.16.10", "0.17.1", "0.17.2" }, fabric.OrderBy(v => v, C).ToArray());
        Assert.Equal(new[] { "47.2.0", "47.9.0", "47.10.0" }, patches.OrderBy(v => v, C).ToArray());
    }

    [Fact]
    public void NewestFirst_TheWayInstallersExposeThem()
    {
        string[] fabric = { "0.9.3", "0.17.1", "0.16.10", "0.17.2" };

        Assert.Equal("0.17.2", fabric.OrderByDescending(v => v, C).First());
    }
}
