using System.Text.Json;
using System.Text.Json.Serialization;

namespace MineLauncher.Core.Modpacks;

/// <summary>
/// Launcher-side description of an imported modpack, stored as
/// <c>{modpackFolder}/.minelauncher-modpack.json</c>. This file is the launcher's own format
/// (PascalCase, no snake_case), not the Modrinth one.
/// </summary>
/// <param name="Loader">"vanilla", "fabric" or "forge".</param>
/// <param name="LaunchVersionName">Precomputed CmlLib version id, never rebuilt on the fly.</param>
/// <param name="FolderName">
/// Folder of the build inside the modpacks root. This — not <paramref name="LaunchVersionName"/> — is the
/// identity of a build: two builds may launch the same CmlLib version (Vanilla 1.21 and Fabric 1.21)
/// as long as they live in different folders.
/// </param>
/// <param name="ImportedAt">UTC timestamp; displayed in local time by the UI.</param>
/// <param name="Junction">True when the shared folders are linked into the modpack folder.</param>
/// <param name="CopyFallback">True when linking failed and the folders were copied instead.</param>
/// <param name="Type">"imported" for a .mrpack, "custom" for a build created in the launcher.</param>
/// <param name="MaxRamMb">Per-build RAM override; null means "use the launcher setting".</param>
public sealed record ModpackManifest(
    string Name,
    string Source,
    string VersionId,
    string McVersion,
    string Loader,
    string? LoaderVersion,
    string LaunchVersionName,
    string FolderName,
    string OriginalFileName,
    DateTimeOffset ImportedAt,
    bool Junction,
    bool CopyFallback,
    int FilesOk,
    int FilesFailed,
    string Type = ModpackTypes.Imported,
    int? MaxRamMb = null,
    string? SourcePath = null,
    string? IconUrl = null)
{
    public const string ManifestFileName = ".minelauncher-modpack.json";

    /// <summary>
    /// Folders of the modpack that are shared with the main game directory. <c>saves</c> is shared as well:
    /// a world belongs to the player, not to a build, and a launcher switch must not hide or duplicate it.
    /// Resource packs and shaders are shared for the same reason: they are global content in Minecraft.
    /// </summary>
    public static IReadOnlyList<string> SharedFolders { get; } = new[]
    {
        "libraries", "versions", "assets", "saves", "resourcepacks", "shaderpacks"
    };

    public bool IsCustom => string.Equals(Type, ModpackTypes.Custom, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the build is a folder elsewhere on disk (attached, not imported). Such a build has only a
    /// manifest holder under the modpacks root; its files stay in <see cref="SourcePath"/> and are never moved
    /// or deleted by the launcher.
    /// </summary>
    public bool IsLinked => !string.IsNullOrWhiteSpace(SourcePath);

    /// <summary>
    /// The identity used by every lookup (selection, deletion, re-import check). The folder name is stable and
    /// unique per build, while <see cref="LaunchVersionName"/> is shared by every build on the same version+loader.
    /// </summary>
    public string BuildId => FolderName;

    /// <summary>
    /// Windows device names are refused as file/folder names: creating <c>versions/CON/CON.json</c> fails
    /// with a confusing error, and a hand-edited manifest must not be able to name one.
    /// </summary>
    private static bool IsReservedDeviceName(string value)
    {
        var stem = value.Split('.')[0];
        if (stem.Length == 0)
            return false;

        if (string.Equals(stem, "CON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stem, "PRN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stem, "AUX", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stem, "NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length != 4)
            return false;

        var prefix = stem[..3];
        var digit = stem[3];
        return digit is >= '1' and <= '9'
               && (string.Equals(prefix, "COM", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(prefix, "LPT", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A CmlLib version id is used as a path segment under <c>versions/</c>. A manifest is user data, so it must
    /// not be able to name a path outside that folder or a name Windows refuses.
    /// </summary>
    public static bool IsValidVersionName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 200)
            return false;

        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
            return false;

        if (value is "." or "..")
            return false;

        if (IsReservedDeviceName(value))
            return false;

        if (value.IndexOfAny(new[] { '\\', '/', ':' }) >= 0)
            return false;

        if (Path.IsPathRooted(value))
            return false;

        if (value[^1] is '.' or ' ')
            return false;

        return value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    /// <summary>
    /// True for a single folder name that can only ever point directly under the modpacks root: no separators,
    /// no drive or UNC prefix, no "." / ".." segments and no characters Windows refuses in a file name.
    /// A manifest is user data and can be hand-edited, so this decides whether it is trusted at all.
    /// </summary>
    public static bool IsValidFolderName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 200)
            return false;

        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
            return false;

        if (value is "." or "..")
            return false;

        if (IsReservedDeviceName(value))
            return false;

        if (value.IndexOfAny(new[] { '\\', '/', ':' }) >= 0)
            return false;

        if (Path.IsPathRooted(value))
            return false;

        // Windows silently strips a trailing dot or space, which would make the folder identity ambiguous.
        if (value[^1] is '.' or ' ')
            return false;

        return value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    /// <summary>
    /// Absolute folder of the build, or null when <paramref name="folderName"/> is not a plain child name.
    /// The resolved path is verified to be a direct child of <paramref name="modpacksRoot"/>, so a crafted
    /// manifest can never make deletion or a move leave the modpacks tree.
    /// </summary>
    public static string? ResolveFolder(string modpacksRoot, string? folderName)
    {
        if (!IsValidFolderName(folderName))
            return null;

        try
        {
            var root = Path.GetFullPath(modpacksRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(Path.Combine(root, folderName!));
            var parent = Path.GetDirectoryName(full)
                ?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            return string.Equals(parent, root, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}

/// <summary>Values of <see cref="ModpackManifest.Type"/>.</summary>
public static class ModpackTypes
{
    public const string Imported = "imported";

    public const string Custom = "custom";

    public const string Linked = "linked";
}

internal static class ModpackManifestJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static string GetPath(string modpackFolder) => Path.Combine(modpackFolder, ModpackManifest.ManifestFileName);

    /// <summary>
    /// Reads and validates a manifest; null when the file is missing, unparsable or incomplete.
    /// A read that collides with the atomic replace below is retried: a build that is being written at this
    /// very moment must not disappear from the list until the next restart.
    /// </summary>
    /// <param name="requireFolderNameMatch">
    /// True for a folder directly under the modpacks root: the manifest must name the folder it lives in, otherwise
    /// a hand-edited file in build A could claim to be build B and redirect deletion or a move.
    /// The trash and attached-build holders legitimately keep the original name in a differently named folder,
    /// so they read with the default (false).
    /// </param>
    public static ModpackManifest? TryRead(string modpackFolder, bool requireFolderNameMatch = false)
    {
        var path = GetPath(modpackFolder);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                    return null;

                // FileShare.Delete lets the writer replace the file while this reader holds it open.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
                var manifest = JsonSerializer.Deserialize<ModpackManifest>(stream, Options);

                if (manifest is null ||
                    string.IsNullOrWhiteSpace(manifest.VersionId) ||
                    string.IsNullOrWhiteSpace(manifest.LaunchVersionName))
                {
                    return null;
                }

                var actualFolderName = Path.GetFileName(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(modpackFolder)));

                // A build is identified by its folder. A manifest written without FolderName (older build, hand edit)
                // falls back to the folder it actually lives in instead of being dropped or shadowing another build.
                if (string.IsNullOrWhiteSpace(manifest.FolderName))
                    manifest = manifest with { FolderName = actualFolderName };

                // A hand-edited manifest must not be able to name a folder outside the modpacks root.
                if (!ModpackManifest.IsValidFolderName(manifest.FolderName))
                    return null;

                if (!ModpackManifest.IsValidVersionName(manifest.LaunchVersionName))
                    return null;

                // A manifest in the modpacks root must describe that very folder. Without this a file in build A
                // could name build B and make deletion or a move touch the wrong build.
                if (requireFolderNameMatch &&
                    !string.Equals(manifest.FolderName, actualFolderName, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return manifest;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 2)
                    return null;

                Thread.Sleep(20 * (attempt + 1));
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException
                                       or PathTooLongException or System.Security.SecurityException)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Atomic write: a uniquely named sibling .tmp is flushed to disk and moved over the manifest. A crash
    /// mid-write leaves the previous manifest intact, and two writers never share one temp file.
    /// </summary>
    public static async Task WriteAsync(string modpackFolder, ModpackManifest manifest, CancellationToken cancellationToken)
    {
        if (!ModpackManifest.IsValidFolderName(manifest.FolderName))
            throw new ArgumentException("Некорректное имя папки сборки", nameof(manifest));

        Directory.CreateDirectory(modpackFolder);

        var path = GetPath(modpackFolder);
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, manifest, Options, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            // A reader may hold the destination open for a moment; the replace is retried, never skipped.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, path, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < 4)
                {
                    await Task.Delay(20 * (attempt + 1), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: the manifest itself is either the old one or the new one.
            }
        }
    }
}
