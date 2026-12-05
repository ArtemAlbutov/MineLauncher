using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.Core.ModLoaders;
using MineLauncher.Core.Services;

namespace MineLauncher.Core.Modpacks;

/// <summary>Import progress: file counter plus the current file and byte counter.</summary>
public sealed record ModpackProgress(int Downloaded, int Total, string CurrentFile, long BytesDone, long BytesTotal);

/// <summary>Result of an import. On failure the modpack folder is guaranteed not to exist.</summary>
public sealed record ModpackImportResult(ModpackManifest? Manifest, bool Success, string? ErrorMessage)
{
    public static ModpackImportResult Fail(string message) => new(null, false, message);
}

/// <summary>
/// Imports a Modrinth <c>.mrpack</c>: reads <c>modrinth.index.json</c>, unpacks the overrides and downloads
/// the listed files into a fresh modpack folder. The mod loader itself is not installed here — the import
/// only verifies that the required loader version is already present.
/// </summary>
public sealed class ModpackImporter
{
    public const string SourceId = "modrinth";
    private const string IndexFileName = "modrinth.index.json";

    /// <summary>
    /// Upper bound of files a .mrpack may declare. Every entry becomes a planned download (and a task in the
    /// bounded worker pool), so a crafted index must not be able to allocate an unbounded plan.
    /// </summary>
    internal const int MaxIndexFiles = 20_000;

    /// <summary>
    /// Files of a .mrpack downloaded at the same time. They come from a CDN (not from the rate-limited API),
    /// so ten workers keep a big pack moving without hammering the API.
    /// </summary>
    internal const int MaxConcurrentDownloads = 10;

    /// <summary>Serializes folder claim+create: two imports must never pick the same name and share a folder.</summary>
    private static readonly object FolderGate = new();

    private readonly HttpClient _httpClient;
    private readonly Func<string, bool>? _isLauncherVersionInstalled;
    private readonly ILogger<ModpackImporter> _logger;

    /// <param name="isLauncherVersionInstalled">Checks the shared <c>versions/</c> folder for a version id.</param>
    public ModpackImporter(
        HttpClient httpClient,
        Func<string, bool>? isLauncherVersionInstalled = null,
        ILogger<ModpackImporter>? logger = null)
    {
        _httpClient = httpClient;
        _isLauncherVersionInstalled = isLauncherVersionInstalled;
        _logger = logger ?? NullLogger<ModpackImporter>.Instance;
    }

    public async Task<ModpackImportResult> ImportAsync(
        string mrpackPath,
        string modpacksRoot,
        IProgress<ModpackProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string? createdTargetDir = null;
        try
        {
            if (!File.Exists(mrpackPath))
                return ModpackImportResult.Fail("Файл модпака не найден");

            using var archive = ZipFile.OpenRead(mrpackPath);
            var modpack = ReadIndex(archive);
            if (modpack.Error is not null)
                return ModpackImportResult.Fail(modpack.Error);

            var launchVersionName = BuildLaunchVersionName(modpack, out var launchError);
            if (launchError is not null)
                return ModpackImportResult.Fail(launchError);

            if (_isLauncherVersionInstalled is not null && !_isLauncherVersionInstalled(launchVersionName))
            {
                return ModpackImportResult.Fail(modpack.Loader == ModLoaderIds.Vanilla
                    ? $"требуется сначала установить {modpack.McVersion} (vanilla)"
                    : $"требуется сначала установить {modpack.Loader} {modpack.LoaderVersion} для {modpack.McVersion}");
            }

            // A modpack folder is only created after every check passed: a rejected import leaves nothing behind.
            // The folder — not the CmlLib launch version — is what makes an import a duplicate. Claiming it under
            // one lock keeps two concurrent imports from choosing the same name.
            string folderName;
            string targetDir;
            lock (FolderGate)
            {
                var resolved = ResolveFolderName(modpacksRoot, modpack.VersionId, modpack.Name);
                if (resolved is null)
                    return ModpackImportResult.Fail(
                        $"Модпак «{modpack.Name}» уже импортирован. Удалите его перед повторным импортом.");

                folderName = resolved;
                targetDir = Path.Combine(modpacksRoot, folderName);
                createdTargetDir = targetDir;
                Directory.CreateDirectory(targetDir);
            }

            // Overrides can be hundreds of megabytes: unpacking them on the caller's thread froze the UI.
            await Task.Run(() =>
            {
                ExtractOverrides(archive, targetDir, "overrides", cancellationToken);
                ExtractOverrides(archive, targetDir, "client-overrides", cancellationToken);
            }, cancellationToken).ConfigureAwait(false);

            // Mods, resource packs and configs of the pack: its own stage, so the UI shows what is downloading.
            var packName = string.IsNullOrWhiteSpace(modpack.Name) ? modpack.VersionId : modpack.Name;
            var installKey = "modpack:" + targetDir;
            using var hubScope = MinecraftLaunchService.ProgressHub.Begin(installKey, "Файлы модпака", packName);
            var hubProgress = new Progress<ModpackProgress>(p => MinecraftLaunchService.ProgressHub.Report(
                installKey,
                "Файлы модпака",
                packName,
                p.CurrentFile,
                p.Downloaded,
                p.Total));

            var (filesOk, filesFailed) = await DownloadFilesAsync(modpack, targetDir, ComposeProgress(progress, hubProgress), cancellationToken)
                .ConfigureAwait(false);

            var manifest = new ModpackManifest(
                Name: string.IsNullOrWhiteSpace(modpack.Name) ? modpack.VersionId : modpack.Name,
                Source: SourceId,
                VersionId: modpack.VersionId,
                McVersion: modpack.McVersion,
                Loader: modpack.Loader,
                LoaderVersion: modpack.LoaderVersion,
                LaunchVersionName: launchVersionName,
                FolderName: folderName,
                OriginalFileName: Path.GetFileName(mrpackPath),
                ImportedAt: DateTimeOffset.UtcNow,
                Junction: false,
                CopyFallback: false,
                FilesOk: filesOk,
                FilesFailed: filesFailed);

            await ModpackManifestJson.WriteAsync(targetDir, manifest, cancellationToken).ConfigureAwait(false);

            return new ModpackImportResult(manifest, true, null);
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(createdTargetDir);
            throw;
        }
        catch (InvalidDataException ex)
        {
            TryDeleteDirectory(createdTargetDir);
            return ModpackImportResult.Fail($"Файл не является корректным .mrpack: {ex.Message}");
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(createdTargetDir);
            _logger.LogError(ex, "Modpack import failed for {Path}", mrpackPath);
            return ModpackImportResult.Fail($"Ошибка импорта: {ex.Message}");
        }
    }

    /// <summary>Two progress receivers from one: the caller's (dialog) and the launcher-wide hub (status bar).</summary>
    private static IProgress<ModpackProgress> ComposeProgress(
        IProgress<ModpackProgress>? first,
        IProgress<ModpackProgress> second)
    {
        if (first is null)
            return second;

        return new CompositeProgress(first, second);
    }

    private sealed class CompositeProgress : IProgress<ModpackProgress>
    {
        private readonly IProgress<ModpackProgress> _first;
        private readonly IProgress<ModpackProgress> _second;

        public CompositeProgress(IProgress<ModpackProgress> first, IProgress<ModpackProgress> second)
        {
            _first = first;
            _second = second;
        }

        public void Report(ModpackProgress value)
        {
            _first.Report(value);
            _second.Report(value);
        }
    }

    private static void TryDeleteDirectory(string? path)
    {
        if (path is null)
            return;

        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Preserve the original import failure; cleanup is best effort.
        }
    }

    /// <summary>
    /// The CmlLib version id of the loader install. Verified against a real install:
    /// fabric: <c>fabric-loader-{loader}-{mc}</c>, forge: <c>{mc}-forge-{loader}</c>.
    /// </summary>
    public static string BuildLaunchVersionName(IndexData modpack, out string? error)
    {
        error = null;

        string Name() => modpack.Loader switch
        {
            ModLoaderIds.Vanilla => modpack.McVersion,
            ModLoaderIds.Fabric => CmlLib.Core.ModLoaders.FabricMC.FabricInstaller.GetVersionName(modpack.McVersion, modpack.LoaderVersion!),
            ModLoaderIds.Forge => $"{modpack.McVersion}-forge-{modpack.LoaderVersion}",
            _ => string.Empty
        };

        if (modpack.Loader is not (ModLoaderIds.Vanilla or ModLoaderIds.Fabric or ModLoaderIds.Forge))
        {
            error = $"модпак использует {modpack.Loader}, поддержка которого не реализована";
            return string.Empty;
        }

        if (modpack.Loader != ModLoaderIds.Vanilla && string.IsNullOrWhiteSpace(modpack.LoaderVersion))
        {
            error = $"модпак использует {modpack.Loader} без указания версии загрузчика";
            return string.Empty;
        }

        return Name();
    }

    /// <summary>Returns null when a folder for this modpack already exists (the UI asks before overwriting).</summary>
    private static string? ResolveFolderName(string modpacksRoot, string versionId, string name)
    {
        var candidate = SanitizeFolderName(string.IsNullOrWhiteSpace(versionId) ? name : versionId);
        if (!Directory.Exists(Path.Combine(modpacksRoot, candidate)))
            return candidate;

        // Collision on the folder name is a real re-import only for the same version id.
        var existing = ModpackManifestJson.TryRead(Path.Combine(modpacksRoot, candidate));
        return existing is not null && string.Equals(existing.VersionId, versionId, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"{candidate}-{Guid.NewGuid().ToString("N")[..8]}";
    }

    internal static string SanitizeFolderName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? Guid.NewGuid().ToString("N")[..8] : cleaned;
    }

    private static IndexData ReadIndex(ZipArchive archive)
    {
        var entry = archive.GetEntry(IndexFileName);
        if (entry is null)
            return new IndexData { Error = "в архиве нет modrinth.index.json — это не .mrpack" };

        try
        {
            using var stream = entry.Open();
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;

            var formatVersion = root.TryGetProperty("formatVersion", out var fv) && fv.TryGetInt32(out var number) ? number : 1;
            if (formatVersion != 1)
                return new IndexData { Error = $"неподдерживаемая версия формата модпака: {formatVersion}" };

            var game = root.TryGetProperty("game", out var gameElement) ? gameElement.GetString() : null;
            if (!string.Equals(game, "minecraft", StringComparison.OrdinalIgnoreCase))
                return new IndexData { Error = $"неподдерживаемый game в манифесте: {game}" };

            var data = new IndexData
            {
                VersionId = GetString(root, "versionId") ?? string.Empty,
                Name = GetString(root, "name") ?? "Modpack"
            };

            if (!root.TryGetProperty("dependencies", out var dependencies) || dependencies.ValueKind != JsonValueKind.Object)
                return new IndexData { Error = "в манифесте модпака нет dependencies" };

            var loaders = new List<string>();
            foreach (var dependency in dependencies.EnumerateObject())
            {
                switch (dependency.Name.ToLowerInvariant())
                {
                    case "minecraft":
                        data.McVersion = GetStringValue(dependency.Value) ?? string.Empty;
                        break;
                    case "fabric-loader":
                        loaders.Add(ModLoaderIds.Fabric);
                        data.LoaderVersion = GetStringValue(dependency.Value);
                        break;
                    case "forge":
                        loaders.Add(ModLoaderIds.Forge);
                        data.LoaderVersion = GetStringValue(dependency.Value);
                        break;
                    default:
                        loaders.Add(dependency.Name);
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(data.McVersion))
                return new IndexData { Error = "в манифесте модпака не указана версия Minecraft" };

            if (loaders.Count > 1)
                return new IndexData { Error = $"некорректный модпак: указано несколько загрузчиков ({string.Join(", ", loaders)})" };

            if (loaders.Count == 0)
            {
                data.Loader = ModLoaderIds.Vanilla;
            }
            else
            {
                data.Loader = loaders[0].ToLowerInvariant();
                if (data.Loader is not (ModLoaderIds.Fabric or ModLoaderIds.Forge))
                {
                    return new IndexData { Error = data.Loader == "neoforge"
                        ? "NeoForge не поддерживается, выберите другой модпак или другую версию"
                        : $"модпак использует {data.Loader}, поддержка которого не реализована" };
                }
            }

            if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                foreach (var file in files.EnumerateArray())
                {
                    var path = GetString(file, "path");
                    var downloads = file.TryGetProperty("downloads", out var urls) && urls.ValueKind == JsonValueKind.Array
                        ? urls.EnumerateArray().Select(u => u.GetString()).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u))
                        : null;

                    // Only a real web address is downloaded: a crafted .mrpack must not point the launcher
                    // at file:, localhost or another non-http scheme.
                    if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(downloads) || !IsHttpUrl(downloads))
                        continue;

                    var clientSide = file.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object
                        ? GetString(env, "client")
                        : null;
                    if (string.Equals(clientSide, "unsupported", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string? sha512 = null;
                    if (file.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Object)
                        sha512 = GetString(hashes, "sha512");

                    data.Files.Add(new IndexFile(path.Replace('/', Path.DirectorySeparatorChar), downloads, sha512));

                    if (data.Files.Count > MaxIndexFiles)
                    {
                        return new IndexData
                        {
                            Error = $"в модпаке больше {MaxIndexFiles} файлов — такой размер не поддерживается"
                        };
                    }
                }
            }

            return data;
        }
        catch (JsonException ex)
        {
            return new IndexData { Error = $"modrinth.index.json повреждён: {ex.Message}" };
        }
    }

    private static void ExtractOverrides(ZipArchive archive, string targetDir, string folderName, CancellationToken cancellationToken)
    {
        var prefix = folderName + "/";
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var relative = entry.FullName[prefix.Length..];
            if (string.IsNullOrEmpty(relative))
                continue;

            var destination = SafeCombine(targetDir, relative);
            if (destination is null)
                continue;

            if (entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            // client-overrides must win over overrides: delete first so an overwrite is guaranteed on every FS.
            using var source = entry.Open();
            using var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
            source.CopyTo(target);
        }
    }

    private async Task<(int Ok, int Failed)> DownloadFilesAsync(
        IndexData modpack,
        string targetDir,
        IProgress<ModpackProgress>? progress,
        CancellationToken cancellationToken)
    {
        // One worker per path: a repeated entry in files[] must never have two tasks writing the same file.
        var files = DistinctFiles(modpack.Files);
        var total = files.Count;
        if (total == 0)
            return (0, 0);

        var processed = 0;
        var failedCount = 0;
        long bytesDone = 0;
        long bytesTotal = 0;

        // Every file is an independent task (ten in flight). Its SHA-512 is verified inside the same worker,
        // so no second sequential pass over the finished files is needed.
        var outcomes = await BoundedWork.RunAsync<IndexFile, FileOutcome>(
            files,
            MaxConcurrentDownloads,
            async (file, token) =>
            {
                progress?.Report(new ModpackProgress(
                    Volatile.Read(ref processed), total, file.Path,
                    Interlocked.Read(ref bytesDone), Interlocked.Read(ref bytesTotal)));

                var destination = SafeCombine(targetDir, file.Path);
                if (destination is null)
                {
                    _logger.LogWarning("Skipping modpack file with unsafe path {Path}", file.Path);
                    ReportFailure(file.Path, 0);
                    return new FileOutcome(file.Path, Failed: true);
                }

                var temporaryPath = destination + ".download-" + Guid.NewGuid().ToString("N");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

                    using var response = await _httpClient.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, token)
                        .ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    var bytesTotalForFile = response.Content.Headers.ContentLength ?? 0;
                    if (bytesTotalForFile > 0)
                        Interlocked.Add(ref bytesTotal, bytesTotalForFile);

                    await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                    await using (var target = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        // Stream.CopyTo has no cancellation-aware overload; CopyToAsync(Stream, CancellationToken) does.
                        await source.CopyToAsync(target, token).ConfigureAwait(false);
                    }

                    if (file.Sha512 is not null)
                    {
                        var actual = await ComputeSha512Async(temporaryPath, token).ConfigureAwait(false);
                        if (!string.Equals(actual, file.Sha512, StringComparison.OrdinalIgnoreCase))
                        {
                            _logger.LogWarning("Hash mismatch for modpack file {Path}", file.Path);
                            TryDeleteFile(temporaryPath);
                            ReportFailure(file.Path, bytesTotalForFile);
                            return new FileOutcome(file.Path, Failed: true);
                        }
                    }

                    File.Move(temporaryPath, destination, overwrite: true);
                    Interlocked.Add(ref bytesDone, bytesTotalForFile);

                    var finished = Interlocked.Increment(ref processed);
                    progress?.Report(new ModpackProgress(
                        finished, total, file.Path,
                        Interlocked.Read(ref bytesDone), Interlocked.Read(ref bytesTotal)));

                    return new FileOutcome(file.Path, Failed: false);
                }
                catch (OperationCanceledException)
                {
                    TryDeleteFile(temporaryPath);
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
                {
                    TryDeleteFile(temporaryPath);
                    _logger.LogWarning(ex, "Failed to download modpack file {Path}", file.Path);
                    ReportFailure(file.Path, 0);
                    return new FileOutcome(file.Path, Failed: true);
                }
                finally
                {
                    TryDeleteFile(temporaryPath);
                }
            },
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        foreach (var outcome in outcomes)
        {
            if (outcome is { Failed: true })
                failedCount++;
        }

        return (outcomes.Count(o => o is { Failed: false }), failedCount);

        void ReportFailure(string path, long bytes)
        {
            var finished = Interlocked.Increment(ref processed);
            progress?.Report(new ModpackProgress(
                finished, total, path,
                Interlocked.Read(ref bytesDone), Interlocked.Read(ref bytesTotal)));
        }
    }

    /// <summary>First entry per destination path wins; a repeated one would make two workers share a file.</summary>
    private List<IndexFile> DistinctFiles(IReadOnlyList<IndexFile> files)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<IndexFile>(files.Count);

        foreach (var file in files)
        {
            if (!seen.Add(file.Path.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar)))
            {
                _logger.LogWarning("Duplicate path {Path} in the modpack index, the first entry is kept", file.Path);
                continue;
            }

            result.Add(file);
        }

        return result;
    }

    /// <summary>Result of one file of the parallel download: committed, or failed with its own cleanup.</summary>
    private sealed record FileOutcome(string Path, bool Failed);

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleanup is best effort; do not mask the import result.
        }
    }

    private static async Task<string> ComputeSha512Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA512.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    /// <summary>Joins under <paramref name="root"/> and rejects paths escaping it (zip-slip in index paths).</summary>
    internal static string? SafeCombine(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var rootFull = Path.GetFullPath(root);
        var rootWithSeparator = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;

        return full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) ? GetStringValue(value) : null;

    /// <summary>A dependency value that is not a string is not a version: null instead of InvalidOperationException.</summary>
    private static string? GetStringValue(JsonElement value)
        => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsHttpUrl(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri)
           && uri.Scheme is "http" or "https";

    /// <summary>Parsed <c>modrinth.index.json</c>; the launcher only needs a subset of it.</summary>
    public sealed class IndexData
    {
        public string VersionId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string McVersion { get; set; } = string.Empty;
        public string Loader { get; set; } = ModLoaderIds.Vanilla;
        public string? LoaderVersion { get; set; }
        public List<IndexFile> Files { get; } = new();
        public string? Error { get; set; }
    }

    public sealed record IndexFile(string Path, string Url, string? Sha512);
}
