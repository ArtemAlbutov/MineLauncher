using MineLauncher.Core.ModLoaders;

namespace MineLauncher.Core.Tests;

/// <summary>
/// Version ids produced by the CmlLib installers must be split into loader and Minecraft version even when
/// the loader version carries a pre-release suffix with hyphens.
/// </summary>
public sealed class ModLoaderClassificationTests
{
    [Theory]
    [InlineData("fabric-loader-0.16.9-1.21.1", "0.16.9", "1.21.1")]
    [InlineData("fabric-loader-0.16.0-beta.1-1.21.1", "0.16.0-beta.1", "1.21.1")]
    [InlineData("fabric-loader-0.16.9-24w14a", "0.16.9", "24w14a")]
    [InlineData("fabric-loader-0.16.9-1.21.11-pre1", "0.16.9", "1.21.11-pre1")]
    public void FabricId_WithDashedLoaderVersion_IsSplit(string id, string loader, string mc)
    {
        var combination = ModLoaderService.Classify(id, InheritsFrom: null);

        Assert.Equal(ModLoaderIds.Fabric, combination.Kind);
        Assert.Equal(loader, combination.LoaderVersion);
        Assert.Equal(mc, combination.McVersion);
    }

    [Theory]
    [InlineData("1.21.1-forge-47.2.0", "47.2.0", "1.21.1")]
    [InlineData("1.20.1-forge-47.2.20", "47.2.20", "1.20.1")]
    public void ForgeId_IsSplit(string id, string loader, string mc)
    {
        var combination = ModLoaderService.Classify(id, InheritsFrom: null);

        Assert.Equal(ModLoaderIds.Forge, combination.Kind);
        Assert.Equal(loader, combination.LoaderVersion);
        Assert.Equal(mc, combination.McVersion);
    }

    [Fact]
    public void PlainRelease_IsVanilla()
    {
        var combination = ModLoaderService.Classify("1.21.11", InheritsFrom: null);

        Assert.Equal(ModLoaderIds.Vanilla, combination.Kind);
        Assert.Null(combination.LoaderVersion);
    }
}
