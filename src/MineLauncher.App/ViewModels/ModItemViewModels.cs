using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MineLauncher.App.Services;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Modrinth;

namespace MineLauncher.App.ViewModels;

/// <summary>A non-selectable section header inside the virtualized installed-content list.</summary>
public sealed record InstalledSectionHeader(string Title, string Hint);

/// <summary>A search result card of the "Mods" screen.</summary>
public partial class ModCardViewModel : ObservableObject
{
    private static readonly HttpClient Images = ImageLoader.CreateClient();
    private readonly ModrinthSearchHit _hit;

    public ModCardViewModel(ModrinthSearchHit hit)
    {
        _hit = hit;
        // Bitmaps are not lazily resolved from async bindings in Avalonia 11; the card loads its own icon.
        _ = LoadIconAsync();
    }

    public string ProjectId => _hit.ProjectId;

    /// <summary>Modrinth <c>project_type</c> of the hit; kept so the installer writes to the right folder.</summary>
    public string ProjectType => string.IsNullOrWhiteSpace(_hit.ProjectType)
        ? ModrinthProjectTypes.Mod
        : _hit.ProjectType;

    /// <summary>
    /// Type of the catalog tab the card was found on. A project can be tagged as several types (a pack that is
    /// both a resource pack and a shader): the open tab is where the user expects the file to land.
    /// </summary>
    public string ProjectTypeHint { get; init; } = ModrinthProjectTypes.Mod;

    public string Title => string.IsNullOrWhiteSpace(_hit.Title) ? _hit.Slug ?? _hit.ProjectId : _hit.Title;

    public string Description => _hit.Description;

    public string? IconUrl => _hit.IconUrl;

    /// <summary>Newest version id (from the search hit); the name of its file identifies the project on disk.</summary>
    public string? LatestVersionId => _hit.LatestVersion;

    public string Downloads => FormatDownloads(_hit.Downloads);

    public bool HasIcon => !string.IsNullOrWhiteSpace(_hit.IconUrl);

    /// <summary>Icon bitmap; null while loading or when the project has none (the card shows a placeholder).</summary>
    [ObservableProperty]
    private Bitmap? _icon;

    private async Task LoadIconAsync()
    {
        var bitmap = await ImageLoader.GetOrLoadAsync(_hit.IconUrl, Images).ConfigureAwait(true);
        if (bitmap is not null)
            Icon = bitmap;
    }

    [ObservableProperty]
    private bool _isInstalled;

    /// <summary>The project's file is already in the folder (added by hand or by the scan), so it needs no download.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInstalledOrLocal))]
    private bool _isLocal;

    /// <summary>"Установлен" badge for launcher installs and for files found on disk alike.</summary>
    public bool IsInstalledOrLocal => IsInstalled || IsLocal;

    /// <summary>
    /// An installed card offers "Переустановить" (Modrinth has a newer file, the jar got corrupted, the user just
    /// wants it fresh). A file the scan found on disk with no known project can only be removed, not reinstalled.
    /// </summary>
    public bool CanReinstall => IsInstalled;

    /// <summary>"Переустановить" for an installed card, "Установить" otherwise.</summary>
    public string InstallButtonLabel => IsInstalled ? "Переустановить" : "Установить";

    partial void OnIsInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(CanReinstall));
        OnPropertyChanged(nameof(InstallButtonLabel));
    }

    public static string FormatDownloads(long downloads) => downloads switch
    {
        >= 100_000_000 => $"{downloads / 1_000_000d:0}M загрузок",
        >= 1_000_000 => $"{downloads / 1_000_000d:0.0}M загрузок",
        >= 1_000 => $"{downloads / 1_000d:0.#}K загрузок",
        _ => $"{downloads} загрузок"
    };
}

/// <summary>A sort mode offered by the search screen; <see cref="Index"/> is the Modrinth <c>index</c> value.</summary>
public sealed record ModSortOption(string Label, string Index)
{
    public static IReadOnlyList<ModSortOption> All { get; } = new[]
    {
        new ModSortOption("Релевантность", "relevance"),
        new ModSortOption("Скачивания", "downloads"),
        new ModSortOption("Обновлённые", "updated"),
        new ModSortOption("Новые", "newest")
    };

    public override string ToString() => Label;
}

/// <summary>
/// One catalog feed: the Modrinth project type, the tab label and the folder inside a modpack
/// where its files are installed. Bound two-way to a radio button, so it is observable.
/// </summary>
public partial class CatalogTypeOption : ObservableObject
{
    public CatalogTypeOption(string label, string projectType, string folderName, string searchWatermark, string labelGenitive, string labelAccusative)
    {
        Label = label;
        ProjectType = projectType;
        FolderName = folderName;
        SearchWatermark = searchWatermark;
        LabelGenitive = labelGenitive;
        LabelAccusative = labelAccusative;
    }

    public string Label { get; }

    public string ProjectType { get; }

    public string FolderName { get; }

    public string SearchWatermark { get; }

    /// <summary>"моды" / "ресурспаки" / "шейдеры": "Шейдеры не установлены".</summary>
    public string LabelGenitive { get; }

    /// <summary>"моды" / "ресурспаки" / "шейдеры": "Найдите шейдеры в каталоге слева".</summary>
    public string LabelAccusative { get; }

    /// <summary>Set by the radio button; the catalog view model listens and switches the feed.</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>Fresh instances per catalog: the selection flag must not leak between view models.</summary>
    public static IReadOnlyList<CatalogTypeOption> CreateAll() => new[]
    {
        new CatalogTypeOption("Моды", ModrinthProjectTypes.Mod, "mods", "Поиск модов на Modrinth, например sodium", "Моды", "моды"),
        new CatalogTypeOption("Ресурспаки", ModrinthProjectTypes.ResourcePack, "resourcepacks", "Поиск ресурспаков, например Stay True", "Ресурспаки", "ресурспаки"),
        new CatalogTypeOption("Шейдеры", ModrinthProjectTypes.Shader, "shaderpacks", "Поиск шейдеров, например Complementary", "Шейдеры", "шейдеры")
    };

    public override string ToString() => Label;
}

/// <summary>A mod already present in the selected modpack (registry entry + file existence).</summary>
public partial class InstalledModViewModel : ObservableObject
{
    private static readonly HttpClient Images = ImageLoader.CreateClient();

    public InstalledModViewModel(InstalledMod mod, bool fileExists)
    {
        Mod = mod;
        FileExists = fileExists;
        _ = LoadIconAsync();
    }

    public InstalledMod Mod { get; }

    [ObservableProperty]
    private Bitmap? _icon;

    private async Task LoadIconAsync()
    {
        var bitmap = await ImageLoader.GetOrLoadAsync(Mod.IconUrl, Images).ConfigureAwait(true);
        if (bitmap is not null)
            Icon = bitmap;
    }

    public string ProjectId => Mod.ProjectId;

    public string ProjectType => string.IsNullOrWhiteSpace(Mod.ProjectType) ? ModrinthProjectTypes.Mod : Mod.ProjectType;

    public string Title => string.IsNullOrWhiteSpace(Mod.Title) ? Mod.FileName : Mod.Title;

    /// <summary>
    /// True when the project is a library by its Modrinth category (<c>library</c>), no matter whether the user
    /// installed it or another mod required it. A local file is never a library.
    /// </summary>
    public bool IsLibrary => Mod.Library;

    /// <summary>A file copied into the folder by hand that Modrinth does not know.</summary>
    public bool IsLocal => Mod.IsLocalFile;

    /// <summary>Grey badge of a file that is not from Modrinth: it has no updates and no project page.</summary>
    public string LocalLabel => "Локальный";

    /// <summary>Tooltip of the badge: why the file is listed without a Modrinth project.</summary>
    public string LocalHint => "Файл не найден на Modrinth: обновления и информация о проекте недоступны";

    /// <summary>
    /// Only Modrinth projects have a details page; a local file has nothing to open. A project found by a scan
    /// (a file dropped into the folder and recognized by hash) is a regular installed mod: it links like one.
    /// </summary>
    public bool IsLinkable => !IsLocal
                              && !string.IsNullOrWhiteSpace(Mod.ProjectId)
                              && !Mod.ProjectId.StartsWith("local:", StringComparison.OrdinalIgnoreCase);

    public string KindLabel => IsLocal ? $"Локальный {TypeLabel}" : TypeLabel;

    /// <summary>
    /// A project recognized on Modrinth while scanning is an ordinary install; only a file Modrinth does not
    /// know is labelled as added by the scan.
    /// </summary>
    public string InstalledLabel => IsLocal
        ? $"Добавлен при сканировании {Mod.InstalledAt.ToLocalTime():dd.MM.yyyy HH:mm}"
        : $"Установлен {Mod.InstalledAt.ToLocalTime():dd.MM.yyyy HH:mm}";

    public string TypeLabel => ProjectType switch
    {
        ModrinthProjectTypes.ResourcePack => "ресурспак",
        ModrinthProjectTypes.Shader => "шейдер",
        _ => "мод"
    };

    /// <summary>"Библиотека для Iris" when a mod pulled it in, "Установлена вручную" when it was installed directly.</summary>
    public string DependencyLabel => Mod.DependencyOf is { Length: > 0 } required
        ? $"Библиотека для {required}"
        : "Установлена вручную";

    public string FileName => Mod.FileName;

    /// <summary>Date line: "Установлен" for Modrinth content, "Добавлен при сканировании" for local files.</summary>
    public string InstalledAt => InstalledLabel;

    public bool FileExists { get; }

    public string FileState => FileExists ? string.Empty : "Файл отсутствует";

    /// <summary>Set by "Проверить обновления" when Modrinth has a newer version of this project.</summary>
    [ObservableProperty]
    private bool _hasUpdate;

    /// <summary>Text of the update badge, e.g. "Доступно обновление: 1.2.3".</summary>
    [ObservableProperty]
    private string _updateLabel = string.Empty;
}
