using System.IO.Compression;
using System.Text.Json;
using MineLauncher.Core.Modpacks;

namespace MineLauncher.Core.Tests;

public sealed class ModpackExportTests
{
    [Fact]
    public async Task Export_WritesIndexForKnownModsAndOverridesForLocalContent()
    {
        var root = Path.Combine(Path.GetTempPath(), "minelauncher-export-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "mods"));
            Directory.CreateDirectory(Path.Combine(root, "config"));
            await File.WriteAllTextAsync(Path.Combine(root, "mods", "known.jar"), "known");
            await File.WriteAllTextAsync(Path.Combine(root, "mods", "local.jar"), "local");
            await File.WriteAllTextAsync(Path.Combine(root, "config", "settings.txt"), "config");

            var registry = new List<InstalledMod>
            {
                new("P1", "V1", "known.jar", "Known", DateTimeOffset.UtcNow),
                new(ModInstaller.LocalProjectId("local.jar"), string.Empty, "local.jar", "Local",
                    DateTimeOffset.UtcNow, IsLocal: true)
            };
            await ModInstaller.WriteRegistryAsync(root, registry);

            var manifest = new ModpackManifest(
                Name: "Test pack",
                Source: ModpackImporter.SourceId,
                VersionId: "1.0.0",
                McVersion: "1.21.1",
                Loader: "fabric",
                LoaderVersion: "0.16.9",
                LaunchVersionName: "fabric-loader-0.16.9-1.21.1",
                FolderName: "test-pack",
                OriginalFileName: "test.mrpack",
                ImportedAt: DateTimeOffset.UtcNow,
                Junction: false,
                CopyFallback: false,
                FilesOk: 0,
                FilesFailed: 0);

            var destination = Path.Combine(root, "out.mrpack");
            var result = await new ModpackExporter().ExportAsync(root, destination, manifest);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(destination, result.FilePath);
            Assert.Equal(1, result.FilesInIndex);
            Assert.Equal(2, result.OverrideFiles);

            using var archive = ZipFile.OpenRead(destination);
            Assert.NotNull(archive.GetEntry("modrinth.index.json"));
            Assert.NotNull(archive.GetEntry("overrides/mods/local.jar"));
            Assert.NotNull(archive.GetEntry("overrides/config/settings.txt"));
            Assert.Null(archive.GetEntry("overrides/mods/known.jar"));

            using var indexStream = archive.GetEntry("modrinth.index.json")!.Open();
            using var document = await JsonDocument.ParseAsync(indexStream);
            var rootElement = document.RootElement;
            Assert.Equal(1, rootElement.GetProperty("formatVersion").GetInt32());
            Assert.Equal("minecraft", rootElement.GetProperty("game").GetString());
            Assert.Equal("1.21.1", rootElement.GetProperty("dependencies").GetProperty("minecraft").GetString());
            Assert.Equal("0.16.9", rootElement.GetProperty("dependencies").GetProperty("fabric-loader").GetString());

            var file = Assert.Single(rootElement.GetProperty("files").EnumerateArray());
            Assert.Equal("mods/known.jar", file.GetProperty("path").GetString());
            Assert.Equal("required", file.GetProperty("env").GetProperty("client").GetString());
            Assert.Equal("required", file.GetProperty("env").GetProperty("server").GetString());
            Assert.Contains("cdn.modrinth.com/data/P1/versions/V1/known.jar",
                Assert.Single(file.GetProperty("downloads").EnumerateArray()).GetString() ?? string.Empty);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
