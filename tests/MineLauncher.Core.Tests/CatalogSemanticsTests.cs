using MineLauncher.Core.Modrinth;

namespace MineLauncher.Core.Tests;

/// <summary>
/// The UI tabs and the installer must agree on where a project lands and what belongs to the open tab.
/// These rules used to live in two places; the tests pin the single shared version down.
/// </summary>
public sealed class CatalogSemanticsTests
{
    [Theory]
    [InlineData("mod", "mods")]
    [InlineData("MOD", "mods")]
    [InlineData("resourcepack", "resourcepacks")]
    [InlineData("ResourcePack", "resourcepacks")]
    [InlineData("shader", "shaderpacks")]
    [InlineData("SHADER", "shaderpacks")]
    [InlineData(null, "mods")]
    [InlineData("", "mods")]
    [InlineData("  ", "mods")]
    [InlineData("modpack", "mods")] // unknown/uninstallable type falls back to the mods folder, as before.
    public void FolderName_MapsKnownTypesAndDefaultsToMods(string? projectType, string expected)
        => Assert.Equal(expected, CatalogSemantics.FolderName(projectType));

    [Theory]
    [InlineData("resourcepack", "resourcepack", true)]
    [InlineData("RESOURCEPACK", "resourcepack", true)]
    [InlineData("resourcepack", "shader", false)]
    [InlineData(null, "mod", true)]   // an entry written before type tracking counts as a mod
    [InlineData("   ", "mod", true)]
    [InlineData(null, "shader", false)]
    public void MatchesProjectType_DefaultsEmptyToMod(string? itemType, string projectType, bool expected)
        => Assert.Equal(expected, CatalogSemantics.MatchesProjectType(itemType, projectType));

    [Theory]
    [InlineData("Sodium", "sodium.jar", "", true)]
    [InlineData("Sodium", "sodium.jar", "   ", true)]
    [InlineData("Sodium", "sodium.jar", "sod", true)]
    [InlineData("Sodium", "sodium.jar", "SODIUM", true)]
    [InlineData("Sodium", "Sodium.jar", "JAR", true)]
    [InlineData("Sodium", "sodium.jar", "iris", false)]
    [InlineData(null, "sodium.jar", "sodium", true)]
    [InlineData("Sodium", null, "sodium", true)]
    [InlineData(null, null, "sodium", false)]
    public void MatchesQuery_FiltersByTitleOrFileIgnoringCase(string? title, string? fileName, string query, bool expected)
        => Assert.Equal(expected, CatalogSemantics.MatchesQuery(title, fileName, query));

    [Theory]
    [InlineData("mod", "mod", true)]
    [InlineData("MOD", "mod", true)]
    [InlineData("shader", "mod", false)]
    public void MatchesHit_UsesPrimaryType(string hitType, string projectType, bool expected)
        => Assert.Equal(expected, CatalogSemantics.MatchesHit(Hit(hitType), projectType));

    [Fact]
    public void MatchesHit_AcceptsTypeFromAllProjectTypes()
        => Assert.True(CatalogSemantics.MatchesHit(
            Hit(ModrinthProjectTypes.ResourcePack, ModrinthProjectTypes.ResourcePack, ModrinthProjectTypes.Shader),
            ModrinthProjectTypes.Shader));

    [Fact]
    public void MatchesHit_RejectsNullHitOrBlankType()
    {
        Assert.False(CatalogSemantics.MatchesHit(null, ModrinthProjectTypes.Mod));
        Assert.False(CatalogSemantics.MatchesHit(Hit(ModrinthProjectTypes.Mod), "  "));
    }

    private static ModrinthSearchHit Hit(string projectType, params string[] allTypes) => new()
    {
        ProjectId = "id",
        ProjectType = projectType,
        AllProjectTypes = allTypes.Length == 0 ? null : allTypes
    };
}