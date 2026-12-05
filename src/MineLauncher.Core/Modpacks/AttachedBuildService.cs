using System.Text.Json;

namespace MineLauncher.Core.Modpacks;

/// <summary>
/// Подключает существующую папку как сборку, ничего не копируя: в корне сборок создаётся только папка-держатель
/// с манифестом, а версия, моды и миры остаются в исходной папке.
/// <para>
/// Подходит папка сборки MineLauncher (с <c>.minelauncher-modpack.json</c>) или готовый инстанс с ровно одной
/// папкой <c>versions/&lt;версия&gt;</c>. Удаление такой сборки только отвязывает её: файлы пользователя
/// не трогаются.
/// </para>
/// </summary>
public sealed class AttachedBuildService
{
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// Создаёт папку-держатель и пишет в неё манифест. Null — папку подключить нельзя (нет версии, нет манифеста).
    /// </summary>
    public async Task<ModpackManifest?> AttachAsync(
        string modpacksRoot,
        string folderPath,
        CancellationToken cancellationToken = default)
    {
        var full = Path.GetFullPath(folderPath);
        if (!Directory.Exists(full) || IsInside(modpacksRoot, full))
            return null;

        var manifest = TryCreateManifest(full, UniqueFolderName(modpacksRoot, full));
        if (manifest is null)
            return null;

        await ModpackManifestJson
            .WriteAsync(Path.Combine(modpacksRoot, manifest.FolderName), manifest, cancellationToken)
            .ConfigureAwait(false);
        return manifest;
    }

    /// <summary>
    /// Строит манифест по содержимому папки, не записывая его. Null — в папке нет ни готового манифеста,
    /// ни одной версии в <c>versions/</c>.
    /// </summary>
    public static ModpackManifest? TryCreateManifest(string folderPath, string folderName)
    {
        var full = Path.GetFullPath(folderPath);
        var displayName = new DirectoryInfo(full).Name;

        // Уже сборка MineLauncher: сохраняем её версию, загрузчик и имя, меняем только расположение.
        var existing = ModpackManifestJson.TryRead(full);
        if (existing is not null)
        {
            return existing with
            {
                FolderName = folderName,
                SourcePath = full,
                Source = full,
                ImportedAt = DateTimeOffset.UtcNow,
                Junction = false,
                CopyFallback = false,
                Type = ModpackTypes.Linked
            };
        }

        var versionsDir = Path.Combine(full, "versions");
        if (!Directory.Exists(versionsDir))
            return null;

        string[] versions;
        try
        {
            versions = Directory.GetDirectories(versionsDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (versions.Length != 1)
            return null;

        var versionId = Path.GetFileName(versions[0]);
        if (string.IsNullOrWhiteSpace(versionId))
            return null;

        var (mcVersion, loader) = ReadVersion(full, versionId);
        var name = string.IsNullOrWhiteSpace(displayName) ? versionId : displayName;

        return new ModpackManifest(
            name,
            full,
            versionId,
            mcVersion,
            loader,
            null,
            versionId,
            folderName,
            string.Empty,
            DateTimeOffset.UtcNow,
            Junction: false,
            CopyFallback: false,
            FilesOk: 0,
            FilesFailed: 0,
            Type: ModpackTypes.Linked,
            MaxRamMb: null,
            SourcePath: full);
    }

    /// <summary>True when <paramref name="path"/> lies inside <paramref name="root"/>.</summary>
    public static bool IsInside(string root, string path)
    {
        try
        {
            var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var pathFull = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return pathFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Minecraft-версия и загрузчик из JSON версии. Без <c>inheritsFrom</c> это обычная версия; загрузчик
    /// определяется по библиотекам, которые установщик лоадера добавил в JSON.
    /// </summary>
    private static (string McVersion, string Loader) ReadVersion(string folderPath, string versionId)
    {
        var jsonPath = Path.Combine(folderPath, "versions", versionId, versionId + ".json");
        if (!File.Exists(jsonPath))
            return (versionId, "vanilla");

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(jsonPath));
            var root = document.RootElement;

            var mcVersion = root.TryGetProperty("inheritsFrom", out var parent) &&
                            parent.GetString() is { Length: > 0 } parentName
                ? parentName
                : versionId;

            var libraries = root.TryGetProperty("libraries", out var libs) && libs.ValueKind == JsonValueKind.Array
                ? libs.GetRawText()
                : string.Empty;

            var loader =
                libraries.Contains("fabric-loader", StringComparison.OrdinalIgnoreCase) ? "fabric"
                : libraries.Contains("quilt-loader", StringComparison.OrdinalIgnoreCase) ? "quilt"
                : libraries.Contains("neoforge", StringComparison.OrdinalIgnoreCase) ? "neoforge"
                : libraries.Contains("forge", StringComparison.OrdinalIgnoreCase) ? "forge"
                : "vanilla";

            return (mcVersion, loader);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Битый JSON: имя версии всё равно известно из папки.
            return (versionId, "vanilla");
        }
    }

    private static string UniqueFolderName(string modpacksRoot, string sourcePath)
    {
        var baseName = Sanitize(new DirectoryInfo(sourcePath).Name);
        if (baseName.Length == 0)
            baseName = "build";

        var candidate = baseName;
        for (var index = 2; Directory.Exists(Path.Combine(modpacksRoot, candidate)); index++)
            candidate = $"{baseName}-{index}";

        return candidate;
    }

    private static string Sanitize(string name)
        => new string(name.Select(c => InvalidNameChars.Contains(c) ? '-' : c).ToArray()).Trim(' ', '.');
}
