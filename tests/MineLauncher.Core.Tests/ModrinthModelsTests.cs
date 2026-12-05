using System.Text.Json;
using MineLauncher.Core.Modrinth;

namespace MineLauncher.Core.Tests;

/// <summary>Pins the snake_case wire format of the Modrinth DTOs (a wrong name silently yields an empty object).</summary>
public sealed class ModrinthModelsTests
{
    private const string VersionJson = """
    {
      "id": "IIJJKKLL",
      "project_id": "AABBCCDD",
      "name": "Sodium 0.5.11",
      "version_number": "mc1.20.1-0.5.11",
      "game_versions": ["1.20.1"],
      "loaders": ["fabric"],
      "files": [
        {
          "url": "https://cdn.modrinth.com/data/AABBCCDD/versions/IIJJKKLL/sodium.jar",
          "filename": "sodium.jar",
          "primary": true,
          "size": 1234,
          "hashes": { "sha1": "abc", "sha512": "def" }
        }
      ],
      "dependencies": [
        { "version_id": null, "project_id": "P7dR8mSH", "file_name": null, "dependency_type": "required" },
        { "version_id": "XyZ", "project_id": null, "file_name": null, "dependency_type": "optional" }
      ]
    }
    """;

    [Fact]
    public void Version_DeserializesSnakeCaseFields()
    {
        var version = JsonSerializer.Deserialize<ModrinthVersion>(VersionJson)!;

        Assert.Equal("IIJJKKLL", version.Id);
        Assert.Equal("AABBCCDD", version.ProjectId);
        Assert.Equal("mc1.20.1-0.5.11", version.VersionNumber);
        Assert.Equal(new[] { "1.20.1" }, version.GameVersions);
        Assert.Equal(new[] { "fabric" }, version.Loaders);

        var file = Assert.Single(version.Files);
        Assert.True(file.Primary);
        Assert.Equal("sodium.jar", file.FileName);
        Assert.Equal(1234, file.Size);
        Assert.Equal("abc", file.Hashes.Sha1);
        Assert.Equal("def", file.Hashes.Sha512);

        Assert.Equal(2, version.Dependencies.Count);
        Assert.True(version.Dependencies[0].IsRequired);
        Assert.Equal("P7dR8mSH", version.Dependencies[0].ProjectId);
        Assert.False(version.Dependencies[1].IsRequired);
    }

    [Fact]
    public void Project_DeserializesIconAndLoaders()
    {
        const string json = """
        {
          "id": "AABBCCDD",
          "slug": "sodium",
          "title": "Sodium",
          "description": "Modern rendering engine",
          "icon_url": "https://cdn.modrinth.com/data/AABBCCDD/icon.png",
          "downloads": 42000000,
          "categories": ["optimization"],
          "game_versions": ["1.20.1"],
          "loaders": ["fabric"],
          "project_type": "mod"
        }
        """;

        var project = JsonSerializer.Deserialize<ModrinthProject>(json)!;

        Assert.Equal("sodium", project.Slug);
        Assert.Equal("Modern rendering engine", project.Description);
        Assert.Equal(42000000, project.Downloads);
        Assert.Equal("mod", project.ProjectType);
        Assert.Equal(new[] { "fabric" }, project.Loaders);
    }

    [Fact]
    public void VersionFile_Deserializes()
    {
        const string json = """
        { "url": "https://cdn/x.jar", "filename": "x.jar", "primary": true, "size": 10,
          "hashes": { "sha1": "a", "sha512": "b" } }
        """;

        var file = JsonSerializer.Deserialize<ModrinthVersionFile>(json)!;

        Assert.Equal("x.jar", file.FileName);
        Assert.Equal("a", file.Hashes.Sha1);
    }
}
