using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Modrinth;

namespace MineLauncher.App.ViewModels;

/// <summary>
/// The catalog screen: Modrinth search narrowed to the selected modpack (its Minecraft version and loader)
/// across mods, resource packs and shaders, installing with required dependencies into the matching
/// folder of that modpack (<c>mods/</c>, <c>resourcepacks/</c>, <c>shaderpacks/</c>).
/// </summary>
public partial class ModsCatalogViewModel : ObservableObject
{
    private const string AllCategories = "Все категории";

    private const string DefaultStatus = "Выберите модпак, чтобы искать контент для него";

    private readonly ModrinthClient _client;
    private readonly ModInstaller _installer;
    private readonly CatalogSearchService _search;
    private readonly Dictionary<string, IReadOnlyList<string>> _categoriesByType = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Project id → newer version, filled by "Проверить обновления" and consumed by "Обновить всё".</summary>
    private readonly Dictionary<string, ModUpdate> _updates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Version id → file name on Modrinth; cached so a repeated scan never asks twice.</summary>
    private readonly ConcurrentDictionary<string, string> _versionFileNames = new();

    /// <summary>Upper bound of "which project is this file" lookups per scan: the list is browsable anyway.</summary>
    private const int MaxVersionNameLookups = 20;

    private CancellationTokenSource? _searchCts;

    /// <summary>False until the catalog section is opened: a build's folder is not scanned at launcher startup.</summary>
    private bool _activated;

    /// <summary>Builds whose library flags were migrated in this session (one bounded network pass each).</summary>
    private readonly HashSet<string> _migratedBuilds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Monotonic id of the newest search/section state. A slow answer of an older query must not repaint the
    /// list that a newer query (or another build) already owns.
    /// </summary>
    private int _searchGeneration;

    /// <summary>Per-tab filters: switching mods/resource packs/shaders restores the query, category and sort.</summary>
    private readonly Dictionary<string, CatalogFilterState> _filtersByType = new(StringComparer.OrdinalIgnoreCase);

    private CatalogTypeOption? _lastFilterType;

    /// <summary>True while a tab switch restores its saved filters, so restoring does not overwrite them.</summary>
    private bool _isRestoringFilters;

    private sealed record CatalogFilterState(string Query, string Category, ModSortOption Sort);

    public ModsCatalogViewModel(
        ModrinthClient client,
        ModInstaller installer)
    {
        _client = client;
        _installer = installer;
        _search = new CatalogSearchService(client);
        Categories.Add(AllCategories);
        SelectedCategory = AllCategories;

        // Each tab is a radio button bound two-way to IsSelected; the catalog reacts here.
        CatalogTypes = CatalogTypeOption.CreateAll();
        foreach (var type in CatalogTypes)
            type.PropertyChanged += OnCatalogTypePropertyChanged;

        _selectedType = CatalogTypes[0];
        _selectedType.IsSelected = true;
        _lastFilterType = _selectedType;
    }

    private void OnCatalogTypePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A radio button only reports "checked", so selecting is a one-way operation here:
        // unchecking the old type (false) must not move the selection back to it.
        if (e.PropertyName == nameof(CatalogTypeOption.IsSelected) && sender is CatalogTypeOption { IsSelected: true } type)
            SelectedType = type;
    }

    /// <summary>Absolute folder of the selected modpack; set by the main view model.</summary>
    public Func<ModpackManifest, string>? GetModpackFolder { get; set; }

    public ObservableCollection<ModCardViewModel> Results { get; } = new();

    /// <summary>
    /// Mods of the right column: everything Modrinth does not tag with the <c>library</c> category, plus local
    /// files. A mod that came in as a dependency of another one (Sodium for Iris) still belongs here.
    /// </summary>
    public ObservableCollection<InstalledModViewModel> InstalledDirect { get; } = new();

    /// <summary>
    /// Libraries of the right column: projects Modrinth tags with the <c>library</c> category (Fabric API,
    /// Cloth Config), whether the user installed them or another mod pulled them in.
    /// </summary>
    public ObservableCollection<InstalledModViewModel> InstalledDependencies { get; } = new();

    /// <summary>
    /// The installed lists narrowed to the open tab: mods, resource packs or shaders only.
    /// Both are rebuilt from the full lists, so nothing is ever lost when the tab changes.
    /// </summary>
    public ObservableCollection<InstalledModViewModel> VisibleInstalledDirect { get; } = new();

    /// <summary>Libraries of the open tab only; see <see cref="VisibleInstalledDirect"/>.</summary>
    public ObservableCollection<InstalledModViewModel> VisibleInstalledDependencies { get; } = new();

    /// <summary>Virtualized list of the right column: direct content, then a library header and its items.</summary>
    public ObservableCollection<object> VisibleInstalled { get; } = new();

    public ObservableCollection<string> Categories { get; } = new();

    /// <summary>Shown instead of the search form while no build is selected.</summary>
    public bool ShowNoBuildHint => !CanInstall;

    public IReadOnlyList<CatalogTypeOption> CatalogTypes { get; }

    /// <summary>Mods / resource packs / shaders; switching it reloads categories and results.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedProjectType))]
    [NotifyPropertyChangedFor(nameof(SearchWatermark))]
    [NotifyPropertyChangedFor(nameof(SelectedFolderName))]
    [NotifyPropertyChangedFor(nameof(ScanButtonLabel))]
    [NotifyPropertyChangedFor(nameof(ModpackLabel))]
    private CatalogTypeOption _selectedType;

    public string SelectedProjectType => SelectedType.ProjectType;

    public string SearchWatermark => SelectedType.SearchWatermark;

    /// <summary>"mods", "resourcepacks" or "shaderpacks" of the selected tab; shown on the folder button.</summary>
    public string SelectedFolderName => SelectedType.FolderName;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallModCommand))]
    [NotifyCanExecuteChangedFor(nameof(UninstallModCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateAllCommand))]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    [NotifyPropertyChangedFor(nameof(ShowNoBuildHint))]
    [NotifyPropertyChangedFor(nameof(ModpackLabel))]
    private ModpackManifest? _selectedModpack;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearQueryCommand))]
    [NotifyPropertyChangedFor(nameof(HasQuery))]
    private string _query = string.Empty;

    public bool HasQuery => !string.IsNullOrWhiteSpace(Query);

    private bool CanClearQuery() => HasQuery;

    /// <summary>Clears the box and returns the catalog to the unfiltered list of the open tab.</summary>
    [RelayCommand(CanExecute = nameof(CanClearQuery))]
    private void ClearQuery() => Query = string.Empty;

    /// <summary>
    /// Поиск по уже установленному: фильтрует правую колонку по названию и имени файла, каталог слева
    /// не трогает. Работает без сети и без повторного скана папки.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearInstalledQueryCommand))]
    [NotifyPropertyChangedFor(nameof(HasInstalledQuery))]
    private string _installedQuery = string.Empty;

    public bool HasInstalledQuery => !string.IsNullOrWhiteSpace(InstalledQuery);

    private bool CanClearInstalledQuery() => HasInstalledQuery;

    [RelayCommand(CanExecute = nameof(CanClearInstalledQuery))]
    private void ClearInstalledQuery() => InstalledQuery = string.Empty;

    partial void OnInstalledQueryChanged(string value) => ApplyInstalledFilter();

    [ObservableProperty]
    private string _selectedCategory = AllCategories;

    [ObservableProperty]
    private ModSortOption _selectedSort = ModSortOption.All[0];

    public IReadOnlyList<ModSortOption> SortOptions => ModSortOption.All;

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>True only while the first page of a catalog search is loading; drives the skeleton.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCatalogSkeleton))]
    [NotifyPropertyChangedFor(nameof(ShowCatalogEmpty))]
    private bool _isCatalogLoading;

    public bool ShowCatalogSkeleton => IsCatalogLoading && !HasResults;

    public bool ShowCatalogEmpty => !IsCatalogLoading && !HasResults;

    [ObservableProperty]
    private string _status = DefaultStatus;

    [ObservableProperty]
    private double _progress;

    // ---------- Updates ----------

    /// <summary>True when Modrinth reported at least one outdated project for the selected build.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateAllCommand))]
    private bool _hasUpdates;

    /// <summary>"Доступно обновление: 3" for the button row; empty when everything is up to date.</summary>
    [ObservableProperty]
    private string _updatesBadge = string.Empty;

    /// <summary>"Обновить всё (3)" for the button of the right column.</summary>
    [ObservableProperty]
    private string _updateAllLabel = "Обновить всё";

    /// <summary>Result line of the last check or update run.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdatesStatus))]
    private string _updatesStatus = string.Empty;

    public bool HasUpdatesStatus => !string.IsNullOrWhiteSpace(UpdatesStatus);

    /// <summary>"Обновить всё" is running: the button and the check are disabled meanwhile.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateModCommand))]
    private bool _isUpdating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCatalogSkeleton))]
    [NotifyPropertyChangedFor(nameof(ShowCatalogEmpty))]
    private bool _hasResults;

    [ObservableProperty]
    private int _totalHits;

    private bool _hasMoreResults;

    public bool HasMoreResults => _hasMoreResults;

    [ObservableProperty]
    private bool _hasInstalled;

    [ObservableProperty]
    private bool _hasInstalledDirect;

    [ObservableProperty]
    private bool _hasInstalledDependencies;

    /// <summary>"Моды"/"Ресурспаки"/"Шейдеры" in the genitive case, used by the empty state text.</summary>
    [ObservableProperty]
    private string _installedEmptyTitle = "Контент не установлен";

    /// <summary>Second line of the empty state: where to find the right tab's content.</summary>
    [ObservableProperty]
    private string _installedEmptyHint = "Найдите контент в каталоге слева";

    /// <summary>Title of the right column: follows the open tab.</summary>
    [ObservableProperty]
    private string _installedColumnTitle = "УСТАНОВЛЕНО В СБОРКУ";

    public bool CanInstall => SelectedModpack is not null;

    public string ModpackLabel => SelectedModpack is null
        ? "Модпак не выбран"
        : $"{SelectedModpack.McVersion} · {SelectedModpack.Loader} — установка в {SelectedType.FolderName}/ сборки";

    /// <summary>Called by the launch screen when the user picks another modpack.</summary>
    public void SetModpack(ModpackManifest? manifest)
    {
        var previous = SelectedModpack;
        if (manifest is not null && previous is not null &&
            string.Equals(previous.FolderName, manifest.FolderName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(previous.LaunchVersionName, manifest.LaunchVersionName, StringComparison.Ordinal))
        {
            // Тот же билд: каталог не стираем и скан не перезапускаем. Иначе каждый refresh списка модпаков
            // (а он идёт и в фоне) обнулял установленный список и заново читал папку.
            SelectedModpack = manifest;
            return;
        }

        SelectedModpack = manifest;
        Interlocked.Increment(ref _searchGeneration);
        Results.Clear();
        HasResults = false;
        TotalHits = 0;
        SetProperty(ref _hasMoreResults, false, nameof(HasMoreResults));
        InstalledDirect.Clear();
        InstalledDependencies.Clear();
        _updates.Clear();
        UpdatesStatus = string.Empty;
        RefreshUpdateState();
        UpdateInstalledFlags();
        ApplyInstalledFilter();

        if (manifest is null)
        {
            Status = DefaultStatus;
            return;
        }

        Status = $"Модпак «{manifest.Name}»: {ModpackLabel}";

        // Папка и сеть читаются только когда каталог уже открывали: запуск лаунчера не должен
        // сканировать сборку и ходить в Modrinth, пока игра ещё не запущена.
        if (_activated)
        {
            CategoriesLoadAsync().SafeFireAndForget(ex => Status = ex.Message);
            LoadInstalledWithScanAsync(CancellationToken.None).SafeFireAndForget(ex => Status = ex.Message);
        }
    }

    /// <summary>
    /// Called when the catalog section is opened. Until then no folder scan and no Modrinth request runs,
    /// so startup does not fight the game for disk and CPU.
    /// </summary>
    public void Activate()
    {
        if (_activated)
            return;

        _activated = true;
        if (SelectedModpack is null)
            return;

        CategoriesLoadAsync().SafeFireAndForget(ex => Status = ex.Message);
        LoadInstalledWithScanAsync(CancellationToken.None).SafeFireAndForget(ex => Status = ex.Message);
    }

    /// <summary>
    /// Reads the registry and then scans the open tab's folder, so local files appear next to the
    /// launcher-installed ones. A scan failure never hides what the registry already holds.
    /// </summary>
    private async Task LoadInstalledWithScanAsync(CancellationToken cancellationToken)
    {
        await RefreshInstalledAsync(cancellationToken).ConfigureAwait(true);

        // Once per build: entries written by older launcher versions get their library flag from Modrinth.
        if (SelectedModpack is { } modpack &&
            ResolveFolder(modpack) is { } folder &&
            _migratedBuilds.Add(folder))
        {
            // The migration rewrites the registry: the lists have to be rebuilt, otherwise a newly
            // recognized library keeps sitting in the "Моды" column until the next action.
            if (await MigrateLibraryFlagsAsync(folder, cancellationToken).ConfigureAwait(true))
                await RefreshInstalledAsync(cancellationToken).ConfigureAwait(true);
        }

        await ScanAsync(auto: true, cancellationToken).ConfigureAwait(true);
    }

    private void SaveFilterState(CatalogTypeOption? type = null)
    {
        if (_isRestoringFilters)
            return;

        type ??= _lastFilterType;
        if (type is not null)
            _filtersByType[type.ProjectType] = new CatalogFilterState(Query, SelectedCategory, SelectedSort);
    }

    partial void OnQueryChanged(string value)
    {
        SaveFilterState();
        ScheduleSearch();
    }

    partial void OnSelectedCategoryChanged(string value)
    {
        SaveFilterState();
        ScheduleSearch();
    }

    partial void OnSelectedSortChanged(ModSortOption value)
    {
        SaveFilterState();
        ScheduleSearch();
    }

    partial void OnSelectedTypeChanged(CatalogTypeOption value)
    {
        if (_lastFilterType is { } previous && !ReferenceEquals(previous, value))
            SaveFilterState(previous);

        _lastFilterType = value;

        // Categories are per project type and the hits belong to the previous tab: start over.
        Interlocked.Increment(ref _searchGeneration);
        _isRestoringFilters = true;
        try
        {
            ApplyCategories(value.ProjectType);
            if (_filtersByType.TryGetValue(value.ProjectType, out var saved))
            {
                Query = saved.Query;
                SelectedSort = saved.Sort;
            }
        }
        finally
        {
            _isRestoringFilters = false;
        }

        CategoriesLoadAsync().SafeFireAndForget(ex => Status = ex.Message);
        ApplyInstalledFilter();
        ScheduleSearch();

        // Each tab has its own folder: scanning it here is what makes the right column complete at once.
        if (SelectedModpack is not null)
            ScanAsync(auto: true, CancellationToken.None).SafeFireAndForget(ex => Status = ex.Message);
    }

    partial void OnIsBusyChanged(bool value)
    {
        SearchCommand.NotifyCanExecuteChanged();
        LoadMoreCommand.NotifyCanExecuteChanged();
        CheckUpdatesCommand.NotifyCanExecuteChanged();
        UpdateAllCommand.NotifyCanExecuteChanged();
        UpdateModCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Debounce: typing keeps resetting the 400 ms timer, so only the last query hits the API.</summary>
    private void ScheduleSearch()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        SearchDelayedAsync(token).SafeFireAndForget(ex => Status = $"Ошибка: {ex.Message}");
    }

    private async Task SearchDelayedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await SearchCoreAsync(cancellationToken).ConfigureAwait(true);
    }

    private bool CanSearch() => !IsBusy && SelectedModpack is not null;

    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task SearchAsync(CancellationToken cancellationToken)
        => await SearchCoreAsync(cancellationToken).ConfigureAwait(true);

    private async Task SearchCoreAsync(CancellationToken cancellationToken)
    {
        var modpack = SelectedModpack;
        if (modpack is null)
            return;

        var type = SelectedType;
        var generation = Interlocked.Increment(ref _searchGeneration);
        IsBusy = true;
        IsCatalogLoading = true;
        Status = $"Поиск в Modrinth ({type.Label.ToLowerInvariant()})...";

        try
        {
            var results = await FetchPageAsync(0, cancellationToken).ConfigureAwait(true);

            // The tab/build may have changed while the request was in flight; those hits belong to another list.
            if (generation != Volatile.Read(ref _searchGeneration) || !ReferenceEquals(type, SelectedType))
                return;

            Results.Clear();
            AppendHits(results.Hits);

            TotalHits = results.TotalHits;
            HasResults = Results.Count > 0;
            RefreshLoadMoreState();

            Status = Results.Count == 0
                ? $"Ничего не найдено ({type.Label.ToLowerInvariant()}) под этот модпак"
                : $"Найдено {TotalHits}, показано {Results.Count}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (ModrinthException ex)
        {
            Status = ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status = "Нет связи с Modrinth. Проверьте интернет и повторите поиск.";
        }
        finally
        {
            if (generation == Volatile.Read(ref _searchGeneration))
            {
                IsBusy = false;
                IsCatalogLoading = false;
            }
        }
    }

    /// <summary>Next page of the same query, appended to the current results (never replaced).</summary>
    private bool CanLoadMore() => !IsBusy && HasMoreResults && SelectedModpack is not null;

    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    private async Task LoadMoreAsync(CancellationToken cancellationToken)
    {
        if (SelectedModpack is null)
            return;

        var generation = Volatile.Read(ref _searchGeneration);
        IsBusy = true;
        Status = "Загрузка следующей страницы...";

        try
        {
            var page = await FetchPageAsync(Results.Count, cancellationToken).ConfigureAwait(true);

            // A new search started while this page was loading: the page belongs to a list nobody sees any more.
            if (generation != Volatile.Read(ref _searchGeneration))
                return;

            AppendHits(page.Hits);

            TotalHits = page.TotalHits;
            RefreshLoadMoreState();
            Status = $"Показано {Results.Count} из {TotalHits}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (ModrinthException ex)
        {
            Status = ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status = "Нет связи с Modrinth. Проверьте интернет и повторите поиск.";
        }
        finally
        {
            if (generation == Volatile.Read(ref _searchGeneration))
                IsBusy = false;
        }
    }

    private Task<CatalogSearchPage> FetchPageAsync(int offset, CancellationToken cancellationToken)
    {
        var modpack = SelectedModpack!;
        var request = new CatalogSearchRequest(
            Query: Query,
            ProjectType: SelectedType.ProjectType,
            Category: SelectedCategory == AllCategories ? null : SelectedCategory,
            SortIndex: SelectedSort.Index,
            McVersion: modpack.McVersion,
            ModpackLoader: modpack.Loader);

        // Materialized: the page is filtered after the network round-trip, and the results list may change
        // meanwhile (a new search clears it; the generation check then discards this page).
        var known = Results
            .Select(r => r.ProjectId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return _search.FetchPageAsync(request, offset, known, cancellationToken);
    }

    /// <summary>Adds hits, which the search service has already filtered to this tab and deduplicated.</summary>
    private void AppendHits(IReadOnlyList<ModrinthSearchHit> hits)
    {
        var installedIds = InstalledDirect.Concat(InstalledDependencies)
            .Where(m => !m.IsLocal)
            .Select(m => m.ProjectId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var hit in hits)
        {
            Results.Add(new ModCardViewModel(hit)
            {
                IsInstalled = installedIds.Contains(hit.ProjectId),
                ProjectTypeHint = SelectedType.ProjectType
            });
        }

        HasResults = Results.Count > 0;
    }

    private void RefreshLoadMoreState()
    {
        var more = Results.Count < TotalHits;
        SetProperty(ref _hasMoreResults, more, nameof(HasMoreResults));
        LoadMoreCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Opens the details page of a card; the host supplies the navigation callback.</summary>
    public Action<ModCardViewModel>? OpenDetails { get; set; }

    [RelayCommand]
    private void ShowDetails(ModCardViewModel? card)
    {
        if (card is not null)
            OpenDetails?.Invoke(card);
    }

    /// <summary>Same page, opened from the "installed" list: only the project id is needed.</summary>
    [RelayCommand]
    private void ShowDetailsForInstalled(InstalledModViewModel? mod)
    {
        if (mod is { IsLinkable: true, ProjectId.Length: > 0 })
            OpenDetailsById?.Invoke(mod.ProjectId);
    }

    public Action<string>? OpenDetailsById { get; set; }

    /// <summary>"4,2 МБ из 12,0 МБ · 1,8 МБ/с" while a file is downloading.</summary>
    [ObservableProperty]
    private string _downloadSpeedLabel = string.Empty;

    private static string Size(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):0.0} ГБ",
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.0} МБ",
        >= 1024 => $"{bytes / 1024.0:0} КБ",
        _ => $"{bytes} Б"
    };

    private static string Speed(double bytesPerSecond) => bytesPerSecond <= 0 ? "0 КБ"
        : bytesPerSecond >= 1024 * 1024 ? $"{bytesPerSecond / (1024 * 1024):0.0} МБ"
        : $"{bytesPerSecond / 1024:0} КБ";

    private bool CanInstallMod() => !IsBusy && SelectedModpack is not null;

    [RelayCommand(CanExecute = nameof(CanInstallMod))]
    private async Task InstallModAsync(ModCardViewModel? card, CancellationToken cancellationToken)
    {
        var modpack = SelectedModpack;
        if (card is null || modpack is null)
            return;

        var folder = ResolveFolder(modpack);
        if (folder is null)
        {
            Status = "Папка модпака не найдена";
            return;
        }

        // No early exit on card.IsInstalled: that flag is a cached hint painted by the last refresh. An installed
        // card means "Переустановить" and is installed with force: the download is repeated over the old file.
        var force = card.IsInstalled;
        var verb = force ? "Переустановка" : "Установка";

        IsBusy = true;
        Progress = 0;
        Status = $"{verb} «{card.Title}»...";

        try
        {
            var progress = new Progress<InstallProgress>(p =>
            {
                if (p.TotalBytes > 0)
                {
                    Progress = Math.Clamp(p.Bytes * 100.0 / p.TotalBytes, 0, 100);
                    DownloadSpeedLabel = $"{Size(p.Bytes)} из {Size(p.TotalBytes)} · {Speed(p.BytesPerSecond)}/с";
                    Status = $"{verb} «{card.Title}»: {DownloadSpeedLabel}";
                    return;
                }

                Progress = p.Total > 0 ? Math.Clamp(p.Done * 100.0 / p.Total, 0, 100) : 0;
                DownloadSpeedLabel = string.Empty;
                Status = p.CurrentFile.Length == 0
                    ? $"{verb} «{card.Title}»..."
                    : $"{verb}: {p.CurrentFile}";
            });

            var result = await _installer
                .InstallModAsync(
                    card.ProjectId, folder, new ModpackContext(modpack.McVersion, modpack.Loader),
                    progress, cancellationToken, card.ProjectTypeHint, force: force)
                .ConfigureAwait(true);

            // Only an unforced install may end as "already there": with force the file is always written.
            // The badge is still re-derived from the folder below, never from "the call succeeded".
            if (!force && result.Success && (result.InstalledMods?.Count ?? 0) == 0 && (result.SkippedMods?.Count ?? 0) > 0)
            {
                Progress = 100;
                Status = $"«{card.Title}»: файл уже находится в сборке, скачивание не требуется";
                await RefreshInstalledAsync(CancellationToken.None).ConfigureAwait(true);
                return;
            }

            if (!result.Success)
            {
                Progress = 0;
                Status = $"Не удалось установить «{card.Title}»: {result.ErrorMessage}";
                // Partially installed dependencies are already on disk: the list has to show them.
                await RefreshInstalledAsync(CancellationToken.None).ConfigureAwait(true);
                return;
            }

            Progress = 100;
            var installedCount = result.InstalledMods?.Count ?? 0;
            var dependencies = Math.Max(0, installedCount - 1);
            var skipped = result.SkippedMods?.Count ?? 0;

            Status = installedCount == 0
                ? $"«{card.Title}»: файл уже находится в сборке, скачивание не требуется"
                : dependencies > 0
                    ? $"{(force ? "Переустановлено" : "Установлено")} {installedCount} файлов (включая {dependencies} зависимостей) в {FolderName(card.ProjectType)}/"
                    : $"{(force ? "Переустановлено" : "Установлено")}: {string.Join(", ", result.InstalledMods!)}";

            if (skipped > 0 && installedCount > 0)
                Status += $", {skipped} уже были";

            // The badge comes from the folder, not from "the call succeeded".
            await RefreshInstalledAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            Status = "Установка отменена";
        }
        catch (Exception ex) when (ex is ModrinthException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            Progress = 0;
            Status = $"Не удалось установить «{card.Title}»: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            DownloadSpeedLabel = string.Empty;
        }
    }

    private bool CanUninstallMod() => !IsBusy && SelectedModpack is not null;

    [RelayCommand(CanExecute = nameof(CanUninstallMod))]
    private async Task UninstallModAsync(InstalledModViewModel? mod, CancellationToken cancellationToken)
    {
        var modpack = SelectedModpack;
        if (mod is null || modpack is null)
            return;

        var folder = ResolveFolder(modpack);
        if (folder is null)
        {
            Status = "Папка модпака не найдена";
            return;
        }

        IsBusy = true;
        try
        {
            var error = await _installer
                .UninstallModAsync(mod.ProjectId, folder, mod.ProjectType, cancellationToken)
                .ConfigureAwait(true);
            Status = error ?? $"«{mod.Title}» удалён";

            // A project can sit in several folders; another card of the same id may still be installed.
            await RefreshInstalledAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Не удалось удалить «{mod.Title}»: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---------- Updates ----------

    private bool CanCheckUpdates() => !IsBusy && !IsUpdating && !IsScanning && SelectedModpack is not null;

    /// <summary>
    /// Asks Modrinth for a newer version of every installed project of the build. Installed files are matched
    /// by SHA-1, so the check also works for jars renamed by hand.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCheckUpdates))]
    private async Task CheckUpdatesAsync(CancellationToken cancellationToken)
    {
        var modpack = SelectedModpack;
        if (modpack is null)
            return;

        var folder = ResolveFolder(modpack);
        if (folder is null)
        {
            Status = "Папка модпака не найдена";
            UpdatesStatus = Status;
            return;
        }

        IsBusy = true;
        Progress = 0;
        UpdatesStatus = "Проверка обновлений в Modrinth...";
        Status = UpdatesStatus;

        try
        {
            var registry = await _installer.LoadSyncedRegistryAsync(folder, cancellationToken).ConfigureAwait(true);
            var updates = await _client
                .CheckUpdatesAsync(registry, modpack.McVersion, modpack.Loader, cancellationToken)
                .ConfigureAwait(true);

            ApplyUpdates(updates);

            UpdatesStatus = updates.Count == 0
                ? "Обновлений нет: весь контент актуален"
                : $"Доступно обновлений: {updates.Count}";
            Status = UpdatesStatus;
        }
        catch (OperationCanceledException)
        {
            UpdatesStatus = "Проверка обновлений отменена";
        }
        catch (ModrinthException ex)
        {
            UpdatesStatus = ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            UpdatesStatus = "Нет связи с Modrinth. Проверьте интернет и повторите проверку.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UpdatesStatus = $"Не удалось прочитать сборку: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanUpdateAll() => CanCheckUpdates() && HasUpdates;

    private bool CanUpdateMod(InstalledModViewModel? mod)
        => CanCheckUpdates() && mod is not null && _updates.ContainsKey(mod.ProjectId);

    /// <summary>
    /// Updates one project to the version the last check reported, with the same force/versionId contract as
    /// "Обновить всё". The badge of the card disappears with it; a failure puts the pending update back.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUpdateMod))]
    private async Task UpdateModAsync(InstalledModViewModel? mod, CancellationToken cancellationToken)
    {
        var modpack = SelectedModpack;
        if (mod is null || modpack is null || !_updates.TryGetValue(mod.ProjectId, out var update))
            return;

        var folder = ResolveFolder(modpack);
        if (folder is null)
        {
            UpdatesStatus = Status = "Папка модпака не найдена";
            return;
        }

        _updates.Remove(update.ProjectId);
        IsUpdating = true;
        IsBusy = true;
        Progress = 0;
        Status = $"Обновление «{update.Title}»: {update.VersionNumber}";

        try
        {
            var progress = new Progress<InstallProgress>(p =>
                Progress = p.Total > 0 ? Math.Clamp(p.Done * 100.0 / p.Total, 0, 100) : 0);

            var result = await _installer
                .InstallModAsync(
                    update.ProjectId,
                    folder,
                    new ModpackContext(modpack.McVersion, modpack.Loader),
                    progress,
                    cancellationToken,
                    update.ProjectType,
                    force: true,
                    versionId: update.VersionId)
                .ConfigureAwait(true);

            if (result.Success)
            {
                Progress = 100;
                UpdatesStatus = $"«{update.Title}» обновлён до {update.VersionNumber}";
            }
            else
            {
                _updates[update.ProjectId] = update;
                UpdatesStatus = $"Не удалось обновить «{update.Title}»: {result.ErrorMessage}";
            }

            await RefreshInstalledAsync(cancellationToken).ConfigureAwait(true);
            Status = UpdatesStatus;
        }
        catch (OperationCanceledException)
        {
            _updates[update.ProjectId] = update;
            UpdatesStatus = "Обновление отменено";
        }
        catch (Exception ex) when (ex is ModrinthException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            _updates[update.ProjectId] = update;
            UpdatesStatus = Status = $"Не удалось обновить «{update.Title}»: {ex.Message}";
        }
        finally
        {
            RefreshUpdateState();
            IsUpdating = false;
            IsBusy = false;
        }
    }

    /// <summary>
    /// Downloads every pending update to the exact version Modrinth reported, overwriting the old file
    /// (and deleting it when the new version ships under another name).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUpdateAll))]
    private async Task UpdateAllAsync(CancellationToken cancellationToken)
    {
        var modpack = SelectedModpack;
        if (modpack is null)
            return;

        var folder = ResolveFolder(modpack);
        if (folder is null)
        {
            Status = "Папка модпака не найдена";
            UpdatesStatus = Status;
            return;
        }

        var pending = _updates.Values.ToList();
        if (pending.Count == 0)
            return;

        IsUpdating = true;
        IsBusy = true;
        Progress = 0;

        var updated = 0;
        var failed = new List<string>();

        try
        {
            for (var i = 0; i < pending.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var update = pending[i];
                // A failed project is put back below, so "Обновить всё" can be retried without a new check.
                _updates.Remove(update.ProjectId);

                Status = $"Обновление «{update.Title}» ({i + 1}/{pending.Count}): {update.VersionNumber}";

                var progress = new Progress<InstallProgress>(p =>
                {
                    var fileShare = p.Total > 0 ? p.Done * 100.0 / p.Total : 0;
                    Progress = Math.Clamp((i * 100.0 + fileShare) / pending.Count, 0, 100);
                });

                try
                {
                    var result = await _installer
                        .InstallModAsync(
                            update.ProjectId,
                            folder,
                            new ModpackContext(modpack.McVersion, modpack.Loader),
                            progress,
                            cancellationToken,
                            update.ProjectType,
                            force: true,
                            versionId: update.VersionId)
                        .ConfigureAwait(true);

                    if (result.Success)
                    {
                        updated++;
                    }
                    else
                    {
                        _updates[update.ProjectId] = update;
                        failed.Add($"{update.Title}: {result.ErrorMessage}");
                    }
                }
                catch (Exception ex) when (ex is ModrinthException or HttpRequestException or IOException or UnauthorizedAccessException)
                {
                    _updates[update.ProjectId] = update;
                    failed.Add($"{update.Title}: {ex.Message}");
                }
            }

            await RefreshInstalledAsync(cancellationToken).ConfigureAwait(true);

            Progress = 100;
            UpdatesStatus = failed.Count == 0
                ? $"Обновлено: {updated}"
                : $"Обновлено {updated}, не удалось {failed.Count}: {string.Join("; ", failed)}";
            Status = UpdatesStatus;
        }
        catch (OperationCanceledException)
        {
            UpdatesStatus = "Обновление отменено";
        }
        finally
        {
            RefreshUpdateState();
            IsUpdating = false;
            IsBusy = false;
        }
    }

    /// <summary>Replaces the update map with a fresh check result and paints the badges.</summary>
    private void ApplyUpdates(IReadOnlyList<ModUpdate> updates)
    {
        _updates.Clear();
        foreach (var update in updates)
            _updates[update.ProjectId] = update;

        RefreshUpdateState();
    }

    /// <summary>Counts, button label and per-card badges follow <see cref="_updates"/>.</summary>
    private void RefreshUpdateState()
    {
        HasUpdates = _updates.Count > 0;
        UpdatesBadge = HasUpdates ? $"Доступно обновление: {_updates.Count}" : string.Empty;
        UpdateAllLabel = HasUpdates ? $"Обновить всё ({_updates.Count})" : "Обновить всё";

        foreach (var item in InstalledDirect.Concat(InstalledDependencies))
        {
            if (_updates.TryGetValue(item.ProjectId, out var update))
            {
                item.UpdateLabel = $"Доступно обновление: {update.VersionNumber}";
                item.HasUpdate = true;
            }
            else
            {
                item.UpdateLabel = string.Empty;
                item.HasUpdate = false;
            }
        }
    }

    /// <summary>Drops update cards of projects that are no longer installed in the build.</summary>
    private void PruneUpdates(IReadOnlyList<InstalledMod> registry)
    {
        var alive = registry
            .Where(m => !m.IsLocalFile)
            .Select(m => m.ProjectId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var stale = _updates.Keys.Where(id => !alive.Contains(id)).ToList();
        foreach (var id in stale)
            _updates.Remove(id);

        RefreshUpdateState();
    }

    // ---------- Local files ----------

    /// <summary>True while a folder scan is hashing files: the button shows progress and is disabled.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanLocalContentCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateModCommand))]
    private bool _isScanning;

    /// <summary>"Обновить из папки mods/" / "… resourcepacks/" / "… shaderpacks/" for the open tab.</summary>
    public string ScanButtonLabel => $"Обновить из папки {SelectedType.FolderName}/";

    private bool CanScan() => !IsScanning && SelectedModpack is not null;

    /// <summary>
    /// "Обновить из папки": registers files dropped into the open tab's folder by hand.
    /// Modrinth knows a file by its SHA-1, so it gets the real title and icon; anything else becomes a local entry.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanScan))]
    private Task ScanLocalContentAsync(CancellationToken cancellationToken) => ScanAsync(auto: false, cancellationToken);

    /// <param name="auto">True for the silent scan on build/tab change: it only touches the lists and the status when it finds something.</param>
    private async Task ScanAsync(bool auto, CancellationToken cancellationToken)
    {
        var modpack = SelectedModpack;
        if (modpack is null || IsScanning)
            return;

        var folder = ResolveFolder(modpack);
        if (folder is null)
        {
            if (!auto)
                Status = "Папка модпака не найдена";
            return;
        }

        var type = SelectedType;
        IsScanning = true;
        if (!auto)
            Status = $"Сканирование {type.FolderName}/...";

        try
        {
            var progress = new Progress<ContentScanProgress>(p =>
            {
                if (!auto)
                    Progress = p.Total > 0 ? Math.Clamp(p.Done * 100.0 / p.Total, 0, 100) : 0;
                if (!auto)
                    Status = $"Сканирование {type.FolderName}/: {p.FileName} ({p.Done}/{p.Total})";
            });

            var result = await _installer
                .ScanLocalContentAsync(folder, type.ProjectType, progress, cancellationToken)
                .ConfigureAwait(true);

            if (result.Error is not null)
            {
                if (!auto)
                    Status = $"Не удалось обновить {type.FolderName}/: {result.Error}";
                return;
            }

            // The tab may have been switched while hashing: those entries belong to another list.
            if (!ReferenceEquals(type, SelectedType))
                return;

            // The version 1.5 migration runs once here: categories of entries that predate the library flag are
            // fetched from Modrinth, so a manually requested scan puts every old entry into the right list.
            var migrated = !auto &&
                           await MigrateLibraryFlagsAsync(folder, cancellationToken).ConfigureAwait(true);

            if (result.HasChanges || migrated)
                await RefreshInstalledAsync(cancellationToken).ConfigureAwait(true);

            // Files found by hash must not be offered for download again: match search hits to disk files.
            await ResolveLocalMatchesAsync(type, cancellationToken).ConfigureAwait(true);

            if (auto && !result.HasChanges)
                return;

            Progress = 100;
            Status = DescribeScan(type, result);
        }
        catch (OperationCanceledException)
        {
            if (!auto)
                Status = "Сканирование отменено";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ModrinthException)
        {
            if (!auto)
                Status = $"Не удалось обновить {type.FolderName}/: {ex.Message}";
        }
        finally
        {
            IsScanning = false;

            // The tab changed while this scan was hashing: the new folder was never scanned, and without this
            // retry its hand-copied files stay invisible until the user presses «Обновить из папки».
            if (!ReferenceEquals(type, SelectedType) && SelectedModpack is not null)
            {
                ScanAsync(auto: true, CancellationToken.None)
                    .SafeFireAndForget(ex => Status = ex.Message);
            }
        }
    }

    /// <summary>
    /// Resolves the <c>library</c> flag of entries written by earlier versions (one project request each, bounded).
    /// Runs on an explicit "Обновить из папки" and once per build on the first sync; later scans find the flag set.
    /// A Modrinth failure leaves the entries undecided, never guesses.
    /// </summary>
    private async Task<bool> MigrateLibraryFlagsAsync(string folder, CancellationToken cancellationToken)
    {
        try
        {
            // The installer owns the read-modify-write and its gate: a parallel scan or install of the same
            // folder can no longer overwrite the migrated registry.
            return await _installer
                .MigrateLibraryFlagsAsync(folder, cancellationToken: cancellationToken)
                .ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ModrinthException)
        {
            // The lists stay as they are; the next scan retries the migration.
            Status = $"Категории Modrinth пока не обновлены: {ex.Message}";
            return false;
        }
    }

    private static string DescribeScan(CatalogTypeOption type, ContentScanResult result)
    {
        var parts = new List<string>(2);

        if (result.Added > 0)
        {
            parts.Add(result.Local == 0
                ? $"добавлено {result.Added}, все распознаны на Modrinth"
                : $"добавлено {result.Added} ({result.Recognized} с Modrinth, {result.Local} локальных)");
        }

        // Local files whose hash Modrinth knows are rewritten as installed projects, not re-added.
        if (result.Upgraded > 0)
            parts.Add($"распознано на Modrinth: {result.Upgraded}");

        if (result.Removed > 0)
            parts.Add($"удалено записей без файла: {result.Removed}");

        if (parts.Count == 0)
            return $"В {type.FolderName}/ нет изменений (уже в списке: {result.AlreadyTracked})";

        return $"{type.FolderName}/: {string.Join(", ", parts)}";
    }

    /// <summary>Opens <c>mods/</c>, <c>resourcepacks/</c> or <c>shaderpacks/</c> of the selected modpack.</summary>
    [RelayCommand]
    private void OpenContentFolder()
    {
        var modpack = SelectedModpack;
        if (modpack is null)
        {
            Status = "Сначала выберите модпак";
            return;
        }

        var folder = ResolveFolder(modpack);
        if (folder is null)
        {
            Status = "Папка модпака не найдена";
            return;
        }

        var target = ModInstaller.GetContentDirectory(folder, SelectedType.ProjectType);
        try
        {
            Directory.CreateDirectory(target);
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            Status = $"Открыта папка {SelectedType.FolderName}/ сборки «{modpack.Name}»";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Status = $"Не удалось открыть папку: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RefreshInstalledAsync(CancellationToken cancellationToken)
    {
        var modpack = SelectedModpack;
        if (modpack is null)
            return;

        var folder = ResolveFolder(modpack);
        if (folder is null)
        {
            InstalledDirect.Clear();
            InstalledDependencies.Clear();
            UpdateInstalledFlags();
            ApplyInstalledFilter();
            return;
        }

        try
        {
            // Prune only: the library flags are migrated once per build on activation. Resolving them here
            // made every install/uninstall fire up to forty Modrinth requests and feel slow.
            var registry = await _installer.PrunePhantomEntriesAsync(folder, cancellationToken).ConfigureAwait(true);

            // Mods land in the first list, libraries in the second. The Modrinth "library" category decides
            // that (Sodium stays a mod even when Iris pulled it in, Fabric API is a library even when installed
            // by hand); a local file Modrinth does not know is always listed as a mod.
            InstalledDirect.Clear();
            InstalledDependencies.Clear();
            foreach (var mod in registry.OrderByDescending(m => m.InstalledAt))
            {
                // Same strict, absolute check the installer uses: a file of another folder never counts.
                var item = new InstalledModViewModel(mod, ModInstaller.IsEntryFilePresent(mod, folder));

                if (mod.Library)
                    InstalledDependencies.Add(item);
                else
                    InstalledDirect.Add(item);
            }

            UpdateInstalledFlags();
            ApplyInstalledFilter();
            // Update badges are re-derived for the new cards; removed projects lose theirs.
            PruneUpdates(registry);
            // Local entries carry a synthetic "local:<file>" id and must not mark a catalog project as installed.
            var ids = registry
                .Where(m => !m.IsLocalFile)
                .Select(m => m.ProjectId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var card in Results)
                card.IsInstalled = ids.Contains(card.ProjectId);

            ApplyLocalResults(SelectedType);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Не удалось прочитать список установленного: {ex.Message}";
        }
    }

    /// <summary>
    /// Rebuilds the visible installed lists from the full ones, keeping only the open tab's project type.
    /// The registry of an older build may lack a type; those entries are treated as mods.
    /// </summary>
    private void ApplyInstalledFilter()
    {
        var projectType = SelectedType.ProjectType;
        var query = InstalledQuery.Trim();

        Replace(VisibleInstalledDirect, InstalledDirect, projectType, query);
        Replace(VisibleInstalledDependencies, InstalledDependencies, projectType, query);

        VisibleInstalled.Clear();
        foreach (var item in VisibleInstalledDirect)
            VisibleInstalled.Add(item);
        if (VisibleInstalledDependencies.Count > 0)
        {
            VisibleInstalled.Add(new InstalledSectionHeader(
                "БИБЛИОТЕКИ",
                "Проекты с категорией «библиотека» на Modrinth: API, конфиги и общие зависимости."));
            foreach (var item in VisibleInstalledDependencies)
                VisibleInstalled.Add(item);
        }

        // Flags of the open tab: the right column shows an empty state when these are false.
        HasInstalledDirect = VisibleInstalledDirect.Count > 0;
        HasInstalledDependencies = VisibleInstalledDependencies.Count > 0;
        HasInstalled = HasInstalledDirect || HasInstalledDependencies;

        InstalledColumnTitle = $"УСТАНОВЛЕНО В СБОРКУ · {SelectedType.Label.ToUpperInvariant()}";

        // A filtered column that found nothing says so, instead of claiming the build has no content at all.
        InstalledEmptyTitle = query.Length > 0
            ? "Ничего не найдено"
            : $"{SelectedType.LabelGenitive} не установлены";
        InstalledEmptyHint = query.Length > 0
            ? "Измените запрос или очистите поиск по установленному"
            : $"Найдите {SelectedType.LabelAccusative} в каталоге слева и нажмите «Установить»";
    }

    private static void Replace(
        ObservableCollection<InstalledModViewModel> target,
        IEnumerable<InstalledModViewModel> source,
        string projectType,
        string query)
    {
        target.Clear();
        foreach (var item in source.Where(m => MatchesType(m.ProjectType, projectType) && MatchesInstalledQuery(m, query)))
            target.Add(item);
    }

    private static bool MatchesInstalledQuery(InstalledModViewModel item, string query)
        => CatalogSemantics.MatchesQuery(item.Title, item.FileName, query);

    /// <summary>
    /// Keeps the search list honest about hand-copied files: a result whose file already lies in the
    /// folder (matched by the file name of its latest version) is marked as present, so it is not
    /// offered for a second download.
    /// </summary>
    private void ApplyLocalResults(CatalogTypeOption type)
    {
        if (!ReferenceEquals(type, SelectedType))
            return;

        var names = InstalledDirect
            .Where(m => MatchesType(m.ProjectType, type.ProjectType))
            .Select(m => m.FileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0)
            return;

        foreach (var card in Results.Where(c => !c.IsInstalled && c.IsLocal))
        {
            // TryGetValue, not GetOrAdd: an empty value is "not resolved yet", and caching it as an answer
            // would keep the card unmarked for the rest of the session after a single Modrinth timeout.
            if (card.LatestVersionId is not { Length: > 0 } versionId ||
                !_versionFileNames.TryGetValue(versionId, out var fileName) ||
                fileName.Length == 0)
            {
                continue;
            }

            card.IsLocal = names.Contains(fileName);
        }
    }

    /// <summary>Resolves (once per version) the file name Modrinth publishes for a version id.</summary>
    private async Task ResolveLocalMatchesAsync(CatalogTypeOption type, CancellationToken cancellationToken)
    {
        var pending = Results
            .Where(c => !c.IsInstalled && c.LatestVersionId is { Length: > 0 } id && !_versionFileNames.ContainsKey(id))
            .Select(c => c.LatestVersionId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxVersionNameLookups)
            .ToList();

        foreach (var versionId in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var version = await _client.GetVersionAsync(versionId, cancellationToken).ConfigureAwait(true);
                var fileName = version?.Files.FirstOrDefault(f => f.Primary)?.FileName
                               ?? version?.Files.FirstOrDefault()?.FileName
                               ?? string.Empty;
                _versionFileNames[versionId] = fileName;
            }
            catch (Exception ex) when (ex is ModrinthException or HttpRequestException or TaskCanceledException)
            {
                // Unknown is better than a wrong badge: the result stays installable.
                _versionFileNames[versionId] = string.Empty;
            }
        }

        ApplyLocalResults(type);
    }

    private static bool MatchesType(string? itemType, string projectType)
        => CatalogSemantics.MatchesProjectType(itemType, projectType);

    /// <summary>Loads the categories of every catalog type once; a tab change only swaps the list.</summary>
    private async Task CategoriesLoadAsync()
    {
        // Only the open tab needs its category list; the other types load when their tab is opened.
        foreach (var type in new[] { SelectedType })
        {
            if (type is null)
                continue;

            if (_categoriesByType.ContainsKey(type.ProjectType))
                continue;

            try
            {
                var categories = await _client.GetCategoriesAsync(type.ProjectType).ConfigureAwait(true);
                _categoriesByType[type.ProjectType] = categories
                    .Select(c => c.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
            }
            catch (ModrinthException)
            {
                // Categories are a convenience filter; the search still works without them.
                _categoriesByType[type.ProjectType] = Array.Empty<string>();
            }
        }

        ApplyCategories(SelectedType.ProjectType);
    }

    private void ApplyCategories(string projectType)
    {
        var selected = _filtersByType.TryGetValue(projectType, out var saved)
            ? saved.Category
            : SelectedCategory;
        Categories.Clear();
        Categories.Add(AllCategories);

        if (_categoriesByType.TryGetValue(projectType, out var names))
        {
            foreach (var name in names)
                Categories.Add(name);
        }

        // Keep the filter only when the new type knows it; otherwise fall back to "all".
        SelectedCategory = Categories.Contains(selected) ? selected : AllCategories;
    }

    private void UpdateInstalledFlags()
    {
        // Counts of the full lists: the per-tab flags are derived in ApplyInstalledFilter.
        HasInstalledDirect = InstalledDirect.Count > 0;
        HasInstalledDependencies = InstalledDependencies.Count > 0;
        HasInstalled = HasInstalledDirect || HasInstalledDependencies;
    }

    private static string FolderName(string projectType) => CatalogSemantics.FolderName(projectType);

    private string? ResolveFolder(ModpackManifest modpack)
    {
        var folder = GetModpackFolder?.Invoke(modpack);
        return folder is not null && Directory.Exists(folder) ? folder : null;
    }
}
