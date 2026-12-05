using System.Globalization;
using System.IO.Compression;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MineLauncher.Core.Modpacks;

/// <summary>Одна сборка в корзине: её папка в trash и манифест.</summary>
public sealed record TrashedModpack(string TrashFolder, ModpackManifest Manifest, DateTimeOffset DeletedAt)
{
    public string Name => Manifest.Name;

    public string FolderName => Manifest.FolderName;
}

/// <summary>
/// Корзина сборок и резервные копии миров.
/// <para>
/// Удаление сборки — это перенос её папки в <c>%APPDATA%\.minelauncher\trash</c>: моды, конфиги и миры
/// остаются целы, восстановление — обратный перенос. Перед переносом локальная папка <c>saves/</c>
/// упаковывается в zip, поэтому даже очистка корзины не уносит мир без копии.
/// </para>
/// <para>
/// Общие папки (junction) не копируются и не упаковываются: их содержимое принадлежит корню игры и при
/// удалении сборки не страдает. Копия общего мира на каждую сборку была бы и лишним диском, и ложной страховкой.
/// </para>
/// </summary>
public sealed class ModpackTrashService
{
    private const int BackupsToKeep = 5;
    private const string SavesFolder = "saves";

    /// <summary>Timestamp prefix of a trash folder; also the moment the build was deleted.</summary>
    private const string TrashStampFormat = "yyyyMMdd-HHmmss";

    private readonly ILogger<ModpackTrashService> _logger;

    public ModpackTrashService(string? trashRoot = null, string? backupsRoot = null, ILogger<ModpackTrashService>? logger = null)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        TrashRoot = trashRoot ?? Path.Combine(appData, ".minelauncher", "trash");
        BackupsRoot = backupsRoot ?? Path.Combine(appData, "MineLauncher", "backups");
        _logger = logger ?? NullLogger<ModpackTrashService>.Instance;
    }

    public string TrashRoot { get; }

    public string BackupsRoot { get; }

    /// <summary>Сборки в корзине, новые сверху. Битый манифест пропускается, вся корзина из-за него не падает.</summary>
    public Task<IReadOnlyList<TrashedModpack>> ListAsync(CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<TrashedModpack>>(() =>
        {
            var result = new List<TrashedModpack>();
            if (!Directory.Exists(TrashRoot))
                return result;

            string[] folders;
            try
            {
                folders = Directory.GetDirectories(TrashRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Не удалось прочитать корзину {Root}", TrashRoot);
                return result;
            }

            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var manifest = ModpackManifestJson.TryRead(folder);
                    if (manifest is null)
                    {
                        _logger.LogWarning("В корзине пропущена папка без манифеста: {Folder}", folder);
                        continue;
                    }

                    result.Add(new TrashedModpack(folder, manifest, ReadDeletionTime(folder)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    _logger.LogWarning(ex, "В корзине пропущена папка {Folder}", folder);
                }
            }

            return result.OrderByDescending(entry => entry.DeletedAt).ToList();
        }, cancellationToken);

    /// <summary>
    /// Момент удаления — префикс имени папки корзины. Directory.Move сохраняет время создания исходной папки,
    /// поэтому GetCreationTimeUtc показывал дату создания сборки, а не удаления: список сортировался и подписывался
    /// неверно. Старые папки без распознаваемого префикса остаются на creation time.
    /// </summary>
    private static DateTimeOffset ReadDeletionTime(string trashFolder)
    {
        var name = Path.GetFileName(trashFolder);

        if (name.Length > TrashStampFormat.Length &&
            name[TrashStampFormat.Length] == '-' &&
            DateTime.TryParseExact(name[..TrashStampFormat.Length], TrashStampFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        }

        return new DateTimeOffset(Directory.GetCreationTimeUtc(trashFolder));
    }

    /// <summary>Упаковывает локальные миры и переносит папку сборки в корзину.</summary>
    public async Task<TrashedModpack> MoveToTrashAsync(
        string modpacksRoot,
        ModpackManifest manifest,
        CancellationToken cancellationToken = default)
    {
        var source = ModpackManifest.ResolveFolder(modpacksRoot, manifest.FolderName)
            ?? throw new InvalidOperationException("Некорректное имя папки сборки");
        if (!Directory.Exists(source))
            throw new DirectoryNotFoundException($"Папка сборки не найдена: {source}");

        await BackupWorldsAsync(source, manifest.Name, cancellationToken).ConfigureAwait(false);

        Directory.CreateDirectory(TrashRoot);
        var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        var basePath = Path.Combine(TrashRoot, $"{stamp}-{Sanitize(manifest.FolderName)}");
        var target = basePath;
        for (var index = 2; Directory.Exists(target); index++)
            target = $"{basePath}-{index}";

        SafeDirectoryMove.Move(source, target);
        _logger.LogInformation("Сборка «{Name}» перемещена в корзину: {Target}", manifest.Name, target);
        return new TrashedModpack(target, manifest, DateTimeOffset.Now);
    }

    /// <summary>Возвращает сборку на место. Занятое имя получает суффикс, манифест обновляется.</summary>
    public async Task<ModpackManifest> RestoreAsync(
        TrashedModpack entry,
        string modpacksRoot,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(entry.TrashFolder))
            throw new DirectoryNotFoundException($"Папка корзины не найдена: {entry.TrashFolder}");

        Directory.CreateDirectory(modpacksRoot);
        var manifest = entry.Manifest;
        var target = ModpackManifest.ResolveFolder(modpacksRoot, manifest.FolderName)
            ?? throw new InvalidOperationException("Некорректное имя папки сборки");

        if (Directory.Exists(target))
        {
            var baseName = manifest.FolderName + "-restored";
            target = Path.Combine(modpacksRoot, baseName);
            for (var index = 2; Directory.Exists(target); index++)
                target = Path.Combine(modpacksRoot, $"{baseName}-{index}");

            manifest = manifest with { FolderName = Path.GetFileName(target) };
        }

        SafeDirectoryMove.Move(entry.TrashFolder, target);
        if (manifest != entry.Manifest)
            await ModpackManifestJson.WriteAsync(target, manifest, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Сборка «{Name}» восстановлена в {Target}", manifest.Name, target);
        return manifest;
    }

    /// <summary>Удаляет папку корзины. Junction внутри удаляются как ссылки, их цели не трогаются.</summary>
    public Task DeletePermanentlyAsync(TrashedModpack entry, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(entry.TrashFolder))
                return;

            ModpackLinker.DeleteDirectoryTree(entry.TrashFolder);
            _logger.LogInformation("Сборка «{Name}» удалена из корзины навсегда", entry.Name);
        }, cancellationToken);

    /// <summary>Очищает корзину целиком (бэкапы миров остаются).</summary>
    public Task EmptyAsync(CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            if (!Directory.Exists(TrashRoot))
                return;

            foreach (var folder in Directory.GetDirectories(TrashRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    ModpackLinker.DeleteDirectoryTree(folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Не удалось удалить {Folder} из корзины", folder);
                }
            }
        }, cancellationToken);

    /// <summary>
    /// Zip локальной папки <c>saves/</c>. Общая (junction) папка пропускается: её данные не удаляются
    /// вместе со сборкой. Ошибка копии не блокирует удаление — она попадает в лог.
    /// </summary>
    private async Task BackupWorldsAsync(string buildDirectory, string name, CancellationToken cancellationToken)
    {
        var saves = Path.Combine(buildDirectory, SavesFolder);
        if (!Directory.Exists(saves) || ModpackLinker.IsDirectoryLink(saves))
            return;

        try
        {
            if (!Directory.EnumerateFiles(saves, "*", SearchOption.AllDirectories).Any())
                return;

            Directory.CreateDirectory(BackupsRoot);
            var prefix = Sanitize(name);
            var target = Path.Combine(BackupsRoot, $"{prefix}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip");

            await Task.Run(
                    () => ZipFile.CreateFromDirectory(saves, target, CompressionLevel.Fastest, includeBaseDirectory: true),
                    cancellationToken)
                .ConfigureAwait(false);

            PruneBackups(prefix);
            _logger.LogInformation("Миры сборки «{Name}» сохранены в {Path}", name, target);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogWarning(ex, "Не удалось сохранить бэкап миров сборки «{Name}»", name);
        }
    }

    private void PruneBackups(string prefix)
    {
        try
        {
            var old = Directory.EnumerateFiles(BackupsRoot, prefix + "-*.zip")
                .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                .Skip(BackupsToKeep)
                .ToList();

            foreach (var path in old)
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Не удалось почистить старые бэкапы {Prefix}", prefix);
        }
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "build" : cleaned;
    }
}
