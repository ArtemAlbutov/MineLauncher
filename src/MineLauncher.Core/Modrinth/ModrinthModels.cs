using System.Text.Json.Serialization;

namespace MineLauncher.Core.Modrinth;

/// <summary>A project (mod, modpack, resource pack) as returned by <c>GET /v2/project/{id}</c>.</summary>
public sealed record ModrinthProject
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("slug")]
    public string? Slug { get; init; }

    [JsonPropertyName("title")]
    public string Title { get; init; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;

    [JsonPropertyName("icon_url")]
    public string? IconUrl { get; init; }

    [JsonPropertyName("downloads")]
    public long Downloads { get; init; }

    [JsonPropertyName("categories")]
    public IReadOnlyList<string> Categories { get; init; } = Array.Empty<string>();

    [JsonPropertyName("game_versions")]
    public IReadOnlyList<string> GameVersions { get; init; } = Array.Empty<string>();

    [JsonPropertyName("loaders")]
    public IReadOnlyList<string> Loaders { get; init; } = Array.Empty<string>();

    [JsonPropertyName("project_type")]
    public string ProjectType { get; init; } = string.Empty;

    /// <summary>Id of the team that owns the project; resolve the display name through <c>GET /team/{id}/members</c>.</summary>
    [JsonPropertyName("team")]
    public string? Author { get; init; }

    /// <summary>Long description in Markdown; shown as plain text.</summary>
    [JsonPropertyName("body")]
    public string? Body { get; init; }

    [JsonPropertyName("gallery")]
    public IReadOnlyList<ModrinthGalleryImage> Gallery { get; init; } = Array.Empty<ModrinthGalleryImage>();

    [JsonPropertyName("followers")]
    public int Followers { get; init; }
}

/// <summary>One member of a project team (<c>GET /team/{id}/members</c>).</summary>
public sealed record ModrinthTeamMember
{
    [JsonPropertyName("user")]
    public ModrinthTeamUser User { get; init; } = new();

    [JsonPropertyName("role")]
    public string Role { get; init; } = string.Empty;

    [JsonPropertyName("ordering")]
    public int Ordering { get; init; }
}

/// <summary>The account behind a team member.</summary>
public sealed record ModrinthTeamUser
{
    [JsonPropertyName("username")]
    public string Username { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; init; }
}

/// <summary>One image of the project gallery (<c>GET /project/{id}</c>).</summary>
public sealed record ModrinthGalleryImage
{
    [JsonPropertyName("url")]
    public string Url { get; init; } = string.Empty;

    [JsonPropertyName("featured")]
    public bool Featured { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }
}

/// <summary>A specific published version of a project, as returned by <c>GET /v2/version/{id}</c>.</summary>
public sealed record ModrinthVersion
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("project_id")]
    public string ProjectId { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("version_number")]
    public string VersionNumber { get; init; } = string.Empty;

    [JsonPropertyName("game_versions")]
    public IReadOnlyList<string> GameVersions { get; init; } = Array.Empty<string>();

    [JsonPropertyName("loaders")]
    public IReadOnlyList<string> Loaders { get; init; } = Array.Empty<string>();

    [JsonPropertyName("files")]
    public IReadOnlyList<ModrinthVersionFile> Files { get; init; } = Array.Empty<ModrinthVersionFile>();

    [JsonPropertyName("dependencies")]
    public IReadOnlyList<ModrinthDependency> Dependencies { get; init; } = Array.Empty<ModrinthDependency>();
}

/// <summary>One downloadable artifact of a version.</summary>
public sealed record ModrinthVersionFile
{
    /// <summary>Modrinth id of the file itself (the <c>id</c> field of the artifact).</summary>
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    /// <summary>
    /// Present only in the <c>GET /version_file/{hash}</c> answer (the version context); files nested
    /// inside a version simply leave it null.
    /// </summary>
    [JsonPropertyName("project_id")]
    public string? ProjectId { get; init; }

    /// <summary>See <see cref="ProjectId"/>: also only in the hash-lookup answer.</summary>
    [JsonPropertyName("version_id")]
    public string? VersionId { get; init; }

    [JsonPropertyName("url")]
    public string Url { get; init; } = string.Empty;

    [JsonPropertyName("filename")]
    public string FileName { get; init; } = string.Empty;

    [JsonPropertyName("primary")]
    public bool Primary { get; init; }

    [JsonPropertyName("size")]
    public long Size { get; init; }

    [JsonPropertyName("hashes")]
    public ModrinthHashes Hashes { get; init; } = new();
}

/// <summary>File hashes keyed by algorithm name (<c>sha1</c>, <c>sha512</c>).</summary>
public sealed record ModrinthHashes
{
    [JsonPropertyName("sha1")]
    public string? Sha1 { get; init; }

    [JsonPropertyName("sha512")]
    public string? Sha512 { get; init; }
}

/// <summary>Dependency entry: <c>dependency_type</c> is <c>required</c>, <c>optional</c>, <c>incompatible</c> or <c>embedded</c>.</summary>
public sealed record ModrinthDependency
{
    [JsonPropertyName("version_id")]
    public string? VersionId { get; init; }

    [JsonPropertyName("project_id")]
    public string? ProjectId { get; init; }

    [JsonPropertyName("file_name")]
    public string? FileName { get; init; }

    [JsonPropertyName("dependency_type")]
    public string DependencyType { get; init; } = string.Empty;

    public bool IsRequired => string.Equals(DependencyType, "required", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One hit of <c>GET /v2/search</c> (a trimmed project, without its full description).</summary>
public sealed record ModrinthSearchHit
{
    [JsonPropertyName("project_id")]
    public string ProjectId { get; init; } = string.Empty;

    [JsonPropertyName("slug")]
    public string? Slug { get; init; }

    [JsonPropertyName("title")]
    public string Title { get; init; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;

    [JsonPropertyName("icon_url")]
    public string? IconUrl { get; init; }

    [JsonPropertyName("downloads")]
    public long Downloads { get; init; }

    [JsonPropertyName("categories")]
    public IReadOnlyList<string> Categories { get; init; } = Array.Empty<string>();

    [JsonPropertyName("versions")]
    public IReadOnlyList<string> Versions { get; init; } = Array.Empty<string>();

    [JsonPropertyName("project_type")]
    public string ProjectType { get; init; } = string.Empty;

    /// <summary><c>all_project_types</c>: a pack that is both a resource pack and a shader lists both.</summary>
    [JsonPropertyName("all_project_types")]
    public IReadOnlyList<string>? AllProjectTypes { get; init; }

    /// <summary>
    /// <c>latest_version</c>: the id of the newest version of the project, which is enough to recognize
    /// a hand-copied file on disk by its name.
    /// </summary>
    [JsonPropertyName("latest_version")]
    public string? LatestVersion { get; init; }
}

/// <summary>Answer of <c>GET /v2/search</c>.</summary>
public sealed record ModrinthSearchResults
{
    [JsonPropertyName("hits")]
    public IReadOnlyList<ModrinthSearchHit> Hits { get; init; } = Array.Empty<ModrinthSearchHit>();

    [JsonPropertyName("offset")]
    public int Offset { get; init; }

    [JsonPropertyName("limit")]
    public int Limit { get; init; }

    [JsonPropertyName("total_hits")]
    public int TotalHits { get; init; }
}

/// <summary>Entry of <c>GET /v2/tag/category</c> (one category applicable to a project type).</summary>
public sealed record ModrinthCategory
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("project_type")]
    public string ProjectType { get; init; } = string.Empty;

    [JsonPropertyName("header")]
    public string Header { get; init; } = string.Empty;

    [JsonPropertyName("icon")]
    public string Icon { get; init; } = string.Empty;
}

/// <summary>Modrinth <c>project_type</c> values the launcher installs content for.</summary>
public static class ModrinthProjectTypes
{
    public const string Mod = "mod";

    public const string Modpack = "modpack";

    public const string ResourcePack = "resourcepack";

    public const string Shader = "shader";

    /// <summary>True for a type the launcher knows a folder for; anything else ("modpack", "plugin") is not installed here.</summary>
    public static bool IsKnown(string? projectType)
    {
        if (string.IsNullOrWhiteSpace(projectType))
            return false;

        return string.Equals(projectType, Mod, StringComparison.OrdinalIgnoreCase)
               || string.Equals(projectType, ResourcePack, StringComparison.OrdinalIgnoreCase)
               || string.Equals(projectType, Shader, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Failure raised for anything except "the API answered 404" (which is returned as <c>null</c>).</summary>
public sealed class ModrinthException : Exception
{
    public ModrinthException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
