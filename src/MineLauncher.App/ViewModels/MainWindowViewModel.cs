using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CmlLib.Core.Installers;
using MineLauncher.App.Services;
using MineLauncher.Core;
using MineLauncher.Core.Auth;
using MineLauncher.Core.Services;
using MineLauncher.Core.Settings;
using MineLauncher.Core.Skins;
using Velopack;

namespace MineLauncher.App.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    /// <summary>Microsoft tokens are refreshed ahead of time when they expire within this window.</summary>
    private static readonly TimeSpan RefreshWindow = TimeSpan.FromHours(1);

    private readonly MinecraftLaunchService _launchService;
    private readonly AccountStore _accountStore;
    private readonly OfflineAuthProvider _offlineAuth;
    private readonly MicrosoftAuthProvider _microsoftAuth;
    private readonly ElyAuthProvider _elyAuth;
    private readonly SkinService _skinService;
    private readonly FilePickerService _filePicker;
    private readonly ClipboardService _clipboard;
    private readonly UpdateService _updateService;
    private readonly SettingsViewModel _settings;
    private DateTimeOffset? _sessionStartedAt;
    private UpdateInfo? _pendingUpdate;
    private readonly LogsViewModel _logs;
    private readonly HashSet<string> _accountsRequiringRelogin = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Game processes started here; the launcher window comes back when every one of them exits.</summary>
    private readonly HashSet<int> _runningGames = new();

    /// <summary>True when the window is currently hidden/minimized because a game is running.</summary>
    private bool _windowStowedForGame;

    /// <summary>Debounce of the RAM picker: the launch screen writes the setting it shows.</summary>
    private CancellationTokenSource? _ramSaveCts;



    public MainWindowViewModel(
        MinecraftLaunchService launchService,
        AccountStore accountStore,
        OfflineAuthProvider offlineAuth,
        MicrosoftAuthProvider microsoftAuth,
        ElyAuthProvider elyAuth,
        SkinService skinService,
        FilePickerService filePicker,
        ClipboardService clipboard,
        UpdateService updateService,
        SettingsViewModel settings,
        LogsViewModel logs,
        ModpacksViewModel modpacks,
        ModsCatalogViewModel modsCatalog,
        ModDetailsViewModel modDetails)
    {
        ModDetails = modDetails;
        _launchService = launchService;
        _accountStore = accountStore;
        _offlineAuth = offlineAuth;
        _microsoftAuth = microsoftAuth;
        _elyAuth = elyAuth;
        _skinService = skinService;
        _filePicker = filePicker;
        _clipboard = clipboard;
        _updateService = updateService;
        _settings = settings;
        _logs = logs;

        Accounts.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasMultipleAccounts));
            OnPropertyChanged(nameof(HasAccounts));
        };
        Modpacks = modpacks;
        ModsCatalog = modsCatalog;

        // The catalog opens the details page; the page follows the catalog's target build.
        ModsCatalog.OpenDetails = card => ShowModDetails(card.ProjectId);
        ModsCatalog.OpenDetailsById = ShowModDetails;
        ModsCatalog.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ModsCatalogViewModel.SelectedModpack))
                ModDetails.UpdateTargetBuild();
        };

        ModDetails.Installed += (_, _) => ModsCatalog.RefreshInstalledCommand.Execute(null);
        ModDetails.BackRequested = () => IsModDetailsOpen = false;
        // A Modrinth link inside a description moves the same page instead of opening a browser tab.
        ModDetails.OpenProjectRequested = ShowModDetails;
        _maxRamMb = Math.Clamp(settings.MaxRamMb, 512, 32768);

        // The modpack and mods tabs launch with the account and RAM chosen on the launch tab.
        Modpacks.GetActiveAccount = () => SelectedAccount?.Account;
        Modpacks.GetMaxRamMb = () => MaxRamMb;
        Modpacks.ReportLaunchStatus = status => Status = status;
        Modpacks.GameStartedHandler = TrackGameStarted;
        Modpacks.GameRunning = () => IsGameRunning;
        Modpacks.OnModpackSelectionChanged = manifest => ModsCatalog.SetModpack(manifest);
        Modpacks.GetModpackFolder = manifest => ModpackPaths.GetFolder(_modpacksRoot, manifest);

        // The saved build is restored while the window is built; the catalog must follow it without
        // waiting for the user to open the modpacks tab (its first refresh raises this once).
        Modpacks.InitialSelectionLoaded += (_, manifest) => ModsCatalog.SetModpack(manifest);

        // The launch header names the active build and its memory: follow both from one place.
        Modpacks.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ModpacksViewModel.ActiveBuild) or nameof(ModpacksViewModel.HasAnyBuilds))
                OnPropertyChanged(nameof(LaunchSummary));
        };

        // The first refresh may already have finished before the event above was wired (the view model starts
        // it in its constructor): take whatever it selected, or the catalog stays empty until the tab is opened.
        ModsCatalog.SetModpack(Modpacks.SelectedModpack?.Manifest);

        ModsCatalog.GetModpackFolder = manifest => ModpackPaths.GetFolder(_modpacksRoot, manifest);

        _launchService.LogReceived += (_, line) => _logs.Append(line);
        _launchService.GameExited += OnGameExited;

        _speedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _speedTimer.Tick += (_, _) =>
        {
            if (!IsInstalling)
                return;

            var speed = NetworkMeter.SampleMbPerSecond();
            InstallSpeed = speed >= 0.1 ? $"{speed:0.0} МБ/с" : string.Empty;
        };

        // Every download of the launcher (a version, a loader, a modpack) shows up in the status bar.
        MinecraftLaunchService.ProgressHub.Changed += OnInstallProgressChanged;
        ApplyInstallProgress(MinecraftLaunchService.ProgressHub.Current);

        // The settings screen saves the same values the launch tab edits: keep them in sync right away.
        _settings.SettingsSaved += (_, saved) => MaxRamMb = Math.Clamp(saved.DefaultMaxRamMb, 512, 32768);

        // Picking a build on the launch screen also loads its content: the catalog scans the folder
        // of the open tab as soon as the build changes, which is what makes local files show up.
        Modpacks.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ModpacksViewModel.SelectedModpack))
                ModsCatalog.SetModpack(Modpacks.SelectedModpack?.Manifest);
        };

        InitializeAccountsAsync().SafeFireAndForget(SetErrorStatus);
        CheckForUpdatesSilentlyAsync().SafeFireAndForget(SetErrorStatus);
    }

    /// <summary>Quiet startup check: only fills the status bar text, never opens dialogs.</summary>
    private async Task CheckForUpdatesSilentlyAsync()
    {
        // Portables and dev builds cannot self-update: hide the controls instead of showing a red error.
        if (!IsUpdateConfigured)
        {
            UpdateStatus = string.Empty;
            HasUpdateError = false;
            IsUpdateAvailable = false;
            return;
        }

        var update = await _updateService.CheckAsync(CancellationToken.None).ConfigureAwait(true);

        if (update is null && _updateService.LastError is { Length: > 0 } error)
        {
            // A network failure is not "everything is up to date".
            UpdateStatus = $"Не удалось проверить обновления: {error}";
            HasUpdateError = true;
            IsUpdateAvailable = false;
            return;
        }

        var reason = _updateService.UnavailableReason;

        _pendingUpdate = update;
        UpdateStatus = update is null
            ? reason is { Length: > 0 } ? reason : "Обновлений нет"
            : $"Доступна версия {update.TargetFullRelease.Version}";

        HasUpdateError = update is null && reason is { Length: > 0 };
        IsUpdateAvailable = update is not null;
    }

    /// <summary>
    /// True when updates can actually run: a feed is configured and the launcher was installed by Velopack.
    /// A folder copy (portable, dev build) has no update controls and no red "not supported" in the status bar.
    /// </summary>
    public bool IsUpdateConfigured => _updateService.IsConfigured && _updateService.IsSupported;

    /// <summary>
    /// Возвращает запись «Что нового», если версия ещё не показывалась. Null — значит окно уже видели на этой
    /// версии. У 1.8.7 и старше поля «последняя показанная версия» нет, поэтому после обновления null тоже
    /// считается «не видели»: иначе окно не появилось бы как раз у тех, кто обновился.
    /// </summary>
    public ChangelogEntry? TakeWhatsNewEntry()
    {
        var seen = _settings.LastSeenVersion;
        var current = LauncherVersion.Short;

        if (string.Equals(seen, current, StringComparison.OrdinalIgnoreCase))
            return null;

        return Changelog.Find(current);
    }

    /// <summary>Запоминает текущую версию, чтобы «Что нового» не открывалось на каждом запуске.</summary>
    public Task RememberCurrentVersionAsync(CancellationToken cancellationToken = default)
        => _settings.RememberVersionAsync(LauncherVersion.Short, cancellationToken);

    /// <summary>Окно создаёт MainWindow: вьюмодель не знает про окна, она только просит показать историю.</summary>
    public Func<Task>? ShowChangelogRequested { get; set; }

    /// <summary>Кнопка «Что нового» в сайдбаре: вся история изменений.</summary>
    [RelayCommand]
    private Task ShowChangelogAsync() => ShowChangelogRequested?.Invoke() ?? Task.CompletedTask;

    private readonly string _modpacksRoot = ModpackPaths.GetRootDirectory();

    public ModpacksViewModel Modpacks { get; }

    // ---------- Install progress (status bar) ----------

    /// <summary>Raised on a worker thread; the snapshot is copied into the properties on the UI thread.</summary>
    private void OnInstallProgressChanged(object? sender, InstallProgressSnapshot snapshot)
        => Dispatcher.UIThread.Post(() => ApplyInstallProgress(snapshot), DispatcherPriority.Background);

    private void ApplyInstallProgress(InstallProgressSnapshot snapshot)
    {
        IsInstalling = snapshot.IsActive;
        InstallSummary = snapshot.Summary;
        InstallPercent = snapshot.OverallPercent;
        InstallEta = snapshot.Eta;

        if (snapshot.IsActive)
        {
            if (!_speedTimer.IsEnabled)
            {
                // Rebase the measurement window: the first second of an install is not "slow", it is empty.
                NetworkMeter.SampleMbPerSecond();
                _speedTimer.Start();
            }
        }
        else
        {
            _speedTimer.Stop();
            InstallSpeed = string.Empty;
            InstallEta = string.Empty;
        }
    }

    /// <summary>True while CmlLib is downloading something: the status bar shows a bar and the details.</summary>
    [ObservableProperty]
    private bool _isInstalling;

    /// <summary>One line: "Minecraft 1.21.11: Скачивание · 12/340 · client.jar".</summary>
    [ObservableProperty]
    private string _installSummary = string.Empty;

    [ObservableProperty]
    private double _installPercent;

    /// <summary>"12,3 МБ/с" while a download runs; empty otherwise.</summary>
    [ObservableProperty]
    private string _installSpeed = string.Empty;

    /// <summary>"~2 мин" while a download runs; empty otherwise.</summary>
    [ObservableProperty]
    private string _installEta = string.Empty;

    /// <summary>Ticks once a second while installing, so the speed stays fresh between file events.</summary>
    private readonly DispatcherTimer _speedTimer;

    public ModsCatalogViewModel ModsCatalog { get; }

    public ModDetailsViewModel ModDetails { get; }

    /// <summary>Raised after the game process started, so the window can hide itself per the settings.</summary>
    public event EventHandler? GameStarted;

    /// <summary>Raised when the last launched game process exited: the window shows itself again.</summary>
    public event EventHandler? GameExited;

    /// <summary>True while at least one launched game process is alive.</summary>
    public bool IsGameRunning => _runningGames.Count > 0;

    /// <summary>Raised when <see cref="IsGameRunning"/> flips, so command states can be re-evaluated.</summary>
    private void RaiseGameRunningChanged()
    {
        RunBlocking = IsGameRunning;
        OnPropertyChanged(nameof(IsGameRunning));
        Modpacks.PlayBuildCommand.NotifyCanExecuteChanged();
        Modpacks.DeleteCommand.NotifyCanExecuteChanged();
        Modpacks.DeleteBuildCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Registers a started game process and asks the window to get out of the way.</summary>
    private void TrackGameStarted(int processId)
    {
        if (processId <= 0)
            return;

        // A process that crashed before this callback ran has already raised Exited (and the window was never
        // stowed). Adding its PID now would hide the launcher for a game that is already gone, with no exit
        // event left to bring it back.
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
                return;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return;
        }

        _sessionStartedAt ??= DateTimeOffset.UtcNow;
        _runningGames.Add(processId);
        _windowStowedForGame = true;

        // A new launch starts with a clean slate: the previous crash card belongs to the previous process.
        HasCrash = false;
        CrashTail = string.Empty;
        CrashReportPath = null;

        // The game owns the machine now: no UI-thread log flushes and a lower CPU priority for the launcher.
        _logs.SetUiActive(false);
        ApplyLauncherPriority(belowNormal: true);

        RaiseGameRunningChanged();
        GameStarted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Runs on the process-exit thread: the collection and the window belong to the UI thread.</summary>
    private void OnGameExited(object? sender, GameExitedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            Status = e.ExitCode == 0
                ? "Игра закрыта"
                : $"Игра закрыта (код {e.ExitCode}), подробности — в логах";
            IsBusy = false;

            if (e.ExitCode != 0)
                _ = CaptureCrashAsync(e.ExitCode);

            _runningGames.Remove(e.ProcessId);
            if (_runningGames.Count > 0)
                return;

            FinishSession();

            // The game is gone: the launcher may use the UI thread and normal priority again.
            _logs.SetUiActive(true);
            ApplyLauncherPriority(belowNormal: false);

            if (_pendingUpdate is { } pending)
            {
                UpdateStatus = $"Доступна версия {pending.TargetFullRelease.Version}. Нажмите «Обновления», когда закончите.";
                IsUpdateAvailable = true;
            }

            if (!_windowStowedForGame)
                return;

            _windowStowedForGame = false;
            RaiseGameRunningChanged();
            GameExited?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>Adds the finished session to the playtime statistics; a no-op when no session was tracked.</summary>
    private void FinishSession()
    {
        if (_sessionStartedAt is not { } started)
            return;

        _sessionStartedAt = null;
        _settings.RecordSessionAsync(DateTimeOffset.UtcNow - started)
            .SafeFireAndForget(SetErrorStatus);
    }

    /// <summary>
    /// Raised when a .mrpack is dropped on the window: the window switches to the modpacks screen and
    /// starts the regular import flow, so drag &amp; drop and the "Импорт" button share one code path.
    /// </summary>
    public void ImportMrpack(string path)
    {
        CurrentSection = "modpacks";
        Modpacks.ImportFileAsync(path).SafeFireAndForget(SetErrorStatus);
    }

    public Action? HideWindowRequested { get; set; }

    public SettingsViewModel Settings => _settings;

    public LogsViewModel Logs => _logs;



    /// <summary>Human readable launcher version shown in the sidebar.</summary>
    public string Version => typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    public ObservableCollection<AccountItemViewModel> Accounts { get; } = new();

    // ---------- Navigation ----------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLaunchSection))]
    [NotifyPropertyChangedFor(nameof(IsLaunchSectionActive))]
    [NotifyPropertyChangedFor(nameof(IsModpacksSection))]
    [NotifyPropertyChangedFor(nameof(IsModpacksSectionActive))]
    [NotifyPropertyChangedFor(nameof(IsModsSection))]
    [NotifyPropertyChangedFor(nameof(IsModsSectionActive))]
    [NotifyPropertyChangedFor(nameof(IsSettingsSection))]
    [NotifyPropertyChangedFor(nameof(IsSettingsSectionActive))]
    [NotifyPropertyChangedFor(nameof(IsLogsSection))]
    [NotifyPropertyChangedFor(nameof(IsLogsSectionActive))]
    [NotifyPropertyChangedFor(nameof(SelectedSection))]
    private string _currentSection = "launch";

    partial void OnCurrentSectionChanged(string value)
    {
        // The catalog is lazy: its first open starts the category request and the folder scan.
        if (string.Equals(value, "mods", StringComparison.Ordinal))
            ModsCatalog.Activate();
    }

    /// <summary>True while the mods area shows a project page instead of the search list.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedSection))]
    private bool _isModDetailsOpen;

    private void ShowModDetails(string projectId)
    {
        IsModDetailsOpen = true;
        CurrentSection = "mods";
        ModDetails.LoadAsync(projectId).SafeFireAndForget(SetErrorStatus);
    }

    [RelayCommand]
    private void CloseModDetails() => IsModDetailsOpen = false;

    /// <summary>ContentControl target: one view per section, switched without rebuilding the others.</summary>
    public object SelectedSection => CurrentSection switch
    {
        "modpacks" => Modpacks,
        "mods" => IsModDetailsOpen ? ModDetails : ModsCatalog,
        "logs" => Logs,
        "settings" => Settings,
        _ => this
    };

    // Visibility and the "active" nav class are separate: a style binding cannot be multi-bound.
    public bool IsLaunchSectionActive => IsLaunchSection;

    public bool IsModpacksSectionActive => IsModpacksSection;

    public bool IsModsSectionActive => IsModsSection;

    public bool IsSettingsSectionActive => IsSettingsSection;

    public bool IsLogsSectionActive => IsLogsSection;

    public bool IsLaunchSection => CurrentSection == "launch";

    public bool IsModpacksSection => CurrentSection == "modpacks";

    public bool IsModsSection => CurrentSection == "mods";

    public bool IsSettingsSection => CurrentSection == "settings";

    public bool IsLogsSection => CurrentSection == "logs";

    [RelayCommand]
    private void Navigate(string? section)
    {
        if (string.IsNullOrWhiteSpace(section))
            return;

        CurrentSection = section;
    }

    // ---------- Launch screen header ----------

    /// <summary>Greeting of the launch screen: time of day plus the signed-in player.</summary>
    public string GreetingTitle
    {
        get
        {
            var greeting = DateTime.Now.Hour switch
            {
                < 5 => "Доброй ночи",
                < 12 => "Доброе утро",
                < 18 => "Добрый день",
                _ => "Добрый вечер"
            };

            var name = SelectedAccount?.Account.Username;
            return string.IsNullOrWhiteSpace(name) ? greeting : $"{greeting}, {name}";
        }
    }

    /// <summary>One line under the greeting: what is ready to launch and how much memory it gets.</summary>
    public string LaunchSummary
    {
        get
        {
            var build = Modpacks.ActiveBuild;
            return build is null
                ? "Сборки пока нет — создайте её, чтобы начать."
                : $"{build.Name} готова к запуску. {MaxRamMb} МБ выделено.";
        }
    }

    /// <summary>App bar search: filters the builds on the launch screen and, on Enter, the Modrinth catalog.</summary>
    [ObservableProperty]
    private string _launcherSearch = string.Empty;

    partial void OnLauncherSearchChanged(string value) => Modpacks.BuildFilter = value;

    /// <summary>
    /// App bar search is deliberately local: it only filters the builds the user already has and never
    /// redirects to the Modrinth catalog. Enter just brings the filtered list into view.
    /// </summary>
    public void SearchCatalog(string? query)
    {
        var text = query?.Trim() ?? string.Empty;
        Modpacks.BuildFilter = text;
        CurrentSection = "launch";

        Status = text.Length == 0
            ? string.Empty
            : Modpacks.FilteredLaunchCards.Count > 0
                ? $"Найдено сборок: {Modpacks.FilteredLaunchCards.Count}"
                : "По вашим сборкам ничего не найдено";
    }


    // ---------- Skin ----------

    [ObservableProperty]
    private Bitmap? _accountAvatar;

    [ObservableProperty]
    private bool _canChangeSkin;

    [ObservableProperty]
    private string _skinHint = "Скин недоступен";

    /// <summary>True when the skin is managed on the provider's website (Ely.by) instead of the launcher.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SkinButtonLabel))]
    private bool _hasSkinWebPage;



    /// <summary>The label follows the provider: upload in the launcher or a jump to the site page.</summary>
    public string SkinButtonLabel => HasSkinWebPage ? "Сменить скин на Ely" : "Сменить скин";

    [ObservableProperty]
    private string _skinVariantLabel = "Classic";

    public IReadOnlyList<string> SkinVariants { get; } = new[] { "Classic", "Slim" };

    // ---------- Updates ----------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateStatusDisplay))]
    private string _updateStatus = "Обновления: проверяются при запуске";

    /// <summary>Set by the update flows: a newer release was found and is being fetched.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdate))]
    [NotifyPropertyChangedFor(nameof(UpdateUpToDate))]
    [NotifyPropertyChangedFor(nameof(UpdateGlyph))]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    private bool _isUpdateAvailable;

    /// <summary>Set when a check could not run (offline, placeholder feed, portable build).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdate))]
    [NotifyPropertyChangedFor(nameof(UpdateUpToDate))]
    [NotifyPropertyChangedFor(nameof(UpdateFailed))]
    [NotifyPropertyChangedFor(nameof(UpdateGlyph))]
    private bool _hasUpdateError;

    public bool HasUpdate => IsUpdateAvailable;

    public bool UpdateUpToDate => !HasUpdate && !HasUpdateError;

    public bool UpdateFailed => HasUpdateError;

    /// <summary>The small glyph of the status bar: arrow for an update, cross for a failure, tick when current.</summary>
    public string UpdateGlyph => HasUpdate ? "\u2191" : HasUpdateError ? "\u2715" : "\u2713";

    /// <summary>The sidebar never shows an empty hint when updates are not configured in a dev build.</summary>
    public string UpdateStatusDisplay => string.IsNullOrWhiteSpace(UpdateStatus) ? "Проверить вручную" : UpdateStatus;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    private bool _isCheckingUpdates;

    private bool CanCheckUpdates() => !IsCheckingUpdates;

    private bool CanInstallUpdate() => !IsCheckingUpdates && _pendingUpdate is not null;

    /// <summary>
    /// Checks the feed only. Finding an update is a report, never a download-and-relaunch: the user decides
    /// when the launcher restarts, and a running game is never interrupted.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCheckUpdates))]
    private async Task CheckForUpdatesAsync()
    {
        IsCheckingUpdates = true;
        UpdateStatus = "Проверка обновлений...";
        HasUpdateError = false;

        try
        {
            var update = await _updateService.CheckAsync(CancellationToken.None).ConfigureAwait(true);

            if (update is null)
            {
                if (_updateService.LastError is { Length: > 0 } error)
                {
                    UpdateStatus = $"Не удалось проверить обновления: {error}";
                    HasUpdateError = true;
                    IsUpdateAvailable = false;
                    return;
                }

                var reason = _updateService.UnavailableReason;
                UpdateStatus = _updateService.UnsupportedOrDefault();
                HasUpdateError = reason is { Length: > 0 };
                IsUpdateAvailable = false;

                // A real "no update" answer clears a pending one; a network failure keeps it for the next check.
                if (_updateService.IsSupported)
                    _pendingUpdate = null;

                InstallUpdateCommand.NotifyCanExecuteChanged();
                return;
            }

            _pendingUpdate = update;
            IsUpdateAvailable = true;
            HasUpdateError = false;
            InstallUpdateCommand.NotifyCanExecuteChanged();

            UpdateStatus = IsGameRunning
                ? $"Доступна версия {update.TargetFullRelease.Version}. Установим после выхода из игры."
                : $"Доступна версия {update.TargetFullRelease.Version}. Нажмите «Обновления», чтобы установить.";
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    /// <summary>Second click on the update card: download the announced version and restart into it.</summary>
    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task InstallUpdateAsync()
    {
        var update = _pendingUpdate;
        if (update is null)
            return;

        if (IsGameRunning)
        {
            UpdateStatus = $"Доступна версия {update.TargetFullRelease.Version}. Установим после выхода из игры.";
            return;
        }

        IsCheckingUpdates = true;
        UpdateStatus = $"Скачивание версии {update.TargetFullRelease.Version}...";

        try
        {
            var progress = new Progress<int>(p => UpdateStatus = $"Загрузка обновления: {p}%");
            var error = await _updateService
                .DownloadAndApplyAsync(update, progress, CancellationToken.None)
                .ConfigureAwait(true);

            if (error is not null)
            {
                HasUpdateError = true;
                UpdateStatus = error;
                return;
            }

            UpdateStatus = "Обновление установлено, лаунчер перезапускается...";
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    /// <summary>The sidebar card: check first, install on the next click once a version is known.</summary>
    [RelayCommand]
    private async Task UpdateActionAsync()
    {
        if (IsCheckingUpdates)
            return;

        if (_pendingUpdate is not null)
        {
            await InstallUpdateAsync().ConfigureAwait(true);
            return;
        }

        await CheckForUpdatesAsync().ConfigureAwait(true);
    }

    /// <summary>Offline accounts render Steve, Ely/Microsoft show their real skin when the service answers.</summary>
    private async Task RefreshSkinAsync()
    {
        var item = SelectedAccount;
        var account = item?.Account;

        AccountAvatar = null;
        if (account is null)
        {
            CanChangeSkin = false;
            HasSkinWebPage = false;
            SkinHint = "Нет активного аккаунта";
            return;
        }

        var provider = _skinService.GetProvider(account);
        CanChangeSkin = provider.CanUpload;
        HasSkinWebPage = !provider.CanUpload && !string.IsNullOrWhiteSpace(provider.ProfilePageUrl);
        SkinHint = provider.UploadHint ?? "Можно загрузить свой скин";

        var png = await _skinService.GetSkinPngAsync(account, CancellationToken.None).ConfigureAwait(true);

        // The user may have switched accounts while the skin was downloading: a late answer must not
        // repaint the avatar of the account that is selected now.
        if (!string.Equals(SelectedAccount?.Id, account.Id, StringComparison.Ordinal))
            return;

        AccountAvatar = png is null ? null : LoadBitmap(await _skinService.GetHeadAvatarAsync(account, 64).ConfigureAwait(true));
    }

    /// <summary>Opens a web page in the default browser. Returns false when there is no page or it cannot start.</summary>
    public static bool OpenWebPage(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        // Only real web pages: a description must not hand "file:", "javascript:" or another scheme to the shell.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Modrinth modpack catalog in the default browser (no .mrpack download API exists).</summary>
    public const string ModrinthPacksUrl = "https://modrinth.com/discover/modpacks";

    [RelayCommand]
    private void OpenModrinthPacks()
    {
        Status = OpenWebPage(ModrinthPacksUrl)
            ? "Открыт Modrinth: скачайте .mrpack и перетащите его в окно лаунчера"
            : $"Не удалось открыть браузер: {ModrinthPacksUrl}";
    }

    private static Bitmap? LoadBitmap(byte[]? png)
    {
        if (png is null)
            return null;

        try
        {
            using var stream = new MemoryStream(png);
            return new Bitmap(stream);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    [RelayCommand]
    private async Task ChangeSkinAsync()
    {
        var item = SelectedAccount;
        if (item is null)
            return;

        var provider = _skinService.GetProvider(item.Account);
        if (!provider.CanUpload)
        {
            // No launcher-side upload for this provider: hand over to its website (Ely.by).
            if (OpenWebPage(provider.ProfilePageUrl))
                Status = $"Открыта страница скина: {provider.ProfilePageUrl}";
            else
                Status = provider.UploadHint ?? "Загрузка скина недоступна";

            return;
        }

        var path = await _filePicker.PickSkinPngAsync().ConfigureAwait(true);
        if (path is null)
            return;

        byte[] png;
        try
        {
            png = await File.ReadAllBytesAsync(path).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Не удалось прочитать файл: {ex.Message}";
            return;
        }

        if (!SkinImageValidator.IsValid(png, out var width, out var height, out var validationError))
        {
            Status = validationError ?? "Некорректный файл скина";
            return;
        }

        IsBusy = true;
        Status = $"Загрузка скина {width}×{height}...";
        try
        {
            var variant = SkinVariantLabel == "Slim" ? SkinVariant.Slim : SkinVariant.Classic;
            var result = await provider.UploadSkinAsync(item.Account, png, variant, CancellationToken.None).ConfigureAwait(true);
            if (!result.Success)
            {
                Status = result.Error ?? "Не удалось загрузить скин";
                return;
            }

            _skinService.Invalidate(item.Id);
            Status = "Скин обновлён";
            await RefreshSkinAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteAccountCommand))]
    private AccountItemViewModel? _selectedAccount;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddOfflineAccountCommand))]
    private bool _isAddAccountPanelOpen;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddOfflineAccountCommand))]
    private string _newAccountUsername = string.Empty;

    [ObservableProperty]
    private int _maxRamMb = 4096;

    [ObservableProperty]
    private string _status = "Готово";

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteAccountCommand))]
    private bool _isBusy;

    /// <summary>
    /// Keeps the heavy commands disabled while the game runs: the launcher must not install or delete
    /// into folders the running game is using.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteAccountCommand))]
    private bool _runBlocking;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoginMicrosoftCommand))]
    [NotifyCanExecuteChangedFor(nameof(LoginElyCommand))]
    private bool _isSigningIn;

    /// <summary>True while <see cref="DragDropImportHint"/> should be shown on the launch screen.</summary>
    [ObservableProperty]
    private bool _isDraggingModpack;

    /// <summary>Shown while a .mrpack is dragged over the window.</summary>
    public string DragDropImportHint => "Отпустите .mrpack — импорт модпака начнётся автоматически";

    [ObservableProperty]
    private bool _activeAccountRequiresRelogin;

    [ObservableProperty]
    private string _reloginMessage = "Требуется повторный вход";

    public bool IsElyConfigured => _elyAuth.IsConfigured;

    /// <summary>Tooltip of the Ely.by button: what is missing, including the redirect URI to register.</summary>
    public string ElyButtonHint => _elyAuth.ConfigurationHint
        ?? "Откроется браузер. Редирект должен быть зарегистрирован в кабинете Ely.by: " + _elyAuth.RedirectUri;

    // ---------- Accounts ----------

    public bool HasMultipleAccounts => Accounts.Count > 1;

    public bool HasAccounts => Accounts.Count > 0;

    [ObservableProperty]
    private bool _isAccountsOpen;

    [RelayCommand]
    private void OpenAccounts() => IsAccountsOpen = true;

    [RelayCommand]
    private void CloseAccounts() => IsAccountsOpen = false;

    private async Task InitializeAccountsAsync()
    {
        await _accountStore.LoadAsync().ConfigureAwait(true);

        Accounts.Clear();
        foreach (var account in _accountStore.GetAll())
            Accounts.Add(CreateItem(account));

        var active = _accountStore.GetActive();
        SelectedAccount = active is null
            ? Accounts.FirstOrDefault()
            : Accounts.FirstOrDefault(a => a.Id == active.Id) ?? Accounts.FirstOrDefault();

        if (Accounts.Count == 0)
        {
            Status = "Нет аккаунтов. Создайте офлайн-аккаунт или войдите через Microsoft/Ely.by.";
            IsAddAccountPanelOpen = true;
            return;
        }

        await RefreshActiveAccountAsync().ConfigureAwait(true);
    }

    private AccountItemViewModel CreateItem(StoredAccount account)
        => new(account, ProviderDisplayName(account.ProviderId), _accountsRequiringRelogin.Contains(account.Id));

    private string ProviderDisplayName(string providerId) => providerId switch
    {
        "microsoft" => _microsoftAuth.DisplayName,
        "offline" => _offlineAuth.DisplayName,
        "ely" => _elyAuth.DisplayName,
        _ => providerId
    };

    partial void OnSelectedAccountChanged(AccountItemViewModel? value)
    {
        ActiveAccountRequiresRelogin = value?.RequiresRelogin ?? false;
        OnPropertyChanged(nameof(GreetingTitle));
            if (value is not null)
                ReloginMessage = $"Требуется повторный вход через {ProviderDisplayName(value.Account.ProviderId)}";

            // "Играть" requires an account; its CanExecute is not re-evaluated by the property itself.
            Modpacks.PlayBuildCommand.NotifyCanExecuteChanged();

            RefreshSkinAsync().SafeFireAndForget(SetErrorStatus);

        if (value is null)
            return;

        SetActiveAccountAsync(value.Id).SafeFireAndForget(SetErrorStatus);
    }

    private async Task SetActiveAccountAsync(string id)
    {
        await _accountStore.SetActiveAsync(id).ConfigureAwait(true);
    }

    /// <summary>Silently renews the active account when its token is close to expiry.</summary>
    private async Task RefreshActiveAccountAsync()
    {
        var item = SelectedAccount;
        if (item is null)
            return;

        var account = item.Account;
        var isMicrosoft = string.Equals(account.ProviderId, "microsoft", StringComparison.OrdinalIgnoreCase);
        var isEly = string.Equals(account.ProviderId, "ely", StringComparison.OrdinalIgnoreCase);
        if (!isMicrosoft && !isEly)
            return;

        var needsRefresh = isMicrosoft
            ? account.ExpiresAt is null || account.ExpiresAt - DateTimeOffset.UtcNow < RefreshWindow
            : ElyAuthProvider.NeedsRefresh(account);
        if (!needsRefresh && !item.RequiresRelogin)
            return;

        var providerName = isMicrosoft ? "Microsoft" : _elyAuth.DisplayName;

        try
        {
            Status = $"Обновление сессии {providerName}...";
            var auth = isMicrosoft ? (IAuthProvider)_microsoftAuth : _elyAuth;
            var result = await auth.RefreshAsync(account, CancellationToken.None).ConfigureAwait(true);
            if (result is { Success: true, Account: { } refreshed })
            {
                _accountsRequiringRelogin.Remove(account.Id);
                await _accountStore.UpdateAsync(refreshed).ConfigureAwait(true);
                ReplaceItem(refreshed);
                Status = $"Сессия {providerName} обновлена";
            }
            else
            {
                MarkRequiresRelogin(item, providerName);
            }
        }
        catch (Exception ex)
        {
            MarkRequiresRelogin(item, providerName);
            Status = $"Не удалось обновить сессию: {ex.Message}";
        }
    }

    private void MarkRequiresRelogin(AccountItemViewModel item, string? providerName = null)
    {
        _accountsRequiringRelogin.Add(item.Id);
        item.RequiresRelogin = true;

        if (ReferenceEquals(item, SelectedAccount))
        {
            ActiveAccountRequiresRelogin = true;
            ReloginMessage = $"Требуется повторный вход через {providerName ?? ProviderDisplayName(item.Account.ProviderId)}";
        }

        Status = $"Требуется повторный вход через {providerName ?? ProviderDisplayName(item.Account.ProviderId)} ({item.Account.Username})";
    }

    private void ReplaceItem(StoredAccount account)
    {
        for (var i = 0; i < Accounts.Count; i++)
        {
            if (Accounts[i].Id != account.Id)
                continue;

            var item = CreateItem(account);
            var wasSelected = ReferenceEquals(Accounts[i], SelectedAccount);
            Accounts[i] = item;
            if (wasSelected)
                SelectedAccount = item;

            return;
        }
    }

    [RelayCommand]
    private void OpenAddAccountPanel()
    {
        NewAccountUsername = string.Empty;
        IsAddAccountPanelOpen = true;
    }

    [RelayCommand]
    private void CancelAddAccount()
    {
        IsAddAccountPanelOpen = false;
        NewAccountUsername = string.Empty;
    }

    private bool CanAddOfflineAccount() => OfflineAuthProvider.IsValidUsername(NewAccountUsername, out _);

    [RelayCommand(CanExecute = nameof(CanAddOfflineAccount))]
    private async Task AddOfflineAccountAsync()
    {
        var result = await _offlineAuth.LoginWithUsernameAsync(NewAccountUsername).ConfigureAwait(true);
        if (!result.Success || result.Account is null)
        {
            Status = result.Error ?? "Не удалось создать аккаунт";
            return;
        }

        await _accountStore.AddAsync(result.Account).ConfigureAwait(true);

        var item = CreateItem(result.Account);
        Accounts.Add(item);
        SelectedAccount = item;

        IsAddAccountPanelOpen = false;
        NewAccountUsername = string.Empty;
        Status = $"Аккаунт {result.Account.Username} добавлен";
    }

    private bool CanDeleteAccount() => SelectedAccount is not null && !IsBusy && !RunBlocking;

    [RelayCommand(CanExecute = nameof(CanDeleteAccount))]
    private async Task DeleteAccountAsync()
    {
        var item = SelectedAccount;
        if (item is null)
            return;

        // The selected account is the one that is currently active, so it can go away while deleting.
        ActiveAccountRequiresRelogin = false;

        await _accountStore.RemoveAsync(item.Id).ConfigureAwait(true);
        _accountsRequiringRelogin.Remove(item.Id);

        var index = Accounts.IndexOf(item);
        Accounts.Remove(item);
        SelectedAccount = Accounts.Count == 0
            ? null
            : Accounts[Math.Clamp(index, 0, Accounts.Count - 1)];

        Status = $"Аккаунт {item.Account.Username} удалён";

        if (Accounts.Count == 0)
        {
            Status = "Нет аккаунтов. Создайте офлайн-аккаунт или войдите через Microsoft/Ely.by.";
            IsAddAccountPanelOpen = true;
        }
    }

    private bool CanLoginMicrosoft() => !IsSigningIn && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanLoginMicrosoft))]
    private async Task LoginMicrosoftAsync()
    {
        IsSigningIn = true;
        Status = "Вход через Microsoft: завершите вход в открывшемся браузере";

        try
        {
            var result = await _microsoftAuth.LoginAsync(CancellationToken.None).ConfigureAwait(true);
            if (!result.Success || result.Account is null)
            {
                Status = result.Error ?? "Не удалось войти через Microsoft";
                return;
            }

            await AddLoginResultAsync(result.Account, "Microsoft").ConfigureAwait(true);
        }
        finally
        {
            IsSigningIn = false;
        }
    }

    /// <summary>Stores a freshly logged in account; a re-login of the same profile replaces the old entry.</summary>
    private async Task AddLoginResultAsync(StoredAccount account, string providerName)
    {
        var duplicate = Accounts.FirstOrDefault(a =>
            string.Equals(a.Account.ProviderId, account.ProviderId, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(account.Uuid)
                ? string.Equals(a.Account.Username, account.Username, StringComparison.OrdinalIgnoreCase)
                : !string.IsNullOrWhiteSpace(a.Account.Uuid) &&
                  string.Equals(a.Account.Uuid, account.Uuid, StringComparison.OrdinalIgnoreCase)));

        if (duplicate is not null)
        {
            await _accountStore.RemoveAsync(duplicate.Id).ConfigureAwait(true);
            Accounts.Remove(duplicate);
        }

        _accountsRequiringRelogin.Remove(account.Id);
        await _accountStore.AddAsync(account).ConfigureAwait(true);

        var item = CreateItem(account);
        Accounts.Add(item);
        SelectedAccount = item;
        IsAddAccountPanelOpen = false;
        Status = $"Выполнен вход: {providerName} · {account.Username}";
    }

    private bool CanLoginEly() => !IsSigningIn && !IsBusy && IsElyConfigured;

    [RelayCommand(CanExecute = nameof(CanLoginEly))]
    private async Task LoginElyAsync()
    {
        if (!IsElyConfigured)
        {
            Status = ElyButtonHint;
            return;
        }

        IsSigningIn = true;
        Status = "Вход через Ely.by: завершите вход в открывшемся браузере";

        try
        {
            var result = await _elyAuth.LoginAsync(CancellationToken.None).ConfigureAwait(true);
            if (!result.Success || result.Account is null)
            {
                Status = result.Error ?? "Не удалось войти через Ely.by";
                return;
            }

            await AddLoginResultAsync(result.Account, "Ely.by").ConfigureAwait(true);
        }
        finally
        {
            IsSigningIn = false;
        }
    }

    // ---------- Search ----------

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearSearchCommand))]
    private string _searchQuery = string.Empty;

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchQuery));
        ClearSearchCommand.NotifyCanExecuteChanged();
    }

    private bool CanClearSearch() => HasSearchQuery;

    /// <summary>Clears the box and puts the keyboard back into it.</summary>
    [RelayCommand(CanExecute = nameof(CanClearSearch))]
    private void ClearSearch() => SearchQuery = string.Empty;

    partial void OnMaxRamMbChanged(int value)
    {
        OnPropertyChanged(nameof(LaunchSummary));

        // The RAM picker is the same setting as "DefaultMaxRamMb" on the settings screen.
        if (_settings.MaxRamMb != value)
            _settings.MaxRamMb = value;

        // Persist it: a value picked on the launch screen used to survive only until the launcher closed.
        _ramSaveCts?.Cancel();
        _ramSaveCts?.Dispose();
        _ramSaveCts = new CancellationTokenSource();
        PersistRamAsync(value, _ramSaveCts.Token).SafeFireAndForget(SetErrorStatus);
    }

    private async Task PersistRamAsync(int value, CancellationToken cancellationToken)
    {
        try
        {
            // Debounce: dragging the picker must not rewrite launcher.json on every step.
            await Task.Delay(700, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await _settings.PersistRamAsync(value, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// While a game runs the launcher steps out of its way: below-normal CPU priority, no log flushes.
    /// The priority is restored when the last game process exits.
    /// </summary>
    private static void ApplyLauncherPriority(bool belowNormal)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            self.PriorityClass = belowNormal ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // A restricted process keeps its priority; the game still runs.
        }
    }

    // ---------- Крэш-репорт ----------

    [ObservableProperty]
    private bool _hasCrash;

    [ObservableProperty]
    private string _crashTitle = string.Empty;

    [ObservableProperty]
    private string _crashTail = string.Empty;

    [ObservableProperty]
    private string? _crashReportPath;

    /// <summary>
    /// A non-zero exit code is the normal way Minecraft reports a crash. The newest report (or the tail of
    /// latest.log) is shown on the launch screen, so the user gets a reason instead of just "код 1".
    /// </summary>
    private async Task CaptureCrashAsync(int exitCode)
    {
        var gameDir = Modpacks.LastGameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return;

        var (reportPath, tail) = await Task.Run(() => ReadCrash(gameDir)).ConfigureAwait(true);
        var build = string.IsNullOrWhiteSpace(Modpacks.LastBuildName) ? string.Empty : $" · {Modpacks.LastBuildName}";
        CrashTitle = $"Игра завершилась с кодом {exitCode}{build}";
        CrashReportPath = await Task.Run(() => SaveCrashBundle(CrashTitle, reportPath, tail)).ConfigureAwait(true)
                          ?? reportPath;
        CrashTail = tail;
        HasCrash = true;
    }

    /// <summary>
    /// Сохраняет готовый файл отчёта в %APPDATA%\MineLauncher\crashes: его можно отправить другу одним
    /// файлом, даже если папка сборки удалена или отчёт лежит в crash-reports только у игры.
    /// </summary>
    private static string? SaveCrashBundle(string title, string? reportPath, string tail)
    {
        try
        {
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "MineLauncher",
                "crashes");
            Directory.CreateDirectory(root);

            var content = new System.Text.StringBuilder()
                .AppendLine(title)
                .AppendLine(new string('-', 48))
                .AppendLine();

            if (reportPath is { Length: > 0 } && File.Exists(reportPath))
                content.AppendLine(File.ReadAllText(reportPath));
            else
                content.AppendLine(tail);

            var path = Path.Combine(root, $"{DateTime.Now:yyyyMMdd-HHmmss}-crash.txt");
            File.WriteAllText(path, content.ToString());

            // Старые отчёты не храним бесконечно: последние 20 достаточно.
            foreach (var old in new DirectoryInfo(root)
                         .GetFiles("*.txt")
                         .OrderByDescending(file => file.LastWriteTimeUtc)
                         .Skip(20))
            {
                try
                {
                    old.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static (string? ReportPath, string Tail) ReadCrash(string gameDir)
    {
        string? report = null;
        try
        {
            var reports = Path.Combine(gameDir, "crash-reports");
            if (Directory.Exists(reports))
            {
                report = new DirectoryInfo(reports)
                    .GetFiles("*.txt")
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .FirstOrDefault()?.FullName;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var log = report ?? Path.Combine(gameDir, "logs", "latest.log");
        return (report, ReadTail(log, 30));
    }

    /// <summary>Tail of a file without loading a 50 MB log into memory.</summary>
    private static string ReadTail(string path, int lines)
    {
        try
        {
            if (!File.Exists(path))
                return string.Empty;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int maxBytes = 64 * 1024;
            stream.Seek(Math.Max(0, stream.Length - maxBytes), SeekOrigin.Begin);

            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd().Replace("\r\n", "\n").Split('\n');
            return string.Join(Environment.NewLine, text.TakeLast(lines));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    [RelayCommand]
    private void OpenCrashReport()
    {
        if (CrashReportPath is { Length: > 0 } path && File.Exists(path))
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
            }
        }

        OpenCrashFolder();
    }

    [RelayCommand]
    private void OpenCrashFolder()
    {
        var directory = CrashReportPath is { Length: > 0 } path ? Path.GetDirectoryName(path) : null;
        if (directory is null && Modpacks.LastGameDirectory is { Length: > 0 } game)
        {
            var reports = Path.Combine(game, "crash-reports");
            directory = Directory.Exists(reports) ? reports : game;
        }

        if (directory is null || !Directory.Exists(directory))
        {
            Status = "Папка с отчётом не найдена";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Status = $"Не удалось открыть папку: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CopyCrashTailAsync()
    {
        if (string.IsNullOrWhiteSpace(CrashTail))
            return;

        Status = await _clipboard.SetTextAsync(CrashTail).ConfigureAwait(true)
            ? "Отчёт скопирован в буфер обмена"
            : "Не удалось скопировать отчёт";
    }

    /// <summary>Копирует отчёт как файл: в чате его можно вставить через Ctrl+V.</summary>
    [RelayCommand]
    private void CopyCrashFile()
    {
        if (CrashReportPath is not { Length: > 0 } path || !File.Exists(path))
        {
            Status = "Файл отчёта не найден";
            return;
        }

        Status = ClipboardFile.TryCopy(path)
            ? "Файл отчёта скопирован — вставьте его в чат"
            : "Не удалось скопировать файл отчёта";
    }

    [RelayCommand]
    private void DismissCrash() => HasCrash = false;

    public void SetErrorStatus(Exception ex)
    {
        Status = $"Ошибка: {ex.Message}";
        IsBusy = false;
        IsSigningIn = false;
    }
}
