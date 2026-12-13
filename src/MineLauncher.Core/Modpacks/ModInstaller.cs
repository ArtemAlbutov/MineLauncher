using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.Core.Modrinth;
using MineLauncher.Core.Services;

namespace MineLauncher.Core.Modpacks;

/// <summary>Progress of one mod installation, downloaded files and resolved mod names.</summary>
/// <param name="Bytes">Downloaded bytes of the file being fetched right now.</param>
/// <param name="TotalBytes">Expected size of that file; zero when the server did not send one.</param>
/// <param name="BytesPerSecond">Measured speed over the last reporting window.</param>
public sealed record InstallProgress(
    int Done,
    int Total,
    string CurrentFile,
    long Bytes = 0,
    long TotalBytes = 0,
    double BytesPerSecond = 0);

/// <param name="InstalledMods">Names of the mods that were actually downloaded (dependencies included).</param>
/// <param name="SkippedMods">Mods that were already present and were not touched.</param>
public sealed record InstallResult(bool Success, string? ErrorMessage, IReadOnlyList<string>? InstalledMods = null, IReadOnlyList<string>? SkippedMods = null)
{
    public static InstallResult Fail(string error) => new(false, error);
}

/// <summary>One file tracked in <c>.minelauncher-mods.json</c> inside a modpack folder.</summary>
/// <param name="IconUrl">Modrinth icon, cached so the "installed" list can render it offline.</param>
/// <param name="ProjectType">"mod", "resourcepack" or "shader": decides the target folder.</param>
/// <param name="DependencyOf">Title of the project that required this one; null for a direct install. Informational only: which list an entry lands in is decided by <paramref name="IsLibrary"/>.</param>
/// <param name="IsLocal">
/// True for a file found on disk that Modrinth does not know: it has no project/version, is listed
/// under its file name and can still be removed through the launcher. Null means "not local" and is
/// what old registries contain, so existing entries keep their meaning.
/// </param>
/// <param name="Sha1">
/// Lowercase SHA-1 of the file as it lies in the folder. Filled by installs and scans when the hash is
/// known; null for entries written by older versions. Used to recognize the same bytes twice.
/// </param>
/// <param name="FileSize">
/// Size in bytes at the moment of the scan; null for entries written by installs and older versions.
/// Together with <see cref="Sha1"/> it tells a rewritten file from the very same one.
/// </param>
/// <param name="IsLibrary">
/// Answer of Modrinth: the project carries the <c>library</c> category (Fabric API, Cloth Config).
/// Libraries are listed separately from mods, no matter whether the user installed them or they came in as a
/// dependency. Null means "not known yet": entries from older builds and freshly saved installs are filled
/// in by <see cref="ModInstaller.RefreshLibraryFlagsAsync"/>, which keeps the meaning of the old registries.
/// </param>
public sealed record InstalledMod(
    string ProjectId,
    string VersionId,
    string FileName,
    string Title,
    DateTimeOffset InstalledAt,
    string? IconUrl = null,
    string ProjectType = ModrinthProjectTypes.Mod,
    string? DependencyOf = null,
    bool? IsLocal = null,
    string? Sha1 = null,
    long? FileSize = null,
    bool? IsLibrary = null)
{
    /// <summary>Kept for older registries and diagnostics: the title of the project that pulled this file in.</summary>
    public bool IsDependency => !string.IsNullOrWhiteSpace(DependencyOf);

    /// <summary>Non-null friendly flag: a file the launcher tracks without a Modrinth project.</summary>
    [JsonIgnore]
    public bool IsLocalFile => IsLocal == true;

    /// <summary>
    /// The library flag as the UI needs it: Modrinth says so, or the entry is older than the flag and was only
    /// pulled in as a dependency (which libraries almost always are). Local files are never libraries.
    /// </summary>
    [JsonIgnore]
    public bool Library => !IsLocalFile && (IsLibrary ?? IsDependency);

    public bool HasSha1 => !string.IsNullOrWhiteSpace(Sha1);

    /// <summary>True when the library flag of a Modrinth project still has to be resolved.</summary>
    [JsonIgnore]
    public bool NeedsLibraryLookup => !IsLocalFile && IsLibrary is null && ProjectId.Length > 0;
}

/// <summary>Which Minecraft version and loader a modpack is built for.</summary>
public sealed record ModpackContext(string McVersion, string Loader);

/// <summary>Outcome of <see cref="ModInstaller.ScanLocalContentAsync"/>: what the folder contained.</summary>
/// <param name="Added">Files that were not tracked before and are now in the registry.</param>
/// <param name="Recognized">Of those, how many Modrinth could identify (title and icon come from it).</param>
/// <param name="Local">Of those, how many were unknown to Modrinth (added as local files).</param>
/// <param name="AlreadyTracked">Files that were already listed with exactly this content.</param>
/// <param name="Upgraded">
/// Local entries whose bytes Modrinth now resolved: they were rewritten with the real project, title,
/// version and icon ("Локальный" badge gone). Nothing was downloaded for them.
/// </param>
/// <param name="Removed">Registry entries whose file no longer exists in the folder (deleted by hand).</param>
/// <param name="Error">Set when the folder or the registry could not be read; the scan stops.</param>
public sealed record ContentScanResult(
    int Added,
    int Recognized,
    int Local,
    int AlreadyTracked,
    string? Error = null,
    int Upgraded = 0,
    int Removed = 0)
{
    public static ContentScanResult Fail(string error) => new(0, 0, 0, 0, error);

    /// <summary>True when the registry has to be written (a new, a rewritten or a dropped entry).</summary>
    public bool HasChanges => Added > 0 || Upgraded > 0 || Removed > 0;
}

/// <summary>One file being hashed and looked up; <see cref="Done"/> of <see cref="Total"/> files.</summary>
public sealed record ContentScanProgress(int Done, int Total, string FileName);

/// <summary>
/// Installs Modrinth mods (and their required dependencies) into a modpack's <c>mods/</c> folder and
/// keeps the <c>.minelauncher-mods.json</c> registry in sync.
/// </summary>
public sealed class ModInstaller
{
    public const string RegistryFileName = ".minelauncher-mods.json";
    private const int MaxDependencyDepth = 8;

    /// <summary>
    /// Files downloaded at the same time. Modrinth serves files from its CDN (not the rate-limited API), so
    /// eight parallel downloads finish a big dependency tree quickly while the metadata requests stay at five.
    /// </summary>
    internal const int MaxConcurrentDownloads = 8;

    /// <summary>Modrinth metadata requests in flight at once (hash lookups, library flags).</summary>
    private const int MaxConcurrentRequests = 5;

    /// <summary>Files hashed at the same time during a folder scan: disk bound, four is plenty.</summary>
    private const int MaxConcurrentHashes = 4;

    /// <summary>
    /// One gate per build folder. The registry file is read-modify-written by a scan, an install, an uninstall
    /// and a library migration; without the gate two of them read the same list and the last write silently
    /// drops the other's entry.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RegistryGates =
        new(StringComparer.OrdinalIgnoreCase);

    private static SemaphoreSlim GetRegistryGate(string modpackDir)
    {
        var key = modpackDir;
        try
        {
            key = Path.GetFullPath(modpackDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // An invalid path still gets a stable key: the operation itself reports the real error.
        }

        return RegistryGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
    }

    /// <summary>Runs one read-modify-write of the registry while no other operation touches the same folder.</summary>
    private static async Task<T> WithRegistryGateAsync<T>(
        string modpackDir,
        Func<Task<T>> work,
        CancellationToken cancellationToken)
    {
        var gate = GetRegistryGate(modpackDir);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>SHA-1 is the algorithm Modrinth indexes files by; kept lowercase like the API answers.</summary>
    public const string Sha1Algorithm = "sha1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly ModrinthClient _client;
    /// <summary>A download that produces no bytes for this long is dead: the CDN connection stalled.</summary>
    private const int StallTimeoutSeconds = 30;

    private readonly HttpClient _httpClient;
    private readonly ILogger<ModInstaller> _logger;

    public ModInstaller(ModrinthClient client, HttpClient httpClient, ILogger<ModInstaller>? logger = null)
    {
        _client = client;
        _httpClient = httpClient;
        _logger = logger ?? NullLogger<ModInstaller>.Instance;
    }

    public static string GetRegistryPath(string modpackDir) => Path.Combine(modpackDir, RegistryFileName);

    public static string GetModsDirectory(string modpackDir) => Path.Combine(modpackDir, "mods");

    /// <summary>Folder of a project type inside the modpack: <c>mods</c>, <c>resourcepacks</c> or <c>shaderpacks</c>.</summary>
    public static string GetContentDirectory(string modpackDir, string? projectType)
        => Path.Combine(modpackDir, ContentFolder(projectType));

    private static string ContentFolder(string? projectType) => CatalogSemantics.FolderName(projectType);

    /// <summary>File extensions the launcher tracks per content type (compared case-insensitively).</summary>
    internal static IReadOnlyList<string> ContentExtensions(string? projectType) => projectType?.ToLowerInvariant() switch
    {
        ModrinthProjectTypes.ResourcePack => new[] { ".zip" },
        ModrinthProjectTypes.Shader => new[] { ".zip" },
        _ => new[] { ".jar" }
    };

    /// <summary>
    /// Registry entries that point at a file which is not on disk any more (the user deleted it by hand).
    /// Such an entry makes the launcher believe the mod is installed and refuse to download it again, so it is
    /// dropped whenever the registry is read for an install or a scan. The folder is only looked at when it
    /// exists: a folder that is not there yet says nothing about its files (nothing was installed in it).
    /// </summary>
    public static bool IsPhantomEntry(InstalledMod entry, string modpackDir)
    {
        if (string.IsNullOrWhiteSpace(modpackDir) || !Directory.Exists(modpackDir))
            return false;

        var directory = GetContentDirectory(modpackDir, entry.ProjectType);
        if (!Directory.Exists(directory))
            // The build exists but its content folder was deleted: the file is gone, the entry is stale.
            return true;

        return !IsEntryFilePresent(entry, modpackDir);
    }

    /// <summary>
    /// True when the file of a registry entry really lies in the content folder of <paramref name="modpackDir"/>.
    /// The check is strict on purpose: a bare <see cref="File.Exists(string)"/> is not enough here. The shared
    /// folders of a build (<c>libraries/</c>, <c>versions/</c>, <c>assets/</c>) are junctions to the main game
    /// directory, so a file that only exists somewhere else in the launcher tree must never make an entry look
    /// installed. A file renamed in casing is still accepted (same bytes in the same folder).
    /// </summary>
    public static bool IsEntryFilePresent(InstalledMod entry, string modpackDir)
    {
        if (string.IsNullOrWhiteSpace(modpackDir) || string.IsNullOrWhiteSpace(entry.FileName))
            return false;

        try
        {
            var path = Path.Combine(GetContentDirectory(modpackDir, entry.ProjectType), entry.FileName);
            if (File.Exists(path))
                return true;

            // Case-insensitive file systems: a file renamed in casing is still the same file in the folder.
            var directory = Path.GetDirectoryName(path);
            return directory is not null && Directory.Exists(directory) &&
                   Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                       .Any(file => string.Equals(file, path, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable folder says nothing about the file: the entry is kept, not silently forgotten.
            // "false" here means "the file is gone", and DropPhantomEntries would delete the entry of a mod
            // that is still on disk — a transient lock (antivirus, the running game) must not do that.
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            // The name cannot exist on this file system: the entry really points at no file.
            return false;
        }
    }



    /// <summary>
    /// Absolute path a registry entry has to lie at: <c>&lt;modpackDir&gt;/&lt;mods|resourcepacks|shaderpacks&gt;/&lt;file&gt;</c>.
    /// <para>
    /// Normalized through <see cref="FileInfo.FullName"/>, so a trailing separator, a <c>.</c> segment or a path built
    /// from a relative folder never produces a second spelling of the same file. The folder always belongs to the
    /// given build: a file of another build (or of the shared game directory the build links to) never lands here.
    /// </para>
    /// </summary>
    public static string GetEntryPath(InstalledMod entry, string modpackDir)
        => new FileInfo(Path.Combine(GetContentDirectory(modpackDir, entry.ProjectType), entry.FileName)).FullName;

    /// <summary>
    /// True when <paramref name="actual"/> names the very same file as <paramref name="expected"/>: both are
    /// normalized to their absolute form first, so <c>File.Exists</c> can never be fooled by another spelling.
    /// </summary>
    public static bool IsSamePath(string expected, string actual)
    {
        try
        {
            return string.Equals(Path.GetFullPath(actual), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when <paramref name="path"/> really lies inside <paramref name="root"/>. A registry file is user
    /// data and can be hand-edited; a name with ".." must never make the launcher delete a file of another build.
    /// </summary>
    internal static bool IsPathInside(string root, string path)
    {
        try
        {
            var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(rootFull, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Reads the registry; a missing or broken file yields an empty list.</summary>
    public static async Task<IReadOnlyList<InstalledMod>> ReadRegistryAsync(string modpackDir, CancellationToken cancellationToken = default)
    {
        var path = GetRegistryPath(modpackDir);
        if (!File.Exists(path))
            return Array.Empty<InstalledMod>();

        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<List<InstalledMod>>(stream, JsonOptions, cancellationToken).ConfigureAwait(false)
                   ?? new List<InstalledMod>();
        }
        catch (JsonException)
        {
            // The registry is the only list of what was installed. Preserve a damaged file before an install or
            // a scan reads an empty list and writes it back over the entries.
            FileQuarantine.TryPreserve(path);
            return Array.Empty<InstalledMod>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<InstalledMod>();
        }
    }

    public static Task WriteRegistryAsync(string modpackDir, IReadOnlyList<InstalledMod> mods, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(modpackDir);
        var path = GetRegistryPath(modpackDir);

        // A unique temporary name per write: two concurrent writers (a scan and an install) must never share
        // one .tmp file, and the rename itself stays atomic, so a reader sees the old registry or the new one.
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        return WriteCoreAsync(tmp, path, mods, cancellationToken);
    }

    /// <summary>Writes the registry next to the other consumers: a rename over the old file, never a partial write.</summary>
    private static async Task WriteCoreAsync(string tmp, string path, IReadOnlyList<InstalledMod> mods, CancellationToken cancellationToken)
    {
        try
        {
            await using (var stream = File.Create(tmp))
                await JsonSerializer.SerializeAsync(stream, mods, JsonOptions, cancellationToken).ConfigureAwait(false);

            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            // A failed serialization must not leave a .tmp file next to the registry forever.
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Registers files that were copied into the modpack by hand (no launcher install). Every candidate is
    /// hashed and looked up in Modrinth, and the answer decides how the file is tracked:
    /// <list type="bullet">
    /// <item><b>200 OK</b> (known hash): the entry becomes a normal installed project — project/version id,
    /// title, icon, no <see cref="InstalledMod.IsLocal"/> flag, so it looks exactly like a catalog install.
    /// A local entry of the same file is upgraded in place instead of being added twice.</item>
    /// <item><b>404 Not Found</b>: the file is stored as a local entry, titled by its file name.</item>
    /// </list>
    /// Only the folder of the given type is read: <c>mods/</c> takes <c>.jar</c>, resource packs and
    /// shaders take <c>.zip</c>.
    /// The scan is a synchronization, so the registry heals itself:
    /// <list type="bullet">
    /// <item>an entry of this folder whose file is gone is dropped (deleted by hand in Explorer);</item>
    /// <item>a file without an entry is added (copied by hand);</item>
    /// <item>an entry whose file is still there is left alone, unless its bytes resolve to a project that
    /// is not known yet (the local → project upgrade).</item>
    /// </list>
    /// Nothing is registered twice: a duplicate is detected by project id, by exact file name and by
    /// SHA-1, whatever the file name the copy has. The registry is written only when something changed.
    /// </summary>
    public Task<ContentScanResult> ScanLocalContentAsync(
        string modpackDir,
        string projectType,
        IProgress<ContentScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => WithRegistryGateAsync(
            modpackDir,
            () => ScanLocalContentCoreAsync(modpackDir, projectType, progress, cancellationToken),
            cancellationToken);

    private async Task<ContentScanResult> ScanLocalContentCoreAsync(
        string modpackDir,
        string projectType,
        IProgress<ContentScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(modpackDir) || !Directory.Exists(modpackDir))
            return ContentScanResult.Fail("Папка сборки не найдена");

        var directory = GetContentDirectory(modpackDir, projectType);
        if (!Directory.Exists(directory))
            return new ContentScanResult(0, 0, 0, 0);

        List<InstalledMod> registry;
        try
        {
            registry = (await ReadRegistryAsync(modpackDir, cancellationToken).ConfigureAwait(false)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ContentScanResult.Fail($"Не удалось прочитать реестр: {ex.Message}");
        }

        // Phase 1 of the self-healing: entries of this folder whose file is gone are forgotten, so the
        // mod shows up as "not installed" and can be installed again (entries of other folders stay).
        var (kept, removed) = DropPhantomEntries(registry, modpackDir);
        registry = kept;
        if (removed > 0)
            _logger.LogInformation("{Count} registry entries had no file on disk and were removed", removed);

        var extensions = ContentExtensions(projectType);
        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(directory)
                .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(f => extensions.Any(ext => f.Name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ContentScanResult.Fail($"Не удалось прочитать папку {Path.GetFileName(directory)}/: {ex.Message}");
        }

        // Two dictionaries on purpose: the file name is matched exactly first (a duplicate file name is never
        // listed twice), and case-insensitively second (Windows copied the file with another casing).
        var entriesExact = new Dictionary<string, InstalledMod>(StringComparer.Ordinal);
        var entries = new Dictionary<string, InstalledMod>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in registry)
        {
            // Only entries of the folder being scanned: a same-named file of another content type must not
            // be rewritten as this type (a shader pack.zip and a resource pack pack.zip are different files).
            if (!MatchesProjectType(entry.ProjectType, projectType))
                continue;

            entriesExact[entry.FileName] = entry;
            entries[entry.FileName] = entry;
        }

        var knownHashes = registry
            .Where(m => m.HasSha1)
            .Select(m => m.Sha1!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Entries that already sit in this folder: a second copy of the same project must not be listed.
        var projectsInFolder = registry
            .Where(m => MatchesProjectType(m.ProjectType, projectType) && !m.IsLocalFile && m.ProjectId.Length > 0)
            .Select(m => m.ProjectId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // An entry whose file was replaced on disk (same name, other bytes) is re-examined, not skipped.
        var candidates = new List<FileInfo>(files.Count);
        var duplicateFiles = 0;

        foreach (var file in files)
        {
            if (!entriesExact.TryGetValue(file.Name, out var entry) && !entries.TryGetValue(file.Name, out entry))
            {
                candidates.Add(file);
                continue;
            }

            // A local entry without a stored size (written by an older build) is re-examined as well: that is
            // exactly the entry the upgrade has to fix.
            if (entry.IsLocalFile && entry.FileSize != file.Length)
            {
                candidates.Add(file);
                continue;
            }

            duplicateFiles++;
        }

        var added = 0;
        var recognized = 0;
        var local = 0;
        var upgraded = 0;

        // Hash everything first: Modrinth can resolve a whole folder in one POST /version_files request.
        // The files are hashed in parallel (four at a time); the duplicate check stays sequential and in
        // folder order, so which copy is kept still follows the sorted file list.
        var hashedSlots = await BoundedWork.RunAsync<FileInfo, HashedFile>(
            candidates,
            MaxConcurrentHashes,
            async (file, token) =>
            {
                try
                {
                    var sha1 = await ComputeSha1Async(file.FullName, token).ConfigureAwait(false);
                    return new HashedFile(file, sha1);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Cannot hash {File}, skipped", file.FullName);
                    return null!;
                }
            },
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        var hashed = new List<(FileInfo File, string Sha1)>(candidates.Count);
        var hashedCount = 0;

        foreach (var slot in hashedSlots)
        {
            if (slot is null)
                continue;

            progress?.Report(new ContentScanProgress(Interlocked.Increment(ref hashedCount), candidates.Count, slot.File.Name));

            // The very same bytes are already listed under another name (a second copy of the mod).
            // The entry's own hash does not count: a local entry being re-examined carries its old hash.
            entriesExact.TryGetValue(slot.File.Name, out var tracked);
            if (!string.Equals(tracked?.Sha1, slot.Sha1, StringComparison.OrdinalIgnoreCase) && !knownHashes.Add(slot.Sha1))
            {
                duplicateFiles++;
                _logger.LogInformation("{File} duplicates an already tracked file, not added twice", slot.File.Name);
                continue;
            }

            hashed.Add((slot.File, slot.Sha1));
        }

        if (hashed.Count > 0)
            await Task.Delay(LookupDelay, cancellationToken).ConfigureAwait(false);

        var lookups = await ResolveHashesAsync(hashed.Select(h => h.Sha1).ToList(), cancellationToken).ConfigureAwait(false);

        foreach (var (file, sha1) in hashed)
        {
            lookups.TryGetValue(sha1, out var match);

            // The project is already installed in this folder (other file name, or its own entry):
            // the copied file is ignored, the registry must not grow a second card for the same mod.
            if (match is not null && projectsInFolder.Contains(match.ProjectId))
            {
                duplicateFiles++;
                _logger.LogInformation("{File} is a second copy of an installed project, not added", file.Name);
                continue;
            }

            entriesExact.TryGetValue(file.Name, out var existing);
            var entry = BuildEntry(file, sha1, match, projectType, existing);

            if (existing is not null)
            {
                // Same file name: the entry is rewritten in place (never duplicated).
                var index = registry.IndexOf(existing);
                if (index >= 0)
                    registry[index] = entry;
                else
                    registry.Add(entry);

                entriesExact[entry.FileName] = entry;
                entries[entry.FileName] = entry;

                if (match is not null)
                {
                    projectsInFolder.Add(match.ProjectId);
                    if (existing.IsLocalFile)
                        upgraded++;
                }

                continue;
            }

            registry.Add(entry);
            entriesExact[entry.FileName] = entry;
            entries[entry.FileName] = entry;
            added++;

            if (entry.IsLocalFile)
            {
                local++;
            }
            else
            {
                recognized++;
                projectsInFolder.Add(entry.ProjectId);
            }
        }

        if (added > 0 || upgraded > 0 || removed > 0)
        {
            try
            {
                await WriteRegistryAsync(modpackDir, registry, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ContentScanResult.Fail($"Не удалось сохранить реестр: {ex.Message}");
            }
        }

        return new ContentScanResult(added, recognized, local, duplicateFiles, Error: null, Upgraded: upgraded, Removed: removed);
    }

    /// <summary>One log line per dropped entry: which file was expected and in which folder it was looked for.</summary>
    private void LogPhantoms(IReadOnlyList<InstalledMod> loaded, IReadOnlyList<InstalledMod> kept, string modpackDir)
    {
        foreach (var phantom in loaded.Except(kept))
        {
            // Information, not Debug: the file sink writes every level, and a refused install has to be
            // explainable from %APPDATA%\MineLauncher\logs\launcher.log with the exact path that was checked.
            _logger.LogInformation(
                "Фантомный мод «{Title}» ({ProjectId}) удалён из реестра: файла нет по пути {Path}",
                phantom.Title, phantom.ProjectId, GetEntryPath(phantom, modpackDir));
        }
    }

    /// <summary>Drops every entry whose file is gone; returns the kept entries and how many were removed.</summary>
    public static (List<InstalledMod> Entries, int Removed) DropPhantomEntries(
        IEnumerable<InstalledMod> registry,
        string modpackDir)
    {
        var kept = new List<InstalledMod>();
        var removed = 0;

        foreach (var entry in registry)
        {
            if (IsPhantomEntry(entry, modpackDir))
            {
                removed++;
                continue;
            }

            kept.Add(entry);
        }

        return (kept, removed);
    }

    /// <summary>Registry entries of a scan are compared only inside the folder they were found in.</summary>
    private static bool MatchesProjectType(string? entryType, string scanType)
        => string.Equals(
            string.IsNullOrWhiteSpace(entryType) ? ModrinthProjectTypes.Mod : entryType,
            string.IsNullOrWhiteSpace(scanType) ? ModrinthProjectTypes.Mod : scanType,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>What Modrinth answered for one hash: its project, title, icon and version.</summary>
    private sealed record HashMatch(string ProjectId, string VersionId, string Title, string? IconUrl, string? VersionNumber);

    /// <summary>One hashed file of a scan; the parallel hashing phase hands these back in folder order.</summary>
    private sealed record HashedFile(FileInfo File, string Sha1);

    /// <summary>
    /// Resolves a folder's hashes: one <c>POST /version_files</c> first, a single
    /// <c>GET /version_file/{hash}</c> only for the hashes the bulk answer did not cover (the bulk
    /// endpoint does not carry project/version context, so an unmatched hash is re-checked once).
    /// A Modrinth outage leaves the files local instead of failing the whole scan.
    /// <para>
    /// Both phases fan out with a hard limit of five requests in flight: a folder of fifty mods resolves in
    /// seconds instead of fifty round trips, without ever hammering the API.
    /// </para>
    /// </summary>
    /// <returns>sha1 → match, for the hashes Modrinth knows. An unknown hash is absent (the file stays local).</returns>
    private async Task<IReadOnlyDictionary<string, HashMatch>> ResolveHashesAsync(
        IReadOnlyList<string> hashes,
        CancellationToken cancellationToken)
    {
        var result = new ConcurrentDictionary<string, HashMatch>(StringComparer.OrdinalIgnoreCase);
        if (hashes.Count == 0)
            return result;

        try
        {
            var bulk = await _client.GetVersionFilesAsync(hashes, cancellationToken).ConfigureAwait(false);

            var known = bulk
                .Where(pair => pair.Value.ProjectId is { Length: > 0 } && pair.Value.VersionId is { Length: > 0 })
                .Select(pair => (Hash: pair.Key, File: pair.Value))
                .ToList();

            // Title and icon are one project request per file: fetched together, five at a time.
            await BoundedWork.RunAsync<(string Hash, ModrinthVersionFile File), HashMatch>(
                known,
                MaxConcurrentRequests,
                async (item, token) =>
                {
                    var project = await GetProjectAsync(item.File.ProjectId!, token).ConfigureAwait(false);
                    var match = new HashMatch(
                        item.File.ProjectId!,
                        item.File.VersionId!,
                        project?.Title ?? item.File.FileName,
                        project?.IconUrl,
                        null);

                    result[item.Hash] = match;
                    return match;
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                   (ex is ModrinthException or HttpRequestException or TaskCanceledException))
        {
            _logger.LogWarning(ex, "Bulk hash lookup failed, falling back to single lookups");
        }

        var unknown = hashes.Where(h => !result.ContainsKey(h)).ToList();

        await BoundedWork.RunAsync<string, HashMatch>(
            unknown,
            MaxConcurrentRequests,
            async (hash, token) =>
            {
                try
                {
                    var versionFile = await _client.GetVersionFileByHashAsync(hash, token).ConfigureAwait(false);
                    if (versionFile?.ProjectId is not { Length: > 0 } projectId || versionFile.VersionId is not { Length: > 0 } versionId)
                        return null!;

                    var project = await GetProjectAsync(projectId, token).ConfigureAwait(false);
                    var match = new HashMatch(projectId, versionId, project?.Title ?? versionFile.FileName, project?.IconUrl, null);
                    result[hash] = match;
                    return match;
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                                           (ex is ModrinthException or HttpRequestException or TaskCanceledException))
                {
                    _logger.LogWarning(ex, "Modrinth hash lookup failed for {Hash}, file added as local", hash);
                    return null!;
                }
            },
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>
    /// Registry entry for one found file. A known hash produces a regular installed project (the same shape a
    /// catalog install writes: project/version ids, real title, icon, <see cref="InstalledMod.IsLocal"/> false),
    /// anything else a local entry titled by the file name. A transient Modrinth failure must not drop the file
    /// from the list: it is then kept as local. An existing local entry upgraded to a project also inherits the
    /// dependency link of its dependencies, so a library found by hand stays a library after recognition.
    /// </summary>
    private static InstalledMod BuildEntry(FileInfo file, string sha1, HashMatch? match, string projectType, InstalledMod? existing)
    {
        if (match is not null)
        {
            // The folder the file was found in decides its type: that is the one the game reads.
            return new InstalledMod(
                match.ProjectId,
                match.VersionId,
                file.Name,
                match.Title,
                DateTimeOffset.UtcNow,
                match.IconUrl,
                projectType,
                // A library stays a library after recognition.
                existing?.DependencyOf,
                IsLocal: false,
                Sha1: sha1,
                FileSize: file.Length);
        }

        // Unknown file: a local entry. An already recognized project whose newer file Modrinth does not know
        // keeps its project data instead of losing it to a generic "local" card.
        if (existing is { IsLocalFile: false, ProjectId.Length: > 0 })
            return existing with { Sha1 = sha1, FileSize = file.Length };

        return new InstalledMod(
            LocalProjectId(file.Name),
            string.Empty,
            file.Name,
            Path.GetFileNameWithoutExtension(file.Name),
            DateTimeOffset.UtcNow,
            IconUrl: null,
            projectType,
            DependencyOf: null,
            Sha1: sha1,
            IsLocal: true,
            FileSize: file.Length);
    }

    /// <summary>Stable synthetic id for a file Modrinth does not know: the file name, escaped.</summary>
    internal static string LocalProjectId(string fileName)
        => "local:" + fileName.Trim().ToLowerInvariant();

    /// <summary>Pause between Modrinth lookups: the API allows 300 requests per minute.</summary>
    private static readonly TimeSpan LookupDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>SHA-1 of a file in lowercase hex, the form Modrinth expects in the lookup URL.</summary>
    internal static async Task<string> ComputeSha1Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
        var hash = await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Installs a project with every <c>required</c> dependency, newest matching version first.
    /// An already installed project is reported in <see cref="InstallResult.SkippedMods"/> and left untouched —
    /// but only when its file is really on disk: registry entries whose file was deleted by hand are dropped
    /// first, so such a mod is installed again instead of being refused as "already installed".
    /// Only the requested project itself counts for that answer: a dependency found in the folder is skipped,
    /// never used to refuse the root (Sodium installed must not block Iris).
    /// </summary>
    /// <param name="force">
    /// "Переустановить": every "already installed" check (<see cref="IsPhantomEntry"/>, present copies, the
    /// installed project of the same id) is ignored and the root project is downloaded again over its old file.
    /// Required dependencies that are genuinely present are still left alone: they are not what the user asked for.
    /// </param>
    /// <param name="versionId">
    /// Pin the root project to one Modrinth version instead of its newest compatible one (used by "Обновить всё").
    /// When the new file has another name, the old file of the same project is removed, so the build never ends
    /// up with two jars of one mod.
    /// </param>
    public Task<InstallResult> InstallModAsync(
        string projectId,
        string modpackDir,
        ModpackContext context,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string projectType = ModrinthProjectTypes.Mod,
        bool force = false,
        string? versionId = null)
        => WithRegistryGateAsync(
            modpackDir,
            () => InstallModCoreAsync(projectId, modpackDir, context, progress, cancellationToken, projectType, force, versionId),
            cancellationToken);

    private async Task<InstallResult> InstallModCoreAsync(
        string projectId,
        string modpackDir,
        ModpackContext context,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken,
        string projectType,
        bool force,
        string? versionId)
    {
        var plan = new List<PlannedMod>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loadedRegistry = await ReadRegistryAsync(modpackDir, cancellationToken).ConfigureAwait(false);

        // With force the registry must stay exactly as it is: nothing is judged missing, nothing is dropped.
        var (registry, removed) = force
            ? (loadedRegistry.ToList(), 0)
            : DropPhantomEntries(loadedRegistry, modpackDir);
        if (removed > 0)
        {
            LogPhantoms(loadedRegistry, registry, modpackDir);
            _logger.LogInformation("{Count} registry entries had no file on disk and were removed before installing {ProjectId}", removed, projectId);
            await WriteRegistryAsync(modpackDir, registry, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation(
            "Установка {ProjectId} в {Folder} (тип {Type}, force: {Force})",
            projectId, new DirectoryInfo(modpackDir).FullName, projectType, force);

        var rootTitle = projectId;

        var rootResult = versionId is null
            ? await ResolveAsync(projectId, projectType, context, plan, visited, progress, "Поиск мода", 0, cancellationToken)
                .ConfigureAwait(false)
            : await ResolveExactVersionAsync(versionId, context, plan, visited, cancellationToken, projectType, projectId)
                .ConfigureAwait(false);
        if (rootResult is not null)
            return InstallResult.Fail(rootResult);

        if (plan.Count > 0)
            rootTitle = plan[0].Title;

        // Diagnostics: a card refusing to install must be explainable from the log (which entry, which path).
        // Information level on purpose: the file sink writes it to launcher.log.
        foreach (var item in plan)
        {
            foreach (var entry in registry.Where(m =>
                         string.Equals(m.FileName, item.FileName, StringComparison.OrdinalIgnoreCase) ||
                         (!m.IsLocalFile && string.Equals(m.ProjectId, item.ProjectId, StringComparison.OrdinalIgnoreCase))))
            {
                var path = GetEntryPath(entry, modpackDir);
                _logger.LogInformation(
                    "Сверка «{Title}»: запись {ProjectId} ↗ {File} = {State}",
                    entry.Title, entry.ProjectId, path, File.Exists(path) ? "файл на месте" : "файла нет");
            }
        }

        // The root is the project the user asked for; the rest of the plan are its required dependencies.
        // Only the root decides "already installed": a dependency that happens to be in the folder must never
        // make the launcher refuse the mod that pulled it in (Sodium installed → Iris still has to download).
        var root = plan.FirstOrDefault(p => string.Equals(p.ProjectId, projectId, StringComparison.OrdinalIgnoreCase));
        if (root is null)
            return InstallResult.Fail($"{projectId}: не удалось подготовить файл для установки");

        // Entries whose file really lies in THIS folder: the only ones that may be reused. Phantom entries are
        // already dropped above (except with force, where they are deliberately left untouched).
        var presentEntries = registry.Where(m => IsEntryFilePresent(m, modpackDir)).ToList();

        if (!force)
        {
            // A file that is already there under another name (copied by hand, then found by a scan) is the
            // same mod: its bytes are compared before anything is downloaded again.
            var reuse = await FindPresentCopies(root, presentEntries, modpackDir, cancellationToken).ConfigureAwait(false);
            if (reuse is not null)
                return reuse;

            // The project itself sits in this folder (same bytes, another file name, or a newer file):
            // downloading it would put a second copy of the mod next to the installed one.
            var present = FindInstalledProject(root, presentEntries, modpackDir, projectType);
            if (present is not null)
                return present;
        }

        // Dependencies that are genuinely installed are skipped by file name, project id or the very same bytes.
        // The root is never skipped here: with force it is downloaded over its old file, without force it has
        // just been proven absent above.
        var skippedDependencies = plan
            .Where(p => !string.Equals(p.ProjectId, projectId, StringComparison.OrdinalIgnoreCase) &&
                        IsPlannedItemPresent(p, presentEntries))
            .ToList();

        // Two workers must never write the same file: the plan is deduplicated by project id and target path
        // before a single request is made, so a race cannot even start.
        var toInstall = DistinctDownloads(plan.Where(p => !skippedDependencies.Contains(p)));

        if (toInstall.Count == 0)
        {
            return new InstallResult(true, null,
                Array.Empty<string>(),
                plan.Select(p => p.Title).ToList());
        }

        if (force)
        {
            _logger.LogInformation(
                "Переустановка «{Title}» (force): скачивается заново, старый файл будет перезаписан. Цели: {Files}",
                rootTitle, string.Join(", ", toInstall.Select(p => GetEntryPath(
                    new InstalledMod(p.ProjectId, p.VersionId, p.FileName, p.Title, DateTimeOffset.UtcNow, ProjectType: p.ProjectType),
                    modpackDir))));
        }

        var stagedFiles = new List<(PlannedMod Item, string TemporaryPath, string TargetPath)>();
        var installedTitles = new List<string>();

        try
        {
            // Every file is fetched independently: five requests in flight, no more. The bar follows the
            // number of finished files (Interlocked), while the file names arrive in completion order.
            var done = 0;
            var downloads = await BoundedWork.RunAsync<PlannedMod, DownloadOutcome>(
                toInstall,
                MaxConcurrentDownloads,
                async (item, token) =>
                {
                    progress?.Report(new InstallProgress(Volatile.Read(ref done), toInstall.Count, item.FileName));

                    DownloadOutcome outcome;
                    try
                    {
                        var staged = await StageDownloadAsync(
                                item, modpackDir, token,
                                (bytes, total, speed) => progress?.Report(new InstallProgress(
                                    Volatile.Read(ref done), toInstall.Count, item.FileName, bytes, total, speed)))
                            .ConfigureAwait(false);
                        outcome = new DownloadOutcome(item, staged.Error, staged.TemporaryPath, staged.TargetPath);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // A failing download must not take the other workers down: its error is returned,
                        // the files the others already staged are deleted below.
                        _logger.LogWarning(ex, "Mod download failed for {Url}", item.Url);
                        outcome = new DownloadOutcome(item, $"{item.Title}: {ex.Message}", null, null);
                    }

                    progress?.Report(new InstallProgress(Interlocked.Increment(ref done), toInstall.Count, item.FileName));
                    return outcome;
                },
                cancellationToken).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                DeleteStaged(downloads);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var firstError = downloads
                .Where(d => d is { Error: not null })
                .Select(d => d!.Error)
                .FirstOrDefault();

            if (firstError is not null || downloads.Any(d => d is null))
            {
                DeleteStaged(downloads);
                return InstallResult.Fail(firstError ?? $"{projectId}: загрузка файлов прервана");
            }

            foreach (var download in downloads)
                stagedFiles.Add((download!.Item, download.TemporaryPath!, download.TargetPath!));

            foreach (var staged in stagedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(staged.TemporaryPath, staged.TargetPath, overwrite: true);

                _logger.LogInformation("Файл «{Title}» записан: {Path}", staged.Item.Title, new FileInfo(staged.TargetPath).FullName);

                var dependencyOf = string.Equals(staged.Item.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : rootTitle;

                // One entry per file name and per project inside the folder: a reinstall replaces its entry.
                var replaced = registry
                    .Where(m => string.Equals(m.FileName, staged.Item.FileName, StringComparison.OrdinalIgnoreCase) ||
                                (!m.IsLocalFile && string.Equals(m.ProjectId, staged.Item.ProjectId, StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                registry.RemoveAll(m => replaced.Contains(m));

                // A new version usually ships under a new file name: without this the build would hold two
                // jars of one mod and Minecraft would fail on the duplicate.
                foreach (var old in replaced)
                {
                    if (string.Equals(old.FileName, staged.Item.FileName, StringComparison.OrdinalIgnoreCase) ||
                        !MatchesProjectType(old.ProjectType, staged.Item.ProjectType))
                    {
                        continue;
                    }

                    DeleteReplacedFile(old, staged.Item.Title, modpackDir);
                }

                // The library flag was resolved together with the title and icon during the plan phase:
                // no extra request per file is needed here.
                registry.Add(new InstalledMod(
                    staged.Item.ProjectId, staged.Item.VersionId, staged.Item.FileName, staged.Item.Title,
                    DateTimeOffset.UtcNow, staged.Item.IconUrl, staged.Item.ProjectType, dependencyOf, Sha1: staged.Item.Sha1,
                    FileSize: new FileInfo(staged.TargetPath).Length,
                    IsLibrary: staged.Item.IsLibrary));
                installedTitles.Add(staged.Item.Title);
            }

            await WriteRegistryAsync(modpackDir, registry, cancellationToken).ConfigureAwait(false);
            progress?.Report(new InstallProgress(toInstall.Count, toInstall.Count, string.Empty));

            // Skipped = dependencies that were already in the folder. The root is never reported as skipped here:
            // without force it is only reached after the "already installed" checks said it is absent.
            return new InstallResult(true, null, installedTitles, skippedDependencies.Select(p => p.Title).ToList());
        }
        catch (OperationCanceledException)
        {
            // Only staging leftovers are removed: a file that already replaced its old version must stay,
            // deleting it here would lose both the old and the new copy.
            foreach (var staged in stagedFiles)
                TryDelete(staged.TemporaryPath);
            throw;
        }
        catch (Exception ex)
        {
            foreach (var staged in stagedFiles)
                TryDelete(staged.TemporaryPath);
            _logger.LogWarning(ex, "Mod installation commit failed for {ProjectId}", projectId);
            return InstallResult.Fail($"Не удалось сохранить файлы мода: {ex.Message}");
        }
    }

    /// <summary>
    /// "This mod is already installed" when the planned root file's bytes already sit in the target folder,
    /// whether the registry knows the project under the same name or not (a renamed copy, a local file
    /// added by the scan). Compares SHA-1, so a different version of the same project is installed normally.
    /// Only the root project is judged: a dependency found by the same hash must not refuse the install.
    /// </summary>
    private async Task<InstallResult?> FindPresentCopies(
        PlannedMod root,
        IReadOnlyList<InstalledMod> presentEntries,
        string modpackDir,
        CancellationToken cancellationToken)
    {
        if (root.Sha1 is not { Length: > 0 } sha1)
            return null;

        var tracked = presentEntries.FirstOrDefault(m =>
            string.Equals(m.FileName, root.FileName, StringComparison.OrdinalIgnoreCase) ||
            (m.HasSha1 && string.Equals(m.Sha1, sha1, StringComparison.OrdinalIgnoreCase)));
        if (tracked is null)
            return null;

        // Absolute and normalized: the compared file is always <modpackDir>/<folder>/<file> of THIS build.
        var path = GetEntryPath(tracked, modpackDir);
        if (!File.Exists(path))
            return null;

        try
        {
            var onDisk = await ComputeSha1Async(path, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(onDisk, sha1, StringComparison.OrdinalIgnoreCase))
                return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        _logger.LogInformation(
            "Установка «{Title}» не требуется: тот же файл уже лежит в сборке по пути {Path} (проверено: {Checked})",
            tracked.Title, path, new FileInfo(path).FullName);
        return new InstallResult(true, null, Array.Empty<string>(), new[] { tracked.Title });
    }

    /// <summary>
    /// "This project is already installed" when the registry lists the root project id in the same folder
    /// (a file dropped into <c>mods/</c> and recognized by the scan, whatever its name). Comparing root project
    /// ids keeps a renamed copy and a different published file of the same project out of the folder, while a
    /// dependency of the root is never mistaken for it. An entry whose file was deleted on purpose is not
    /// occupied this way.
    /// </summary>
    private InstallResult? FindInstalledProject(
        PlannedMod root,
        IReadOnlyList<InstalledMod> presentEntries,
        string modpackDir,
        string projectType)
    {
        var tracked = presentEntries.FirstOrDefault(m =>
            !m.IsLocalFile &&
            string.Equals(m.ProjectId, root.ProjectId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(
                string.IsNullOrWhiteSpace(m.ProjectType) ? ModrinthProjectTypes.Mod : m.ProjectType,
                projectType,
                StringComparison.OrdinalIgnoreCase));
        if (tracked is null)
            return null;

        // The refusal a user sees as «файл уже находится в сборке» is always logged with the exact path.
        _logger.LogInformation(
            "«{Title}» ({ProjectId}) уже установлен в сборку {Folder}: файл на месте по пути {Path}, скачивание не нужно",
            tracked.Title, tracked.ProjectId, new DirectoryInfo(modpackDir).FullName, GetEntryPath(tracked, modpackDir));
        return new InstallResult(true, null, Array.Empty<string>(), new[] { tracked.Title });
    }

    /// <summary>
    /// True when a planned dependency already lies in the folder: same file name, same project id or the very
    /// same bytes (always with the file really present in this build). Used for dependencies only; the root is
    /// judged by <see cref="FindPresentCopies"/> and <see cref="FindInstalledProject"/>.
    /// </summary>
    private static bool IsPlannedItemPresent(PlannedMod item, IReadOnlyList<InstalledMod> presentEntries)
        => presentEntries.Any(m =>
            string.Equals(m.FileName, item.FileName, StringComparison.OrdinalIgnoreCase) ||
            (!m.IsLocalFile && string.Equals(m.ProjectId, item.ProjectId, StringComparison.OrdinalIgnoreCase)) ||
            (m.HasSha1 && item.Sha1 is { Length: > 0 } &&
             string.Equals(m.Sha1, item.Sha1, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Deletes the mod file and its registry entry. Returns an error message or null.</summary>
    /// <remarks>
    /// Entries are keyed by project id, but the same project can sit in <c>mods/</c> and <c>shaderpacks/</c>:
    /// pass the type when both exist, otherwise the first match wins.
    /// </remarks>
    public Task<string?> UninstallModAsync(string projectId, string modpackDir, string? projectType = null, CancellationToken cancellationToken = default)
        => WithRegistryGateAsync(
            modpackDir,
            () => UninstallModCoreAsync(projectId, modpackDir, projectType, cancellationToken),
            cancellationToken);

    private async Task<string?> UninstallModCoreAsync(string projectId, string modpackDir, string? projectType, CancellationToken cancellationToken)
    {
        var registry = (await ReadRegistryAsync(modpackDir, cancellationToken).ConfigureAwait(false)).ToList();
        var entry = registry.FirstOrDefault(m =>
            string.Equals(m.ProjectId, projectId, StringComparison.OrdinalIgnoreCase) &&
            (projectType is null || string.Equals(m.ProjectType, projectType, StringComparison.OrdinalIgnoreCase)));
        if (entry is null)
            return "Мод не найден в реестре установленных";

        try
        {
            var file = GetEntryPath(entry, modpackDir);
            if (!IsPathInside(GetContentDirectory(modpackDir, entry.ProjectType), file))
                return "Файл мода лежит вне папки сборки";

            if (File.Exists(file))
                File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Не удалось удалить файл мода: {ex.Message}";
        }

        registry.Remove(entry);
        await WriteRegistryAsync(modpackDir, registry, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> ResolveAsync(
        string projectId,
        string projectType,
        ModpackContext context,
        List<PlannedMod> plan,
        HashSet<string> visited,
        IProgress<InstallProgress>? progress,
        string status,
        int depth,
        CancellationToken cancellationToken)
    {
        if (!visited.Add(projectId))
            return null;

        if (depth > MaxDependencyDepth)
            return $"слишком глубокая цепочка зависимостей у {projectId}";

        progress?.Report(new InstallProgress(plan.Count, plan.Count + 1, status));

        var versions = await _client
            .GetProjectVersionsAsync(projectId, context.McVersion, context.Loader, cancellationToken)
            .ConfigureAwait(false);

        // The client retries without the loader facet (resource packs and shaders do not carry one). For a mod
        // that fallback can return a Forge file for a Fabric build, so the loader is re-checked here.
        if (string.Equals(projectType, ModrinthProjectTypes.Mod, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(context.Loader) &&
            !string.Equals(context.Loader, "vanilla", StringComparison.OrdinalIgnoreCase))
        {
            versions = versions
                .Where(v => v.Loaders.Count == 0 ||
                            v.Loaders.Contains(context.Loader, StringComparer.OrdinalIgnoreCase))
                .ToList();
        }

        var version = versions.FirstOrDefault();
        if (version is null)
        {
            // Shaders and resource packs are not tied to Forge/Fabric, so the loader must not be blamed for them.
            return projectType == ModrinthProjectTypes.Mod
                ? $"для {projectId} нет версии под Minecraft {context.McVersion} и загрузчик {context.Loader}"
                : $"для {projectId} нет версии под Minecraft {context.McVersion}";
        }

        var file = version.Files.FirstOrDefault(f => f.Primary) ?? version.Files.FirstOrDefault();
        if (file is null)
            return $"{projectId}: версия {version.VersionNumber} не содержит файлов";

        var project = await GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
        var title = project?.Title ?? version.Name;

        plan.Add(new PlannedMod(
            projectId,
            version.Id,
            Path.GetFileName(file.FileName),
            file.Url,
            file.Hashes.Sha512 ?? file.Hashes.Sha1,
            file.Hashes.Sha512 is not null ? "sha512" : file.Hashes.Sha1 is not null ? "sha1" : null,
            title,
            project?.IconUrl,
            projectType,
            file.Hashes.Sha1,
            IsLibraryProject(project)));

        // Resource packs and shaders rarely declare dependencies; when they do, the same rules apply.
        foreach (var dependency in version.Dependencies.Where(d => d.IsRequired))
        {
            if (!string.IsNullOrWhiteSpace(dependency.ProjectId))
            {
                var error = await ResolveAsync(dependency.ProjectId, ModrinthProjectTypes.Mod, context, plan, visited, progress, $"Зависимость {dependency.ProjectId}", depth + 1, cancellationToken)
                    .ConfigureAwait(false);
                if (error is not null)
                    return error;
            }
            else if (!string.IsNullOrWhiteSpace(dependency.VersionId))
            {
                var error = await ResolveExactVersionAsync(dependency.VersionId, context, plan, visited, cancellationToken).ConfigureAwait(false);
                if (error is not null)
                    return error;
            }
        }

        return null;
    }

    private async Task<string?> ResolveExactVersionAsync(
        string versionId,
        ModpackContext context,
        List<PlannedMod> plan,
        HashSet<string> visited,
        CancellationToken cancellationToken,
        string projectType = ModrinthProjectTypes.Mod,
        string? expectedProjectId = null)
    {
        var version = await _client.GetVersionAsync(versionId, cancellationToken).ConfigureAwait(false);
        if (version is null)
            return $"зависимость {versionId} не найдена на Modrinth";

        // A pinned version must belong to the project the caller asked for: a stale update card must never
        // install a different mod into the build.
        if (expectedProjectId is not null &&
            !string.Equals(version.ProjectId, expectedProjectId, StringComparison.OrdinalIgnoreCase))
        {
            return $"версия {versionId} принадлежит другому проекту, обновление отменено";
        }

        if (!visited.Add(version.ProjectId))
            return null;

        var compatible = version.GameVersions.Count == 0 ||
                         version.GameVersions.Contains(context.McVersion, StringComparer.OrdinalIgnoreCase);
        if (!compatible)
            return $"{version.Name} не поддерживает Minecraft {context.McVersion}";

        // A pinned version must belong to the build's loader too: game_versions alone would let a Forge file
        // land in a Fabric build when the user picks it by hand.
        if (string.Equals(projectType, ModrinthProjectTypes.Mod, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(context.Loader, "vanilla", StringComparison.OrdinalIgnoreCase) &&
            version.Loaders.Count > 0 &&
            !version.Loaders.Contains(context.Loader, StringComparer.OrdinalIgnoreCase))
        {
            return $"{version.Name} не поддерживает загрузчик {context.Loader}";
        }

        var file = version.Files.FirstOrDefault(f => f.Primary) ?? version.Files.FirstOrDefault();
        if (file is null)
            return $"{version.Name}: версия не содержит файлов";

        var project = await GetProjectAsync(version.ProjectId, cancellationToken).ConfigureAwait(false);
        var title = project?.Title ?? version.Name;
        plan.Add(new PlannedMod(
            version.ProjectId,
            version.Id,
            Path.GetFileName(file.FileName),
            file.Url,
            file.Hashes.Sha512 ?? file.Hashes.Sha1,
            file.Hashes.Sha512 is not null ? "sha512" : file.Hashes.Sha1 is not null ? "sha1" : null,
            title,
            project?.IconUrl,
            projectType,
            file.Hashes.Sha1,
            IsLibraryProject(project)));

        foreach (var dependency in version.Dependencies.Where(d => d.IsRequired && !string.IsNullOrWhiteSpace(d.ProjectId)))
        {
            var error = await ResolveAsync(dependency.ProjectId!, ModrinthProjectTypes.Mod, context, plan, visited, null, "Зависимость", 1, cancellationToken)
                .ConfigureAwait(false);
            if (error is not null)
                return error;
        }

        return null;
    }

    /// <summary>Project details for the title and icon; a Modrinth hiccup must not fail the install.</summary>
    private async Task<ModrinthProject?> GetProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
        }
        catch (ModrinthException)
        {
            return null;
        }
    }

    /// <summary>Modrinth category that marks a project as a library (Fabric API, Cloth Config, Architectury).</summary>
    public static readonly string LibraryCategory = "library";

    /// <summary>
    /// True when the project is a library. The <c>library</c> category decides it, not the way the mod was
    /// pulled in: Sodium installed for Iris is an optimization mod, Fabric API installed by hand is a library.
    /// A 404 answer is not a library. Null (Modrinth unreachable) leaves the flag undecided for a later sync.
    /// </summary>
    public static bool? IsLibraryProject(ModrinthProject? project)
        => project is null
            ? null
            : (project.Categories ?? Array.Empty<string>()).Any(IsLibraryCategory);

    /// <summary>
    /// Re-checks every registry entry of a build against the disk right before the UI paints "installed".
    /// An entry whose file is gone is dropped and the registry is rewritten, so a mod deleted by hand goes back to
    /// the "Установить" button instead of keeping a badge and refusing a download.
    /// </summary>
    /// <returns>The registry as it is on disk after the check.</returns>
    public Task<IReadOnlyList<InstalledMod>> PrunePhantomEntriesAsync(
        string modpackDir,
        CancellationToken cancellationToken = default)
        => WithRegistryGateAsync(
            modpackDir,
            () => PrunePhantomEntriesCoreAsync(modpackDir, cancellationToken),
            cancellationToken);

    private async Task<IReadOnlyList<InstalledMod>> PrunePhantomEntriesCoreAsync(
        string modpackDir,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(modpackDir) || !Directory.Exists(modpackDir))
            return Array.Empty<InstalledMod>();

        List<InstalledMod> loaded;
        try
        {
            loaded = (await ReadRegistryAsync(modpackDir, cancellationToken).ConfigureAwait(false)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Cannot read the registry of {Folder}", modpackDir);
            return Array.Empty<InstalledMod>();
        }

        var (kept, removed) = DropPhantomEntries(loaded, modpackDir);
        if (removed == 0)
            return loaded;

        LogPhantoms(loaded, kept, modpackDir);

        try
        {
            await WriteRegistryAsync(modpackDir, kept, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Cannot write the pruned registry of {Folder}", modpackDir);
        }

        return kept;
    }

    /// <summary>True for the Modrinth <c>library</c> category, compared case-insensitively.</summary>
    public static bool IsLibraryCategory(string category)
        => string.Equals(category, LibraryCategory, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Fills <see cref="InstalledMod.IsLibrary"/> for entries that predate the flag, one <c>GET /project/{id}</c>
    /// per unknown project (bounded by <paramref name="maxLookups"/>). This is the migration of older
    /// registries: after it runs once, libraries and mods are listed correctly regardless of how they arrived.
    /// Only library flags change; files, titles and dates stay as they are. A Modrinth failure keeps the entry
    /// undecided instead of guessing, and writes nothing.
    /// </summary>
    public async Task<(IReadOnlyList<InstalledMod> Entries, int Updated)> RefreshLibraryFlagsAsync(
        string modpackDir,
        IReadOnlyList<InstalledMod> registry,
        int maxLookups = 40,
        CancellationToken cancellationToken = default)
    {
        var pending = registry
            .Where(m => m.NeedsLibraryLookup)
            .Select(m => m.ProjectId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, maxLookups))
            .ToList();

        if (pending.Count == 0)
            return (registry, 0);

        var flags = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        // One request per unknown project, five in flight: a registry of forty old entries is migrated in
        // a couple of seconds instead of ten seconds of fixed pauses.
        await BoundedWork.RunAsync<string, bool>(
            pending,
            MaxConcurrentRequests,
            async (projectId, token) =>
            {
                try
                {
                    var project = await _client.GetProjectAsync(projectId, token).ConfigureAwait(false);

                    // A 404 means the project is gone from Modrinth: it is not a library, and re-asking is wasted time.
                    var flag = project is null ? false : IsLibraryProject(project) ?? false;
                    flags[projectId] = flag;
                    return flag;
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                                           (ex is ModrinthException or HttpRequestException or TaskCanceledException))
                {
                    _logger.LogWarning(ex, "Cannot resolve the categories of {ProjectId} right now", projectId);
                    return false;
                }
            },
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (flags.Count == 0)
            return (registry, 0);

        var updated = new List<InstalledMod>(registry.Count);
        var changed = 0;

        foreach (var entry in registry)
        {
            if (entry.NeedsLibraryLookup && flags.TryGetValue(entry.ProjectId, out var isLibrary))
            {
                updated.Add(entry with { IsLibrary = isLibrary });
                changed++;
                continue;
            }

            updated.Add(entry);
        }

        if (changed > 0)
            _logger.LogInformation("Library flag resolved for {Count} entries in {Folder}", changed, modpackDir);

        return (updated, changed);
    }

    /// <summary>
    /// Reads the registry, resolves the library flags of entries written by older builds and writes the result
    /// back. Returns true when the registry changed. The whole read-modify-write runs under the folder gate.
    /// </summary>
    public Task<bool> MigrateLibraryFlagsAsync(
        string modpackDir,
        int maxLookups = 40,
        CancellationToken cancellationToken = default)
        => WithRegistryGateAsync(modpackDir, async () =>
        {
            var registry = (await ReadRegistryAsync(modpackDir, cancellationToken).ConfigureAwait(false)).ToList();
            if (!registry.Any(m => m.NeedsLibraryLookup))
                return false;

            var (synced, updated) = await RefreshLibraryFlagsAsync(modpackDir, registry, maxLookups, cancellationToken)
                .ConfigureAwait(false);
            if (updated == 0)
                return false;

            await WriteRegistryAsync(modpackDir, synced, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    /// <summary>Reads the registry, drops the phantom entries and resolves pending library flags in one go.</summary>
    public Task<IReadOnlyList<InstalledMod>> LoadSyncedRegistryAsync(
        string modpackDir,
        CancellationToken cancellationToken = default)
        => WithRegistryGateAsync(
            modpackDir,
            () => LoadSyncedRegistryCoreAsync(modpackDir, cancellationToken),
            cancellationToken);

    private async Task<IReadOnlyList<InstalledMod>> LoadSyncedRegistryCoreAsync(
        string modpackDir,
        CancellationToken cancellationToken)
    {
        var registry = (await ReadRegistryAsync(modpackDir, cancellationToken).ConfigureAwait(false)).ToList();
        var (kept, removed) = DropPhantomEntries(registry, modpackDir);
        if (removed > 0)
            LogPhantoms(registry, kept, modpackDir);

        var (synced, updated) = await RefreshLibraryFlagsAsync(modpackDir, kept, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (removed > 0 || updated > 0)
            await WriteRegistryAsync(modpackDir, synced, cancellationToken).ConfigureAwait(false);

        return synced;
    }

    /// <summary>
    /// Removes duplicates from a download plan: one entry per project id and one per target file (folder +
    /// name, case-insensitive). The dependency walk already visits a project once, but two projects can
    /// publish a file under the same name; planning is the only place where that can be caught before two
    /// workers race for the same path.
    /// </summary>
    private List<PlannedMod> DistinctDownloads(IEnumerable<PlannedMod> plan)
    {
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<PlannedMod>();

        foreach (var item in plan)
        {
            if (!projects.Add(item.ProjectId))
            {
                _logger.LogInformation("{ProjectId} is already scheduled, duplicate download skipped", item.ProjectId);
                continue;
            }

            if (!files.Add(ContentFolder(item.ProjectType) + "/" + item.FileName))
            {
                _logger.LogInformation("{File} is already scheduled, duplicate download skipped", item.FileName);
                continue;
            }

            result.Add(item);
        }

        return result;
    }

    /// <summary>Deletes every temporary file a failed or cancelled download run left behind.</summary>
    private static void DeleteStaged(IEnumerable<DownloadOutcome?> outcomes)
    {
        foreach (var outcome in outcomes)
        {
            if (outcome?.TemporaryPath is { Length: > 0 } temporary)
                TryDelete(temporary);
        }
    }

    /// <summary>One finished download attempt: the file to commit, or the error that stopped it.</summary>
    private sealed record DownloadOutcome(
        PlannedMod Item,
        string? Error,
        string? TemporaryPath,
        string? TargetPath);

    private async Task<(string? Error, string? TemporaryPath, string? TargetPath)> StageDownloadAsync(
        PlannedMod item,
        string modpackDir,
        CancellationToken cancellationToken,
        Action<long, long, double>? onProgress = null)
    {
        // Absolute, normalized target: the download lands in <modpackDir>/<mods|resourcepacks|shaderpacks>/, never
        // in a folder that merely shares the file name (another build, the linked game directory).
        var target = new FileInfo(Path.Combine(GetContentDirectory(modpackDir, item.ProjectType), item.FileName)).FullName;
        var tmp = target + ".download-" + Guid.NewGuid().ToString("N");

        _logger.LogInformation("Скачивание «{Title}» {Url} → {Path}", item.Title, item.Url, target);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            using var response = await _httpClient
                .GetAsync(item.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return ($"{item.Title}: сервер вернул {(int)response.StatusCode}", null, null);

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var file = File.Create(tmp))
            {
                await CopyWithProgressAsync(
                        source, file, response.Content.Headers.ContentLength ?? 0, onProgress, cancellationToken)
                    .ConfigureAwait(false);
            }

            // An empty published hash (placeholder file) cannot be verified: the download is accepted as is.
            // A non-empty hash is the guard against a hijacked mirror or a truncated download.
            if (!string.IsNullOrWhiteSpace(item.Hash) && !string.IsNullOrWhiteSpace(item.HashAlgorithm))
            {
                var actual = await ComputeHashAsync(tmp, item.HashAlgorithm!, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actual, item.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(tmp);
                    return ($"{item.Title}: хеш файла не совпал", null, null);
                }
            }

            return (null, tmp, target);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Mod download failed for {Url}", item.Url);
            TryDelete(tmp);
            return ($"{item.Title}: {ex.Message}", null, null);
        }
        catch (OperationCanceledException)
        {
            TryDelete(tmp);
            throw;
        }
    }

    /// <summary>
    /// Streams one file while reporting bytes and speed. A read that produces nothing for
    /// <see cref="StallTimeoutSeconds"/> is treated as a dead CDN connection instead of an endless download.
    /// </summary>
    private static async Task CopyWithProgressAsync(
        Stream source,
        Stream target,
        long expectedBytes,
        Action<long, long, double>? onProgress,
        CancellationToken cancellationToken)
    {
        const int bufferSize = 128 * 1024;
        var buffer = new byte[bufferSize];

        long received = 0;
        long windowBytes = 0;
        var window = System.Diagnostics.Stopwatch.StartNew();
        var total = System.Diagnostics.Stopwatch.StartNew();

        while (true)
        {
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readTimeout.CancelAfter(TimeSpan.FromSeconds(StallTimeoutSeconds));

            int read;
            try
            {
                read = await source.ReadAsync(buffer, readTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException(
                    $"сервер не отдаёт данные дольше {StallTimeoutSeconds} с");
            }

            if (read == 0)
                break;

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            received += read;
            windowBytes += read;

            if (window.ElapsedMilliseconds >= 200 || received == expectedBytes)
            {
                var seconds = Math.Max(0.001, window.Elapsed.TotalSeconds);
                onProgress?.Invoke(received, expectedBytes, windowBytes / seconds);
                windowBytes = 0;
                window.Restart();
            }
        }

        // The whole file is on disk: report the final state so the bar lands on 100% for this file.
        var average = total.Elapsed.TotalSeconds > 0 ? received / total.Elapsed.TotalSeconds : 0;
        onProgress?.Invoke(received, expectedBytes > 0 ? expectedBytes : received, average);
    }

    /// <summary>
    /// Deletes the file of a registry entry that a new version replaced under another name. Only paths inside
    /// the content folder of <em>this</em> build are touched: a stale entry of another folder (or another content
    /// type) is never deleted from here.
    /// </summary>
    private void DeleteReplacedFile(InstalledMod entry, string title, string modpackDir)
    {
        var path = GetEntryPath(entry, modpackDir);
        var contentRoot = GetContentDirectory(modpackDir, entry.ProjectType);
        var rootWithSeparator = contentRoot.EndsWith(Path.DirectorySeparatorChar)
            ? contentRoot
            : contentRoot + Path.DirectorySeparatorChar;

        if (!path.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Старый файл «{Title}» не удалён: {Path} лежит вне папки {Folder}", title, path, contentRoot);
            return;
        }

        try
        {
            if (!File.Exists(path))
                return;

            File.Delete(path);
            _logger.LogInformation("Старый файл «{Title}» удалён после обновления: {Path}", title, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The game keeps the old jar locked while it runs; the new file is already in place.
            _logger.LogWarning(ex, "Не удалось удалить старый файл «{Title}»: {Path}", title, path);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<string> ComputeHashAsync(string path, string algorithm, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);

        byte[] hash = algorithm.ToLowerInvariant() switch
        {
            "sha512" => await SHA512.HashDataAsync(stream, cancellationToken).ConfigureAwait(false),
            _ => await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)
        };

        return Convert.ToHexString(hash);
    }

    private sealed record PlannedMod(
        string ProjectId,
        string VersionId,
        string FileName,
        string Url,
        string? Hash,
        string? HashAlgorithm,
        string Title,
        string? IconUrl,
        string ProjectType,
        string? Sha1,
        bool? IsLibrary);
}
