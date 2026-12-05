using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.Core.Modrinth;

namespace MineLauncher.Core.Modpacks;

/// <summary>Progress of one .mrpack export: number of files written and the current file.</summary>
public sealed record ModpackExportProgress(int Done, int Total, string CurrentFile);

/// <summary>Result of an export. On failure <see cref="FilePath"/> is null and the destination is untouched.</summary>
public sealed record ModpackExportResult(
    bool Success,
    string? FilePath,
    int FilesInIndex,
    int OverrideFiles,
    string? ErrorMessage)
{
    public static ModpackExportResult Fail(string message) => new(false, null, 0, 0, message);
}

/// <summary>
/// Exports a build as a Modrinth <c>.mrpack</c>. Registry entries known to Modrinth become index files with
/// a CDN download URL; local files and the <c>config</c>-style folders are copied into <c>overrides/</c>.
/// </summary>
public sealed class ModpackExporter
{
    private const string IndexFileName = "modrinth.index.json";

    /// <summary>Folders copied into overrides as-is. Worlds, logs and launcher metadata are never included.</summary>
    private static readonly string[] OverrideFolders = { "config", "defaultconfigs", "kubejs", "scripts" };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ILogger<ModpackExporter> _logger;

    public ModpackExporter(ILogger<ModpackExporter>? logger = null)
    {
        _logger = logger ?? NullLogger<ModpackExporter>.Instance;
    }

    public async Task<ModpackExportResult> ExportAsync(
        string modpackFolder,
        string destinationPath,
        ModpackManifest manifest,
        string? summary = null,
        IProgress<ModpackExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string? tempPath = null;
        try
        {
            if (!Directory.Exists(modpackFolder))
                return ModpackExportResult.Fail("Папка сборки не найдена");

            if (string.IsNullOrWhiteSpace(destinationPath))
                return ModpackExportResult.Fail("Не указан путь для файла .mrpack");

            var folder = Path.GetFullPath(modpackFolder);
            var destination = Path.GetFullPath(destinationPath);
            if (!destination.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
                destination += ".mrpack";

            var parent = Path.GetDirectoryName(destination);
            if (string.IsNullOrWhiteSpace(parent))
                return ModpackExportResult.Fail("Не удалось определить папку для файла .mrpack");
            Directory.CreateDirectory(parent);

            var dependencies = BuildDependencies(manifest, out var dependencyError);
            if (dependencies is null)
                return ModpackExportResult.Fail(dependencyError!);

            var registry = await ModInstaller.ReadRegistryAsync(folder, cancellationToken).ConfigureAwait(false);
            var plan = BuildPlan(folder, registry);

            var indexFiles = new List<PreparedIndexFile>(plan.Index.Count);
            foreach (var item in plan.Index)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (sha1, sha512, size) = await HashFileAsync(item.SourcePath, cancellationToken).ConfigureAwait(false);
                indexFiles.Add(new PreparedIndexFile(
                    new IndexFile(
                        item.RelativePath,
                        new IndexHashes(sha1, sha512),
                        new IndexEnvironment("required", item.IsClientOnly ? "unsupported" : "required"),
                        new[] { ModrinthDownloadUrl(item.ProjectId, item.VersionId, item.FileName) },
                        size),
                    item.SourcePath));
            }

            var overrideFiles = new List<OverrideFile>(plan.Overrides);
            foreach (var folderName in OverrideFolders)
            {
                var sourceFolder = Path.Combine(folder, folderName);
                if (!Directory.Exists(sourceFolder))
                    continue;

                foreach (var file in Directory.EnumerateFiles(sourceFolder, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
                    overrideFiles.Add(new OverrideFile("overrides/" + relative, file));
                }
            }

            var total = 1 + indexFiles.Count + overrideFiles.Count;
            var done = 0;
            progress?.Report(new ModpackExportProgress(done, total, IndexFileName));

            tempPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var document = new IndexDocument(
                    FormatVersion: 1,
                    Game: "minecraft",
                    VersionId: string.IsNullOrWhiteSpace(manifest.VersionId) ? "1.0.0" : manifest.VersionId.Trim(),
                    Name: string.IsNullOrWhiteSpace(manifest.Name) ? "Modpack" : manifest.Name.Trim(),
                    Summary: string.IsNullOrWhiteSpace(summary) ? null : summary.Trim(),
                    Files: indexFiles.Select(f => f.File).ToList(),
                    Dependencies: dependencies);

                var indexEntry = archive.CreateEntry(IndexFileName, CompressionLevel.Optimal);
                await using (var indexStream = indexEntry.Open())
                    await JsonSerializer.SerializeAsync(indexStream, document, JsonOptions, cancellationToken).ConfigureAwait(false);

                done++;
                progress?.Report(new ModpackExportProgress(done, total, IndexFileName));

                var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { IndexFileName };
                foreach (var item in overrideFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!written.Add(item.RelativePath))
                        continue;

                    var entry = archive.CreateEntry(item.RelativePath, CompressionLevel.Optimal);
                    await using var target = entry.Open();
                    await using var source = File.OpenRead(item.SourcePath);
                    await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);

                    done++;
                    progress?.Report(new ModpackExportProgress(done, total, item.RelativePath));
                }
            }

            File.Move(tempPath, destination, overwrite: true);
            tempPath = null;

            return new ModpackExportResult(true, destination, indexFiles.Count, overrideFiles.Count, null);
        }
        catch (OperationCanceledException)
        {
            return ModpackExportResult.Fail("Экспорт отменён");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogError(ex, "Modpack export failed for {Path}", destinationPath);
            return ModpackExportResult.Fail($"Не удалось сохранить .mrpack: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Modpack export failed for {Path}", destinationPath);
            return ModpackExportResult.Fail($"Ошибка экспорта: {ex.Message}");
        }
        finally
        {
            try
            {
                if (tempPath is not null && File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: the destination is either the old file or the complete new one.
            }
        }
    }

    private static Dictionary<string, string>? BuildDependencies(ModpackManifest manifest, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(manifest.McVersion))
        {
            error = "В сборке не указана версия Minecraft — экспорт невозможен";
            return null;
        }

        var dependencies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["minecraft"] = manifest.McVersion.Trim()
        };

        var loader = manifest.Loader?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(loader) || loader == "vanilla")
            return dependencies;

        if (loader is not ("fabric" or "forge"))
        {
            error = $"Загрузчик «{manifest.Loader}» не поддерживается экспортом .mrpack";
            return null;
        }

        if (string.IsNullOrWhiteSpace(manifest.LoaderVersion))
        {
            error = $"Для {manifest.Loader} не указана версия — экспорт невозможен";
            return null;
        }

        // Modrinth's format uses "fabric-loader" for Fabric, while the launcher stores the shorter "fabric".
        dependencies[loader == "fabric" ? "fabric-loader" : loader] = manifest.LoaderVersion.Trim();
        return dependencies;
    }

    private static ExportPlan BuildPlan(string folder, IReadOnlyList<InstalledMod> registry)
    {
        var index = new List<IndexFilePlan>();
        var overrides = new List<OverrideFile>();
        var knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in registry)
        {
            var fileName = Path.GetFileName(entry.FileName);
            if (string.IsNullOrWhiteSpace(fileName))
                continue;

            var contentFolder = ContentFolder(entry.ProjectType);
            var contentDirectory = Path.Combine(folder, contentFolder);
            var source = ModInstaller.GetEntryPath(entry, folder);
            if (!ModInstaller.IsPathInside(contentDirectory, source) || !File.Exists(source))
                continue;

            var relativePath = $"{contentFolder}/{fileName}";
            var local = entry.IsLocalFile || string.IsNullOrWhiteSpace(entry.ProjectId) ||
                        string.IsNullOrWhiteSpace(entry.VersionId);

            if (local)
            {
                var overridePath = "overrides/" + relativePath;
                if (knownPaths.Add(overridePath))
                    overrides.Add(new OverrideFile(overridePath, source));
                continue;
            }

            if (knownPaths.Add(relativePath))
            {
                index.Add(new IndexFilePlan(
                    relativePath,
                    source,
                    fileName,
                    entry.ProjectId,
                    entry.VersionId,
                    IsClientOnly(entry.ProjectType)));
            }
        }

        return new ExportPlan(index, overrides);
    }

    private static string ContentFolder(string? projectType) => projectType?.ToLowerInvariant() switch
    {
        ModrinthProjectTypes.ResourcePack => "resourcepacks",
        ModrinthProjectTypes.Shader => "shaderpacks",
        _ => "mods"
    };

    private static bool IsClientOnly(string? projectType) =>
        projectType?.ToLowerInvariant() is ModrinthProjectTypes.ResourcePack or ModrinthProjectTypes.Shader;

    private static string ModrinthDownloadUrl(string projectId, string versionId, string fileName)
        => $"https://cdn.modrinth.com/data/{Uri.EscapeDataString(projectId)}/versions/{Uri.EscapeDataString(versionId)}/{Uri.EscapeDataString(fileName)}";

    private static async Task<(string Sha1, string Sha512, long Size)> HashFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);

        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
        var buffer = new byte[81920];
        long size = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            size += read;
            sha1.AppendData(buffer, 0, read);
            sha512.AppendData(buffer, 0, read);
        }

        return (Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(sha512.GetHashAndReset()).ToLowerInvariant(),
            size);
    }

    private sealed record IndexDocument(
        [property: JsonPropertyName("formatVersion")] int FormatVersion,
        [property: JsonPropertyName("game")] string Game,
        [property: JsonPropertyName("versionId")] string VersionId,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("summary")] string? Summary,
        [property: JsonPropertyName("files")] IReadOnlyList<IndexFile> Files,
        [property: JsonPropertyName("dependencies")] IReadOnlyDictionary<string, string> Dependencies);

    private sealed record IndexFile(
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("hashes")] IndexHashes Hashes,
        [property: JsonPropertyName("env")] IndexEnvironment Env,
        [property: JsonPropertyName("downloads")] IReadOnlyList<string> Downloads,
        [property: JsonPropertyName("fileSize")] long FileSize);

    private sealed record IndexHashes(
        [property: JsonPropertyName("sha1")] string Sha1,
        [property: JsonPropertyName("sha512")] string Sha512);

    private sealed record IndexEnvironment(
        [property: JsonPropertyName("client")] string Client,
        [property: JsonPropertyName("server")] string Server);

    private sealed record PreparedIndexFile(IndexFile File, string SourcePath);

    private sealed record IndexFilePlan(
        string RelativePath,
        string SourcePath,
        string FileName,
        string ProjectId,
        string VersionId,
        bool IsClientOnly);

    private sealed record OverrideFile(string RelativePath, string SourcePath);

    private sealed record ExportPlan(IReadOnlyList<IndexFilePlan> Index, IReadOnlyList<OverrideFile> Overrides);
}
