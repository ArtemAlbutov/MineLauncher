using MineLauncher.Core.Modpacks;

namespace MineLauncher.Core.Modrinth;

/// <summary>A newer version of an installed project, and the file that replaces the current one.</summary>
/// <param name="Installed">Registry entry that is out of date.</param>
/// <param name="Version">Newest compatible version answered by Modrinth.</param>
/// <param name="File">Artifact that has to be downloaded.</param>
public sealed record ModUpdate(InstalledMod Installed, ModrinthVersion Version, ModrinthVersionFile File)
{
    public string ProjectId => Installed.ProjectId;

    public string Title => string.IsNullOrWhiteSpace(Installed.Title) ? Installed.FileName : Installed.Title;

    /// <summary>"mod", "resourcepack" or "shader": the folder the new file goes to.</summary>
    public string ProjectType => string.IsNullOrWhiteSpace(Installed.ProjectType)
        ? ModrinthProjectTypes.Mod
        : Installed.ProjectType;

    public string VersionId => Version.Id;

    public string VersionNumber => string.IsNullOrWhiteSpace(Version.VersionNumber) ? Version.Name : Version.VersionNumber;

    public string CurrentFileName => Installed.FileName;

    public string NewFileName => Path.GetFileName(File.FileName);
}
