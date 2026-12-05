namespace MineLauncher.Core.Modrinth;

/// <summary>
/// One place for the catalog rules shared by the UI and the installer: which folder a project type lands in,
/// whether two project types mean the same thing, and whether local content matches the "installed" filter.
/// Keeping this out of the view model stops the tabs and the installer from drifting apart.
/// </summary>
public static class CatalogSemantics
{
    /// <summary>Folder of a modpack a project type is installed into. Unknown types default to <c>mods</c>.</summary>
    public static string FolderName(string? projectType)
        => projectType?.Trim().ToLowerInvariant() switch
        {
            ModrinthProjectTypes.ResourcePack => "resourcepacks",
            ModrinthProjectTypes.Shader => "shaderpacks",
            _ => "mods"
        };

    /// <summary>
    /// True when an installed entry belongs to the open tab. An empty stored type predates type tracking and
    /// has always meant a mod, so it must not disappear from the mods tab.
    /// </summary>
    public static bool MatchesProjectType(string? itemType, string? projectType)
        => string.Equals(
            string.IsNullOrWhiteSpace(itemType) ? ModrinthProjectTypes.Mod : itemType.Trim(),
            projectType?.Trim(),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Case-insensitive filter over the visible title and the file name; an empty query matches all.</summary>
    public static bool MatchesQuery(string? title, string? fileName, string? query)
    {
        var needle = query?.Trim() ?? string.Empty;
        if (needle.Length == 0)
            return true;

        return (title?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
               || (fileName?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    /// <summary>
    /// True when a search hit belongs to the open tab. A pack can be tagged as both a resource pack and a
    /// shader, so the whole <c>all_project_types</c> list is checked, not just the primary type.
    /// </summary>
    public static bool MatchesHit(ModrinthSearchHit? hit, string? projectType)
    {
        if (hit is null || string.IsNullOrWhiteSpace(projectType))
            return false;

        return string.Equals(hit.ProjectType, projectType.Trim(), StringComparison.OrdinalIgnoreCase)
               || (hit.AllProjectTypes?.Contains(projectType.Trim(), StringComparer.OrdinalIgnoreCase) ?? false);
    }
}