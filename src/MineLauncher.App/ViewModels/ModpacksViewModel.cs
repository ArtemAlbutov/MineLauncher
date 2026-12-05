using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CmlLib.Core.Installers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.App.Services;
using MineLauncher.Core.ModLoaders;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Modrinth;
using MineLauncher.Core.Services;

namespace MineLauncher.App.ViewModels;

/// <summary>
/// The "Modpacks" tab: imports .mrpack files, installs the required loader on demand,
/// links the shared folders and launches a modpack from its own game directory.
/// </summary>
public partial class ModpacksViewModel : ObservableObject
{
    private readonly ModpackRegistry _registry;
    private readonly ModpackImporter _importer;
    private readonly ModpackExporter _exporter;
    private readonly ModpackLinker _linker;
    private readonly ModLoaderService _modLoaderService;
    private readonly MinecraftLaunchService _launchService;
    private readonly FilePickerService _filePicker;
    private readonly CustomBuildService _buildService;
    private readonly CreateBuildViewModel _createBuild;
    private readonly ModrinthClient _modrinth;
    private readonly HttpClient _downloads;
    private readonly ModpackTrashService _trash;
    private readonly AttachedBuildService _attached;
    private readonly IConfirmationService _confirmation;
    private readonly ILogger<ModpacksViewModel> _logger;
    private readonly string _modpacksRoot;

    public ModpacksViewModel(
        ModpackRegistry registry,
        ModpackImporter importer,
        ModpackExporter exporter,
        ModpackLinker linker,
        ModLoaderService modLoaderService,
        MinecraftLaunchService launchService,
        FilePickerService filePicker,
        CustomBuildService buildService,
        CreateBuildViewModel createBuild,
        ModrinthClient modrinth,
        HttpClient downloads,
        ModpackTrashService trash,
        AttachedBuildService attached,
        IConfirmationService confirmation,
        ILogger<ModpacksViewModel>? logger = null)
    {
        _registry = registry;
        _importer = importer;
        _exporter = exporter;
        _linker = linker;
        _modLoaderService = modLoaderService;
        _launchService = launchService;
        _filePicker = filePicker;
        _buildService = buildService;
        _createBuild = createBuild;
        _modrinth = modrinth;
        _downloads = downloads;
        _trash = trash;
        _attached = attached;
        _confirmation = confirmation;
        _logger = logger ?? NullLogger<ModpacksViewModel>.Instance;
        _modpacksRoot = ModpackPaths.GetRootDirectory();

        // The app bar filter must survive a refresh that rebuilds the build list.
        Modpacks.CollectionChanged += (_, _) => ApplyBuildFilter();

        RefreshAsync(CancellationToken.None).SafeFireAndForget(ex => Status = $"Ошибка: {ex.Message}");
    }

    /// <summary>
    /// The version a build is launched with, re-derived when the stored one is missing. A manifest written by an
    /// older release may name a loader build that was never installed or was named differently; the loader ids
    /// follow CmlLib's own naming, so the manifest's loader fields rebuild the same name.
    /// </summary>
    private static string ResolveLaunchVersionName(ModpackManifest manifest)
    {
        if (!string.IsNullOrWhiteSpace(manifest.LaunchVersionName))
            return manifest.LaunchVersionName;

        return CustomBuildService.BuildLaunchVersionName(new CustomBuildRequest(
                   manifest.Name,
                   manifest.McVersion,
                   manifest.Loader,
                   manifest.LoaderVersion))
               ?? manifest.McVersion;
    }

    public ObservableCollection<ModpackItemViewModel> Modpacks { get; } = new();

    /// <summary>Builds created in the launcher, shown as cards on the launch screen.</summary>
    public ObservableCollection<ModpackItemViewModel> CustomBuilds { get; } = new();

    /// <summary>True when there is at least one launcher-created build to show as a card.</summary>
    public bool HasCustomBuilds => CustomBuilds.Count > 0;

    /// <summary>All builds and imported packs, shown as cards on the launch screen.</summary>
    public ObservableCollection<ModpackItemViewModel> LaunchCards => Modpacks;

    /// <summary>Cards left after the app bar search; the launch screen shows this list.</summary>
    public ObservableCollection<ModpackItemViewModel> FilteredLaunchCards { get; } = new();

    /// <summary>Live filter typed into the app bar: matches the build name and its meta line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBuildFilter))]
    private string _buildFilter = string.Empty;

    public bool HasBuildFilter => !string.IsNullOrWhiteSpace(BuildFilter);

    public bool HasFilteredBuilds => FilteredLaunchCards.Count > 0;

    partial void OnBuildFilterChanged(string value) => ApplyBuildFilter();

    private void ApplyBuildFilter()
    {
        var query = BuildFilter.Trim();

        FilteredLaunchCards.Clear();
        foreach (var item in Modpacks)
        {
            if (query.Length == 0 ||
                item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Summary.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredLaunchCards.Add(item);
            }
        }

        OnPropertyChanged(nameof(HasFilteredBuilds));
    }

    public bool HasAnyBuilds => Modpacks.Count > 0;

    /// <summary>The build the launch screen and the mods catalog work with; survives restarts.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveBuildName))]
    private ModpackItemViewModel? _activeBuild;

    public string ActiveBuildName => ActiveBuild?.Name ?? "Сборка не выбрана";

    /// <summary>
    /// Raised once the first refresh finishes, so the catalog can load the saved build's content right away
    /// instead of waiting for the user to open the modpacks tab.
    /// </summary>
    public event EventHandler<ModpackManifest?>? InitialSelectionLoaded;

    private bool _initialSelectionRaised;

    /// <summary>Serializes refreshes: the constructor, a create/import and the refresh button can overlap.</summary>
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    /// <summary>While true, rebuilding the list does not treat the temporary null selection as a user choice.</summary>
    private bool _suppressSelection;

    /// <summary>Older manifests have no Modrinth icon; the first refresh fills them in once.</summary>
    private bool _iconsBackfilled;

    [RelayCommand]
    private void SetActiveBuild(ModpackItemViewModel? item)
    {
        if (item is null)
            return;

        ActiveBuild = item;
        SelectedModpack = item;
    }

    /// <summary>Restores the previous selection (by folder name) or picks the first build.</summary>
    private void ApplyActiveBuild(string? folderName)
    {
        var item = (folderName is null ? null : Modpacks.FirstOrDefault(m => m.Manifest.FolderName == folderName))
                   ?? Modpacks.FirstOrDefault();

        foreach (var card in Modpacks)
            card.IsActive = ReferenceEquals(card, item);

        ActiveBuild = item;
        SelectedModpack = item;
    }

    /// <summary>
    /// Rebuilds the list from disk. The new list is read completely before anything on screen changes, and a
    /// failed read keeps the current list: a build must never vanish from the window because a folder was busy
    /// for a moment. Refreshes are serialized, the selection is restored by folder name without passing through
    /// "nothing is selected", and the catalog is not reset when the same build is still selected.
    /// </summary>
    [RelayCommand]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            IReadOnlyList<ModpackManifest> manifests;
            try
            {
                manifests = await _registry.ListAsync(_modpacksRoot, cancellationToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // The folder is temporarily unreadable (antivirus, a half-copied build): keep what is on screen.
                Status = $"Не удалось прочитать список модпаков: {ex.Message}";
                return;
            }

            var previous = SelectedModpack?.Manifest.FolderName ?? ActiveBuild?.Manifest.FolderName;

            _suppressSelection = true;
            try
            {
                Modpacks.Clear();
                CustomBuilds.Clear();
                foreach (var manifest in manifests)
                {
                    var item = new ModpackItemViewModel(manifest);
                    Modpacks.Add(item);
                    if (manifest.IsCustom)
                        CustomBuilds.Add(item);
                }

                // Selection is owned by the launch screen; the same build is restored by its folder name.
                ApplyActiveBuild(previous);
            }
            finally
            {
                _suppressSelection = false;
            }

            OnPropertyChanged(nameof(HasCustomBuilds));
            OnPropertyChanged(nameof(HasAnyBuilds));
            StartIconBackfill(Modpacks.ToList());

            if (!_initialSelectionRaised)
            {
                _initialSelectionRaised = true;
                InitialSelectionLoaded?.Invoke(this, ActiveBuild?.Manifest);
            }

            Status = Modpacks.Count == 0
                ? "Сборок нет. Создайте сборку или импортируйте .mrpack."
                : Modpacks.Count == 1 ? "1 сборка" : $"Сборок: {Modpacks.Count}";

            OnModpackSelectionChanged?.Invoke(SelectedModpack?.Manifest);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private void StartIconBackfill(IReadOnlyList<ModpackItemViewModel> items)
    {
        if (_iconsBackfilled)
            return;

        _iconsBackfilled = true;
        BackfillIconsAsync(items).SafeFireAndForget(ex =>
            _logger.LogDebug(ex, "Иконки Modrinth не догрузились"));
    }

    /// <summary>Older builds were imported before the manifest kept the Modrinth icon.</summary>
    private async Task BackfillIconsAsync(IReadOnlyList<ModpackItemViewModel> items)
    {
        foreach (var item in items)
        {
            if (item.HasIcon || item.Manifest.IsCustom || item.Manifest.IsLinked ||
                !string.Equals(item.Manifest.Source, ModpackImporter.SourceId, StringComparison.OrdinalIgnoreCase))
                continue;

            var icon = await ResolveModrinthIconAsync(item.Manifest, CancellationToken.None).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(icon))
                continue;

            await _registry
                .SetIconAsync(ModpackPaths.GetFolder(_modpacksRoot, item.Manifest), icon, CancellationToken.None)
                .ConfigureAwait(true);
            item.ApplyIcon(icon);
        }
    }

    /// <summary>Best effort: a Modrinth failure never makes a successful import look failed.</summary>
    private async Task TryStoreIconAsync(ModpackManifest manifest, string? iconUrl, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(iconUrl))
                iconUrl = await ResolveModrinthIconAsync(manifest, cancellationToken).ConfigureAwait(true);

            if (!string.IsNullOrWhiteSpace(iconUrl))
                await _registry
                    .SetIconAsync(ModpackPaths.GetFolder(_modpacksRoot, manifest), iconUrl, cancellationToken)
                    .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is ModrinthException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Не удалось сохранить иконку Modrinth для «{Name}»", manifest.Name);
        }
    }

    private async Task<string?> ResolveModrinthIconAsync(ModpackManifest manifest, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(manifest.VersionId))
            return null;

        try
        {
            var version = await _modrinth.GetVersionAsync(manifest.VersionId, cancellationToken).ConfigureAwait(true);
            if (version?.ProjectId is { Length: > 0 } projectId)
            {
                var project = await _modrinth.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(project?.IconUrl))
                    return project.IconUrl;
            }
        }
        catch (Exception ex) when (ex is ModrinthException or HttpRequestException or TaskCanceledException or IOException)
        {
            // The .mrpack stores its version number, not the Modrinth version id; the search below is the fallback.
            _logger.LogDebug(ex, "Прямой поиск иконки Modrinth не удался для «{Name}»", manifest.Name);
        }

        try
        {
            var page = await _modrinth
                .SearchAsync(manifest.Name, null, null, null, 0, 8, "relevance", ModrinthProjectTypes.Modpack, cancellationToken)
                .ConfigureAwait(true);

            var hit = page.Hits.FirstOrDefault(h =>
                string.Equals(h.Title?.Trim(), manifest.Name.Trim(), StringComparison.OrdinalIgnoreCase));
            return hit?.IconUrl;
        }
        catch (Exception ex) when (ex is ModrinthException or HttpRequestException or TaskCanceledException or IOException)
        {
            _logger.LogDebug(ex, "Поиск иконки Modrinth не удался для «{Name}»", manifest.Name);
            return null;
        }
    }

    /// <summary>
    /// Подключает существующую папку сборки без копирования: версия, моды и миры остаются на месте, в лаунчере
    /// появляется только запись. Удаление такой сборки отвязывает её, файлы пользователя не трогаются.
    /// </summary>
    [RelayCommand]
    private async Task AttachFolderAsync(CancellationToken cancellationToken)
    {
        var path = await _filePicker.PickFolderAsync("Выберите папку сборки").ConfigureAwait(true);
        if (path is null)
            return;

        IsBusy = true;
        Status = "Чтение папки сборки...";

        try
        {
            if (AttachedBuildService.IsInside(_modpacksRoot, path))
            {
                Status = "Эта папка уже внутри сборок лаунчера";
                return;
            }

            var manifest = await _attached.AttachAsync(_modpacksRoot, path, cancellationToken).ConfigureAwait(true);
            if (manifest is null)
            {
                Status = "Подключить не удалось: нужна папка сборки MineLauncher или инстанс с одной версией в versions/";
                return;
            }

            Status = $"Папка «{manifest.Name}» подключена, файлы остались на месте";
            _logger.LogInformation("Сборка «{Name}» подключена из папки {Path}", manifest.Name, manifest.SourcePath);

            await RefreshAsync(cancellationToken).ConfigureAwait(true);
            SelectedModpack = Modpacks.FirstOrDefault(m => m.Manifest.FolderName == manifest.FolderName);
        }
        catch (Exception ex)
        {
            Status = $"Не удалось подключить папку: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Raised after a build was created (the dialog closes itself, the list refreshes here).</summary>
    public event EventHandler<ModpackManifest>? BuildCreated;

    /// <summary>
    /// Opens the "create build" dialog. The host supplies the actual UI (a window knows its owner);
    /// the view model only wires the result back.
    /// </summary>
    public Func<CreateBuildViewModel, Task<ModpackManifest?>>? ShowCreateBuildDialog { get; set; }

    [RelayCommand]
    private async Task CreateBuildAsync(CancellationToken cancellationToken)
    {
        if (ShowCreateBuildDialog is null)
            return;

        var manifest = await ShowCreateBuildDialog(_createBuild).ConfigureAwait(true);
        if (manifest is null)
            return;

        Status = $"Сборка «{manifest.Name}» создана";
        await RefreshAsync(cancellationToken).ConfigureAwait(true);
        SelectedModpack = Modpacks.FirstOrDefault(m => m.Manifest.FolderName == manifest.FolderName);
        BuildCreated?.Invoke(this, manifest);
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    [NotifyCanExecuteChangedFor(nameof(PlayBuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportModpackCommand))]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private ModpackItemViewModel? _selectedModpack;

    public bool HasSelection => SelectedModpack is not null;

    partial void OnSelectedModpackChanged(ModpackItemViewModel? value)
    {
        // A rebuild of the list clears the collection for a moment; that is not the user picking "nothing".
        if (_suppressSelection)
            return;

        // Picking a pack on the modpacks screen also makes it the active build for launching.
        if (value is not null && !ReferenceEquals(value, ActiveBuild))
        {
            foreach (var card in Modpacks)
                card.IsActive = ReferenceEquals(card, value);

            ActiveBuild = value;
        }

        OnModpackSelectionChanged?.Invoke(value?.Manifest);
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    [NotifyCanExecuteChangedFor(nameof(PlayBuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteBuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallCatalogPackCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportModpackCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = "Модпаков нет. Импортируйте .mrpack.";

    [ObservableProperty]
    private double _progress;

    /// <summary>Account used for launches (offline, Microsoft or Ely.by), set by the main view model.</summary>
    public Func<Core.Auth.StoredAccount?>? GetActiveAccount { get; set; }

    /// <summary>Absolute folder of a modpack, so other tabs can install mods into it.</summary>
    public Func<ModpackManifest, string>? GetModpackFolder { get; set; }

    /// <summary>Raised whenever the selected modpack changes (the Mods tab follows it).</summary>
    public Action<ModpackManifest?>? OnModpackSelectionChanged { get; set; }

    /// <summary>RAM in MB, shared with the main view model's setting.</summary>
    public Func<int>? GetMaxRamMb { get; set; }

    /// <summary>Called after a launch attempt so the main window can show the same status.</summary>
    public Action<string>? ReportLaunchStatus { get; set; }

    /// <summary>Called with the game PID once the process has started (the window hides itself there).</summary>
    public Action<int>? GameStartedHandler { get; set; }

    /// <summary>Set by the main view model: true while a game process is alive (folders are in use).</summary>
    public Func<bool> GameRunning { get; set; } = () => false;

    /// <summary>Game folder of the last launch, used by the crash report card.</summary>
    public string? LastGameDirectory { get; private set; }

    public string LastBuildName { get; private set; } = string.Empty;

    // ---------- Вкладки экрана ----------

    /// <summary>Open pane: "builds", "catalog" or "trash".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBuildsTab))]
    [NotifyPropertyChangedFor(nameof(IsCatalogTab))]
    [NotifyPropertyChangedFor(nameof(IsTrashTab))]
    private string _selectedTab = "builds";

    public bool IsBuildsTab => SelectedTab == "builds";

    public bool IsCatalogTab => SelectedTab == "catalog";

    public bool IsTrashTab => SelectedTab == "trash";

    [RelayCommand]
    private void SelectTab(string? tab)
    {
        if (string.IsNullOrWhiteSpace(tab))
            return;

        SelectedTab = tab;

        if (tab == "catalog" && CatalogResults.Count == 0 && !IsCatalogBusy)
            SearchCatalogCommand.Execute(null);

        if (tab == "trash")
            LoadTrashAsync(CancellationToken.None).SafeFireAndForget(ex => TrashStatus = $"Ошибка: {ex.Message}");
    }

    // ---------- Каталог модпаков Modrinth ----------

    public ObservableCollection<ModpackCardViewModel> CatalogResults { get; } = new();

    public IReadOnlyList<ModSortOption> CatalogSortOptions => ModSortOption.All;

    [ObservableProperty]
    private string _catalogQuery = string.Empty;

    /// <summary>"Скачивания" по умолчанию: пустой запрос показывает популярные паки.</summary>
    [ObservableProperty]
    private ModSortOption _catalogSort = ModSortOption.All[1];

    [ObservableProperty]
    private string _catalogStatus = "Найдите модпак на Modrinth";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCatalogCommand))]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCatalogCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallCatalogPackCommand))]
    private bool _isCatalogBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCatalogCommand))]
    private bool _catalogHasMore;

    [ObservableProperty]
    private bool _catalogHasResults;

    [ObservableProperty]
    private int _catalogTotalHits;

    /// <summary>Идентификатор последнего поиска: медленный ответ старого запроса не перерисовывает новый.</summary>
    private int _catalogGeneration;

    private bool CanSearchCatalog() => !IsCatalogBusy;

    [RelayCommand(CanExecute = nameof(CanSearchCatalog))]
    private async Task SearchCatalogAsync(CancellationToken cancellationToken)
    {
        var generation = Interlocked.Increment(ref _catalogGeneration);
        IsCatalogBusy = true;
        CatalogStatus = "Поиск модпаков...";

        try
        {
            var page = await _modrinth
                .SearchAsync(CatalogQuery, null, null, null, 0, 20, CatalogSort.Index, ModrinthProjectTypes.Modpack, cancellationToken)
                .ConfigureAwait(true);

            if (generation != Volatile.Read(ref _catalogGeneration))
                return;

            CatalogResults.Clear();
            foreach (var hit in page.Hits)
                CatalogResults.Add(new ModpackCardViewModel(hit));

            CatalogTotalHits = page.TotalHits;
            CatalogHasResults = CatalogResults.Count > 0;
            CatalogHasMore = CatalogResults.Count < page.TotalHits;
            CatalogStatus = CatalogResults.Count == 0
                ? "Модпаков не найдено"
                : $"Найдено {page.TotalHits}, показано {CatalogResults.Count}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (ModrinthException ex)
        {
            CatalogStatus = ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            CatalogStatus = "Нет связи с Modrinth. Проверьте интернет и повторите поиск.";
        }
        finally
        {
            if (generation == Volatile.Read(ref _catalogGeneration))
                IsCatalogBusy = false;
        }
    }

    private bool CanLoadMoreCatalog() => !IsCatalogBusy && CatalogHasMore;

    [RelayCommand(CanExecute = nameof(CanLoadMoreCatalog))]
    private async Task LoadMoreCatalogAsync(CancellationToken cancellationToken)
    {
        var generation = Volatile.Read(ref _catalogGeneration);
        IsCatalogBusy = true;

        try
        {
            var page = await _modrinth
                .SearchAsync(CatalogQuery, null, null, null, CatalogResults.Count, 20, CatalogSort.Index, ModrinthProjectTypes.Modpack, cancellationToken)
                .ConfigureAwait(true);

            if (generation != Volatile.Read(ref _catalogGeneration))
                return;

            foreach (var hit in page.Hits)
                CatalogResults.Add(new ModpackCardViewModel(hit));

            CatalogTotalHits = page.TotalHits;
            CatalogHasResults = CatalogResults.Count > 0;
            CatalogHasMore = CatalogResults.Count < page.TotalHits;
            CatalogStatus = $"Показано {CatalogResults.Count} из {page.TotalHits}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (ModrinthException ex)
        {
            CatalogStatus = ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            CatalogStatus = "Нет связи с Modrinth. Проверьте интернет и повторите поиск.";
        }
        finally
        {
            if (generation == Volatile.Read(ref _catalogGeneration))
                IsCatalogBusy = false;
        }
    }

    private bool CanInstallCatalog() => !IsCatalogBusy && !IsBusy;

    /// <summary>
    /// Скачивает .mrpack нужной версии во временный файл и отдаёт его обычному импорту: загрузчик,
    /// повторы и список сборок — тот же код, что и у перетаскивания файла.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanInstallCatalog))]
    private async Task InstallCatalogPackAsync(ModpackCardViewModel? card, CancellationToken cancellationToken)
    {
        if (card is null)
            return;

        IsBusy = true;
        IsCatalogBusy = true;
        Progress = 0;
        CatalogStatus = $"Поиск файла «{card.Title}»...";
        string? temp = null;

        try
        {
            var versions = await _modrinth
                .GetProjectVersionsAsync(card.ProjectId, null, null, cancellationToken)
                .ConfigureAwait(true);

            var version = versions.FirstOrDefault(v => v.Files.Any(f => IsModpackFile(f.FileName)));
            var file = version?.Files.FirstOrDefault(f => IsModpackFile(f.FileName))
                       ?? version?.Files.FirstOrDefault(f => f.Primary)
                       ?? version?.Files.FirstOrDefault();

            if (version is null || file is null)
            {
                CatalogStatus = "У этого проекта нет файла .mrpack";
                return;
            }

            temp = Path.Combine(Path.GetTempPath(), "minelauncher-" + Guid.NewGuid().ToString("N") + ".mrpack");
            CatalogStatus = $"Скачивание «{card.Title}»...";
            await DownloadFileAsync(file.Url, temp, cancellationToken).ConfigureAwait(true);

            CatalogStatus = $"Импорт «{card.Title}»...";
            var imported = await ImportCoreAsync(temp, cancellationToken, card.IconUrl).ConfigureAwait(true);
            if (imported is not null)
            {
                SelectedTab = "builds";
                CatalogStatus = $"Модпак «{imported.Name}» установлен";
            }
            else
            {
                CatalogStatus = Status;
            }
        }
        catch (OperationCanceledException)
        {
            CatalogStatus = "Установка отменена";
        }
        catch (Exception ex) when (ex is ModrinthException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            CatalogStatus = $"Не удалось установить «{card.Title}»: {ex.Message}";
        }
        finally
        {
            if (temp is not null)
            {
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A temp file that survives is harmless; the system cleans it up.
                }
            }

            IsCatalogBusy = false;
            IsBusy = false;
        }
    }

    private static bool IsModpackFile(string fileName)
        => fileName.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase);

    private async Task DownloadFileAsync(string url, string target, CancellationToken cancellationToken)
    {
        using var response = await _downloads
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(true);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? 0;
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(true);
        await using var file = File.Create(target);

        var buffer = new byte[81920];
        long done = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(true)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(true);
            done += read;

            if (total > 0)
            {
                Progress = Math.Clamp(done * 100.0 / total, 0, 100);
                CatalogStatus = $"Скачивание: {done * 100 / total}%";
            }
        }
    }

    [RelayCommand]
    private void OpenCatalogProject(ModpackCardViewModel? card)
    {
        if (card is not null)
            MainWindowViewModel.OpenWebPage($"https://modrinth.com/modpack/{Uri.EscapeDataString(card.Slug)}");
    }

    // ---------- Корзина ----------

    public ObservableCollection<TrashItemViewModel> TrashItems { get; } = new();

    [ObservableProperty]
    private string _trashStatus = "Корзина пуста";

    [ObservableProperty]
    private bool _isTrashBusy;

    [ObservableProperty]
    private bool _hasTrash;

    private async Task LoadTrashAsync(CancellationToken cancellationToken)
    {
        IsTrashBusy = true;
        try
        {
            var items = await _trash.ListAsync(cancellationToken).ConfigureAwait(true);
            TrashItems.Clear();
            foreach (var item in items)
                TrashItems.Add(new TrashItemViewModel(item));

            HasTrash = TrashItems.Count > 0;
            TrashStatus = HasTrash ? $"В корзине: {TrashItems.Count}" : "Корзина пуста";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TrashStatus = $"Не удалось прочитать корзину: {ex.Message}";
        }
        finally
        {
            IsTrashBusy = false;
        }
    }

    [RelayCommand]
    private async Task RestoreTrashAsync(TrashItemViewModel? item, CancellationToken cancellationToken)
    {
        if (item is null)
            return;

        IsTrashBusy = true;
        try
        {
            var manifest = await _trash.RestoreAsync(item.Entry, _modpacksRoot, cancellationToken).ConfigureAwait(true);
            TrashStatus = $"«{manifest.Name}» восстановлена";
            await RefreshAsync(cancellationToken).ConfigureAwait(true);
            SelectedModpack = Modpacks.FirstOrDefault(m => m.Manifest.FolderName == manifest.FolderName);
            await LoadTrashAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TrashStatus = $"Не удалось восстановить: {ex.Message}";
        }
        finally
        {
            IsTrashBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteTrashAsync(TrashItemViewModel? item, CancellationToken cancellationToken)
    {
        if (item is null)
            return;

        var confirmed = await _confirmation
            .ConfirmAsync(
                "Удалить навсегда",
                $"«{item.Name}» будет удалена из корзины без возможности восстановления. " +
                "Бэкапы миров в папке backups останутся.",
                cancellationToken)
            .ConfigureAwait(true);

        if (!confirmed)
        {
            TrashStatus = "Удаление отменено";
            return;
        }

        IsTrashBusy = true;
        try
        {
            await _trash.DeletePermanentlyAsync(item.Entry, cancellationToken).ConfigureAwait(true);
            TrashStatus = $"«{item.Name}» удалена навсегда";
            await LoadTrashAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TrashStatus = $"Не удалось удалить: {ex.Message}";
        }
        finally
        {
            IsTrashBusy = false;
        }
    }

    [RelayCommand]
    private async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        if (TrashItems.Count == 0)
        {
            TrashStatus = "Корзина пуста";
            return;
        }

        var confirmed = await _confirmation
            .ConfirmAsync(
                "Очистить корзину",
                $"Все сборки в корзине ({TrashItems.Count}) будут удалены без возможности восстановления. " +
                "Бэкапы миров в папке backups останутся.",
                cancellationToken)
            .ConfigureAwait(true);

        if (!confirmed)
        {
            TrashStatus = "Очистка отменена";
            return;
        }

        IsTrashBusy = true;
        try
        {
            await _trash.EmptyAsync(cancellationToken).ConfigureAwait(true);
            TrashStatus = "Корзина очищена (бэкапы миров сохранены)";
            await LoadTrashAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TrashStatus = $"Не удалось очистить корзину: {ex.Message}";
        }
        finally
        {
            IsTrashBusy = false;
        }
    }

    [RelayCommand]
    private void OpenBackupsFolder()
    {
        try
        {
            Directory.CreateDirectory(_trash.BackupsRoot);
            Process.Start(new ProcessStartInfo(_trash.BackupsRoot) { UseShellExecute = true });
            TrashStatus = $"Бэкапы: {_trash.BackupsRoot}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            TrashStatus = $"Не удалось открыть бэкапы: {ex.Message}";
        }
    }



    private bool CanExport() => !IsBusy && SelectedModpack is not null;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportModpackAsync(CancellationToken cancellationToken)
    {
        var selected = SelectedModpack;
        if (selected is null)
            return;

        var suggested = SanitizeExportFileName(selected.Name) + ".mrpack";
        var destination = await _filePicker.SaveMrpackAsync(suggested).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(destination))
            return;

        var folder = ModpackPaths.GetFolder(_modpacksRoot, selected.Manifest);
        IsBusy = true;
        Progress = 0;
        Status = "Экспорт сборки в .mrpack...";
        try
        {
            var progress = new Progress<ModpackExportProgress>(p =>
            {
                Progress = p.Total > 0 ? Math.Clamp(p.Done * 100.0 / p.Total, 0, 100) : 0;
                Status = $"Экспорт: {p.CurrentFile}";
            });

            var result = await _exporter.ExportAsync(
                folder, destination, selected.Manifest, selected.Summary, progress, cancellationToken).ConfigureAwait(true);

            Status = result.Success
                ? $"Сборка экспортирована: {Path.GetFileName(result.FilePath)}"
                : result.ErrorMessage ?? "Не удалось экспортировать сборку";
        }
        catch (OperationCanceledException)
        {
            Status = "Экспорт отменён";
        }
        finally
        {
            IsBusy = false;
            Progress = 0;
        }
    }

    private static string SanitizeExportFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((name ?? string.Empty).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "modpack" : cleaned;
    }

    private bool CanImport() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportAsync(CancellationToken cancellationToken)
    {
        var path = await _filePicker.PickMrpackAsync().ConfigureAwait(true);
        if (path is null)
            return;

        await ImportFileAsync(path, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Imports a known .mrpack path: the file dialog, drag &amp; drop and the catalog end up here.</summary>
    public async Task ImportFileAsync(string path, CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            Status = "Импорт уже идёт, дождитесь окончания";
            return;
        }

        IsBusy = true;
        Progress = 0;
        try
        {
            await ImportCoreAsync(path, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            Status = "Импорт отменён";
        }
        catch (Exception ex)
        {
            Progress = 0;
            Status = $"Ошибка импорта: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// The import itself, without the busy flag: a catalog download owns IsBusy while it runs this.
    /// Returns the written manifest, or null when the import did not happen.
    /// </summary>
    private async Task<ModpackManifest?> ImportCoreAsync(string path, CancellationToken cancellationToken, string? iconUrl = null)
    {
        Progress = 0;
        Status = $"Импорт {System.IO.Path.GetFileName(path)}...";

        var progress = new Progress<ModpackProgress>(p =>
        {
            Progress = p.Total > 0 ? Math.Clamp(p.Downloaded * 100.0 / p.Total, 0, 100) : 0;
            Status = $"Импорт: {p.Downloaded}/{p.Total} — {p.CurrentFile}";
        });

        var result = await _importer.ImportAsync(path, _modpacksRoot, progress, cancellationToken).ConfigureAwait(true);
        if (!result.Success)
        {
            Progress = 0;
            Status = $"Импорт не выполнен: {result.ErrorMessage}";

            // Loader not installed yet: install it, then import again.
            if (result.ErrorMessage is not null && result.ErrorMessage.StartsWith("требуется сначала установить", StringComparison.Ordinal))
                return await InstallLoaderAndRetryAsync(path, result.ErrorMessage, iconUrl, cancellationToken).ConfigureAwait(true);

            return null;
        }

        var manifest = result.Manifest!;
        await TryStoreIconAsync(manifest, iconUrl, cancellationToken).ConfigureAwait(true);
        Progress = 100;
        Status = manifest.FilesFailed > 0
            ? $"Модпак «{manifest.Name}» импортирован, {manifest.FilesFailed} файлов не скачались"
            : $"Модпак «{manifest.Name}» импортирован";

        await RefreshAsync(cancellationToken).ConfigureAwait(true);
        SelectedModpack = Modpacks.FirstOrDefault(m => m.Manifest.FolderName == manifest.FolderName);
        return manifest;
    }

    /// <summary>
    /// The importer stores nothing when the loader is missing, so the pack file is still there:
    /// install the loader and re-run the very same import.
    /// </summary>
    private async Task<ModpackManifest?> InstallLoaderAndRetryAsync(string mrpackPath, string errorMessage, string? iconUrl, CancellationToken cancellationToken)
    {
        // "требуется сначала установить fabric 0.16.10 для 1.20.1"
        var match = System.Text.RegularExpressions.Regex.Match(
            errorMessage, @"установить\s+(?<loader>\w+)\s+(?<version>\S+)\s+для\s+(?<mc>\S+)");
        var loader = match.Success ? match.Groups["loader"].Value : null;
        var loaderVersion = match.Success ? match.Groups["version"].Value : null;
        var mcVersion = match.Success ? match.Groups["mc"].Value : null;

        var installer = loader is null ? null : _modLoaderService.FindInstaller(loader);
        if (installer is null || loaderVersion is null || mcVersion is null)
        {
            Status = $"Импорт не выполнен: {errorMessage}";
            return null;
        }

        Status = $"Установка {installer.DisplayName} {loaderVersion} для {mcVersion}...";

        var progress = new Progress<InstallerProgressChangedEventArgs>(e =>
        {
            var total = e.TotalTasks;
            Progress = total > 0 ? Math.Clamp(e.ProgressedTasks * 100.0 / total, 0, 100) : 0;
            Status = $"Установка {installer.DisplayName}: {e.ProgressedTasks}/{total}";
        });

        try
        {
            await installer.InstallAsync(mcVersion, loaderVersion, progress, cancellationToken).ConfigureAwait(true);

            Status = "Повторный импорт модпака...";
            var retry = await _importer.ImportAsync(mrpackPath, _modpacksRoot, null, cancellationToken).ConfigureAwait(true);
            if (!retry.Success)
            {
                Progress = 0;
                Status = $"Импорт не выполнен: {retry.ErrorMessage}";
                return null;
            }

            var manifest = retry.Manifest!;
            // The retry is the same import as the first attempt: a catalog install must not lose its icon
            // just because the loader had to be installed first.
            await TryStoreIconAsync(manifest, iconUrl, cancellationToken).ConfigureAwait(true);
            Progress = 100;
            Status = $"Модпак «{manifest.Name}» импортирован";

            await RefreshAsync(cancellationToken).ConfigureAwait(true);
            SelectedModpack = Modpacks.FirstOrDefault(m => m.Manifest.FolderName == manifest.FolderName);
            return manifest;
        }
        catch (OperationCanceledException)
        {
            Status = "Установка модлоадера отменена";
            return null;
        }
        catch (Exception ex)
        {
            Progress = 0;
            Status = $"Не удалось установить модлоадер: {ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// Launching lives on the launch screen only ("Играть" on a build card): this tab just manages
    /// builds. No launch command is exposed here, so the modpacks screen cannot start a game.
    /// </summary>
    private bool CanPlay(ModpackItemViewModel? item)
        => !IsBusy
           && !GameRunning()
           && item is not null
           && !string.IsNullOrWhiteSpace(item.Manifest.LaunchVersionName)
           && GetActiveAccount?.Invoke() is not null;

    /// <summary>"Играть" on a build card on the launch screen: the only entry point of a game launch.</summary>
    [RelayCommand(CanExecute = nameof(CanPlay))]
    private Task PlayBuildAsync(ModpackItemViewModel? item, CancellationToken cancellationToken)
        => LaunchItemAsync(item, cancellationToken);

    private async Task LaunchItemAsync(ModpackItemViewModel? item, CancellationToken cancellationToken)
    {
        var account = GetActiveAccount?.Invoke();
        if (item is null)
            return;

        if (account is null)
        {
            Status = "Сначала добавьте аккаунт";
            return;
        }

        var manifest = item.Manifest;
        var modpackDir = ModpackPaths.GetFolder(_modpacksRoot, manifest);
        LastGameDirectory = modpackDir;
        LastBuildName = manifest.Name;

        IsBusy = true;
        Progress = 0;
        Status = $"Подготовка модпака «{manifest.Name}»...";

        try
        {
            // A linked folder is the user's own instance: no junctions are created inside it, the build runs
            // from its own files and the launcher only supplies the account and Java.
            if (!manifest.IsLinked)
            {
                // A build must run on the launcher's own game directory: a versions/ link that points into another
                // launcher's folder (or a folder that was moved/deleted) is dropped here, which is what makes the
                // "Cannot find <loader version>" launch failure disappear instead of hiding the version.
                manifest = await _linker
                    .ReleaseForeignLinksAsync(manifest, _modpacksRoot, _launchService.GameDirectory, cancellationToken)
                    .ConfigureAwait(true);

                // Linking is idempotent; the manifest is updated only when the state actually changes.
                var link = await _linker
                    .EnsureLinksAsync(manifest, _modpacksRoot, _launchService.GameDirectory, new Progress<string>(m => Status = m), cancellationToken)
                    .ConfigureAwait(true);

                if (!link.Success)
                {
                    Status = link.Message ?? "Связывание папок модпака не удалось";
                    return;
                }

                if (link.Status == ModpackLinkStatus.Copied && link.Message is not null)
                    Status = $"Внимание: {link.Message}";
            }

            var progress = new Progress<InstallerProgressChangedEventArgs>(e =>
            {
                var total = e.TotalTasks;
                Progress = total > 0 ? Math.Clamp(e.ProgressedTasks * 100.0 / total, 0, 100) : 0;
                Status = $"Проверка файлов модпака: {e.ProgressedTasks}/{total}";
            });

            // A build can pin its own RAM; otherwise the launcher-wide setting applies.
            var ramMb = manifest.MaxRamMb ?? GetMaxRamMb?.Invoke() ?? _launchService.DefaultMaxRamMb;

            var result = await _launchService
                .LaunchAsync(ResolveLaunchVersionName(manifest), modpackDir, account, ramMb, progress, cancellationToken)
                .ConfigureAwait(true);

            if (result.Started)
            {
                Progress = 100;
                Status = $"«{manifest.Name}» запущен (PID {result.ProcessId}), память {ramMb} МБ";
                _logger.LogInformation(
                    "«{Name}» запущен: версия «{Version}», папка {Folder}, PID {Pid}",
                    manifest.Name, ResolveLaunchVersionName(manifest), modpackDir, result.ProcessId);
                GameStartedHandler?.Invoke(result.ProcessId);
            }
            else
            {
                Progress = 0;
                Status = $"Ошибка запуска: {result.ErrorMessage}";
                // The status line is short-lived; the log file keeps why the launch was refused.
                _logger.LogError(
                    "Ошибка запуска «{Name}» (версия «{Version}», папка {Folder}): {Error}",
                    manifest.Name, ResolveLaunchVersionName(manifest), modpackDir, result.ErrorMessage);
            }

            ReportLaunchStatus?.Invoke(Status);
        }
        catch (OperationCanceledException)
        {
            Status = "Запуск отменён";
            _logger.LogWarning("Запуск «{Name}» отменён", manifest.Name);
        }
        catch (Exception ex)
        {
            Status = $"Ошибка запуска модпака: {ex.Message}";
            _logger.LogError(ex, "Ошибка запуска модпака «{Name}» (версия «{Version}»)",
                manifest.Name, ResolveLaunchVersionName(manifest));
            ReportLaunchStatus?.Invoke(Status);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanOpenFolder(ModpackItemViewModel? item)
        => !IsBusy && (item ?? SelectedModpack) is not null;

    /// <param name="item">The card that was clicked; null means the selected build (toolbar button).</param>
    [RelayCommand(CanExecute = nameof(CanOpenFolder))]
    private void OpenFolder(ModpackItemViewModel? item)
    {
        item ??= SelectedModpack;
        if (item is null)
            return;

        var dir = ModpackPaths.GetFolder(_modpacksRoot, item.Manifest);
        if (!Directory.Exists(dir))
        {
            Status = "Папка модпака не найдена";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            Status = $"Не удалось открыть папку: {ex.Message}";
        }
    }

    /// <summary>Own cover for a build: the picture is copied into the build folder and wins over the Modrinth icon.</summary>
    [RelayCommand]
    private async Task ChangeCoverAsync(ModpackItemViewModel? item)
    {
        item ??= SelectedModpack;
        if (item is null)
            return;

        var source = await _filePicker.PickBuildCoverAsync().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(source))
            return;

        var dir = ModpackPaths.GetFolder(_modpacksRoot, item.Manifest);
        if (!Directory.Exists(dir))
        {
            Status = "Папка модпака не найдена";
            return;
        }

        try
        {
            using var bitmap = new Bitmap(source);
            bitmap.Save(Path.Combine(dir, ModpackItemViewModel.CoverFileName));
            item.ReloadIcon();
            Status = "Обложка сборки обновлена";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "Не удалось поставить обложку сборки");
            Status = $"Не удалось поставить обложку: {ex.Message}";
        }
    }

    /// <summary>Drops the own cover so the Modrinth or loader artwork shows again.</summary>
    [RelayCommand]
    private void ResetCover(ModpackItemViewModel? item)
    {
        item ??= SelectedModpack;
        if (item is null)
            return;

        var dir = ModpackPaths.GetFolder(_modpacksRoot, item.Manifest);
        var target = Path.Combine(dir, ModpackItemViewModel.CoverFileName);

        try
        {
            if (File.Exists(target))
                File.Delete(target);

            item.ReloadIcon();
            Status = "Обложка сброшена";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Не удалось сбросить обложку: {ex.Message}";
        }
    }

    private bool CanDelete() => !IsBusy && !GameRunning() && SelectedModpack is not null;

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private Task DeleteAsync(CancellationToken cancellationToken) => DeleteItemAsync(SelectedModpack, cancellationToken);

    /// <summary>A build cannot be moved while a game is running: its files are in use.</summary>
    private bool CanDeleteBuild(ModpackItemViewModel? item)
        => !IsBusy && !GameRunning() && item is not null;

    /// <summary>"Удалить" on a build card on the launch screen.</summary>
    [RelayCommand(CanExecute = nameof(CanDeleteBuild))]
    private Task DeleteBuildAsync(ModpackItemViewModel? item, CancellationToken cancellationToken)
        => DeleteItemAsync(item, cancellationToken);

    private async Task DeleteItemAsync(ModpackItemViewModel? item, CancellationToken cancellationToken)
    {
        if (item is null)
            return;

        IsBusy = true;
        Status = $"Перемещение «{item.Name}» в корзину...";

        try
        {
            // A linked folder belongs to the user: only the manifest holder is removed, the files stay where they are.
            if (item.Manifest.IsLinked)
            {
                var holder = ModpackManifest.ResolveFolder(_modpacksRoot, item.Manifest.FolderName);
                if (holder is null)
                {
                    Status = "Некорректная папка сборки";
                    return;
                }

                if (Directory.Exists(holder))
                    Directory.Delete(holder, recursive: true);

                Status = $"«{item.Name}» отвязана: файлы остались в {item.Manifest.SourcePath}";
                _logger.LogInformation("Сборка «{Name}» отвязана от папки {Path}", item.Name, item.Manifest.SourcePath);
                await RefreshAsync(cancellationToken).ConfigureAwait(true);
                return;
            }

            // Удаление — это перенос папки в корзину, а локальные миры перед ним упаковываются в zip.
            await _trash.MoveToTrashAsync(_modpacksRoot, item.Manifest, cancellationToken).ConfigureAwait(true);
            Status = $"«{item.Name}» перемещена в корзину. Миры сохранены в бэкап.";
            _logger.LogInformation("Сборка «{Name}» перемещена в корзину", item.Name);

            await RefreshAsync(cancellationToken).ConfigureAwait(true);
            if (IsTrashTab)
                await LoadTrashAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            Status = "Удаление отменено";
        }
        catch (Exception ex)
        {
            Status = $"Ошибка удаления: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>Locations the launcher owns under <c>%APPDATA%</c>.</summary>
public static class ModpackPaths
{
    public static string GetRootDirectory()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ".minelauncher",
            "modpacks");

    public static string GetFolder(string modpacksRoot, ModpackManifest manifest)
        => manifest.IsLinked
            ? manifest.SourcePath!
            : ModpackManifest.ResolveFolder(modpacksRoot, manifest.FolderName)
              ?? throw new InvalidOperationException("Некорректное имя папки сборки");
}
