using System.Collections.ObjectModel;
using CmlLib.Core.Installers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.Core.ModLoaders;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Services;

namespace MineLauncher.App.ViewModels;

/// <summary>
/// "Create build" dialog, in the spirit of TLauncher's profile wizard: name, loader, game version,
/// loader version and an optional RAM override. OptiFine is intentionally not offered.
/// </summary>
public partial class CreateBuildViewModel : ObservableObject
{
    private readonly MinecraftLaunchService _launchService;
    private readonly ModLoaderService _modLoaderService;
    private readonly CustomBuildService _buildService;
    private readonly ILogger<CreateBuildViewModel> _logger;
    private CancellationTokenSource? _loaderVersionsCts;
    private CancellationTokenSource? _versionsCts;
    private bool _initialized;
    private bool _versionsLoaded;

    public CreateBuildViewModel(
        MinecraftLaunchService launchService,
        ModLoaderService modLoaderService,
        CustomBuildService buildService,
        ILogger<CreateBuildViewModel>? logger = null)
    {
        _launchService = launchService;
        _modLoaderService = modLoaderService;
        _buildService = buildService;
        _logger = logger ?? NullLogger<CreateBuildViewModel>.Instance;

        // Only loaders that are actually registered by the host (Forge + Fabric today; no NeoForge/Quilt).
        Loaders.Add(VanillaOption);
        foreach (var installer in _modLoaderService.GetInstallers())
            Loaders.Add(installer.DisplayName);
    }

    /// <summary>
    /// Loads the version list on the first open of the dialog, not in the constructor: this view model is built
    /// with the main window, and its list is a network request to the Mojang manifest.
    /// </summary>
    public Task EnsureLoadedAsync()
    {
        PrepareForNewDialog();
        return _versionsLoaded ? Task.CompletedTask : LoadVersionsAsync();
    }

    /// <summary>
    /// The view model is a singleton (it is injected into the singleton modpacks screen), so every open of the
    /// dialog starts from a clean form instead of the previous build's name and status.
    /// </summary>
    private void PrepareForNewDialog()
    {
        Result = null;
        Name = string.Empty;
        SelectedLoader = VanillaOption;
        SelectedLoaderVersion = null;
        UseCustomRam = false;
        CustomRamMb = 4096;
        IsCreating = false;
        Progress = 0;
        Status = string.Empty;
        UpdateSuggestedName();
    }

    public const string VanillaOption = "Vanilla";

    public ObservableCollection<string> Loaders { get; } = new();

    public ObservableCollection<string> McVersions { get; } = new();

    public ObservableCollection<string> LoaderVersions { get; } = new();

    /// <summary>Raised when the build was created; the dialog closes on it.</summary>
    public event EventHandler<ModpackManifest>? Created;

    public ModpackManifest? Result { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    private string _name = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    [NotifyPropertyChangedFor(nameof(IsLoaderSelected))]
    [NotifyPropertyChangedFor(nameof(LoaderVersionVisible))]
    private string _selectedLoader = VanillaOption;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    private string? _selectedMcVersion;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    private string? _selectedLoaderVersion;

    /// <summary>False: the build uses the launcher-wide RAM setting.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RamFieldEnabled))]
    private bool _useCustomRam;

    [ObservableProperty]
    private int _customRamMb = 4096;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    private bool _isCreating;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private double _progress;

    /// <summary>
    /// True while the Minecraft version list is loading. It drives the palette: an open dropdown cannot show a
    /// placeholder, so the placeholder itself is the item of <see cref="McVersions"/>. When the list fails to
    /// load, <see cref="McVersionListFailed"/> keeps the error text and the "Повторить" button in the list.
    /// </summary>
    [ObservableProperty]
    private bool _isLoadingMcVersions = true;

    /// <summary>When the list could not be read the version row is replaced by a short error box with «Повторить».</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMcVersionRowVisible))]
    private bool _mcVersionListFailed;

    private bool IsRealVersion(string version)
        => !string.Equals(version, LoadingVersionsLabel, StringComparison.Ordinal)
           && !string.Equals(version, FailedVersionsLabel, StringComparison.Ordinal);

    public bool IsLoaderSelected => !string.Equals(SelectedLoader, VanillaOption, StringComparison.Ordinal);

    public bool LoaderVersionVisible => IsLoaderSelected;

    public bool RamFieldEnabled => UseCustomRam;

    public string LauncherRamHint => $"В лаунчере: {_launchService.DefaultMaxRamMb} МБ";

    /// <summary>Maps a dropdown label to the Core loader id.</summary>
    private string ToLoaderId(string label)
    {
        var installer = _modLoaderService.GetInstallers()
            .FirstOrDefault(i => string.Equals(i.DisplayName, label, StringComparison.Ordinal));
        return installer?.Id ?? ModLoaderIds.Vanilla;
    }

    /// <summary>The version row follows the loader row; the error box replaces it when the list could not load.</summary>
    public bool IsMcVersionRowVisible => !McVersionListFailed;

    /// <summary>
    /// Placeholder item of the list while the manifest is being read (an open Avalonia dropdown shows no
    /// placeholder, so the row text itself is the state carrier) and after a failed load.
    /// </summary>
    public const string LoadingVersionsLabel = "Загрузка версий...";

    public const string FailedVersionsLabel = "Ошибка загрузки версий";

    /// <summary>
    /// Loads the version list. A failure is reported inside the list ("Ошибка загрузки версий" + «Повторить»),
    /// not as a raw exception message in the status line.
    /// </summary>
    [RelayCommand]
    private async Task LoadVersionsAsync()
    {
        IsLoadingMcVersions = true;
        McVersionListFailed = false;
        Status = "Загрузка версий Minecraft...";

        McVersions.Clear();
        McVersions.Add(LoadingVersionsLabel);
        SelectedMcVersion = LoadingVersionsLabel;

        // Cancelling the loader cancels the pending CmlLib request held behind the launch service gate.
        _versionsCts?.Cancel();
        _versionsCts?.Dispose();
        _versionsCts = new CancellationTokenSource();

        try
        {
            // The official manifest is the only source: the dropdown offers every release, whether it is already
            // downloaded into versions/ or not. A user may want two builds on the same version (a clean 1.21.11
            // and a modded one), so being on disk is not a reason to hide it.
            var versions = await _launchService.GetRemoteVersionsAsync(_versionsCts.Token).ConfigureAwait(true);

            var names = MinecraftVersionOrder.OrderForPicker(versions);

            McVersions.Clear();
            foreach (var version in names)
                McVersions.Add(version);

            // The dropdown content is written to launcher.log: a missing release is a listing bug, and this
            // line is what proves where it fell out.
            _logger.LogInformation(
                "Версии игры для сборки: {Count} шт., первая: {First}, 1.21.11 в списке: {Present}",
                names.Count,
                names.Count > 0 ? names[0] : "нет",
                names.Contains("1.21.11", StringComparer.OrdinalIgnoreCase));

            SelectedMcVersion = McVersions.FirstOrDefault();
            _versionsLoaded = names.Count > 0;
            Status = names.Count == 0 ? "Список версий пуст" : string.Empty;
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the dialog closing: the list keeps its loading row.
        }
        catch (Exception)
        {
            ShowVersionsFailed();
        }
        finally
        {
            IsLoadingMcVersions = false;
            _initialized = true;
            RetryVersionsCommand.NotifyCanExecuteChanged();
            UpdateSuggestedName();
        }
    }

    private void ShowVersionsFailed()
    {
        McVersionListFailed = true;
        McVersions.Clear();
        McVersions.Add(FailedVersionsLabel);
        SelectedMcVersion = FailedVersionsLabel;
        Status = "Не удалось загрузить список версий Minecraft, попробуйте ещё раз.";
    }

    [RelayCommand(CanExecute = nameof(CanRetryVersions))]
    private Task RetryVersionsAsync() => LoadVersionsAsync();

    private bool CanRetryVersions() => !IsLoadingMcVersions;

    partial void OnSelectedLoaderChanged(string value)
    {
        _loaderVersionsCts?.Cancel();
        LoaderVersions.Clear();
        SelectedLoaderVersion = null;
        CreateCommand.NotifyCanExecuteChanged();

        if (IsLoaderSelected)
        {
            _loaderVersionsCts = new CancellationTokenSource();
            LoadLoaderVersionsAsync(_loaderVersionsCts.Token).SafeFireAndForget(ex => Status = $"Ошибка: {ex.Message}");
        }

        CreateCommand.NotifyCanExecuteChanged();
        UpdateSuggestedName();
    }

    partial void OnSelectedMcVersionChanged(string? value)
    {
        CreateCommand.NotifyCanExecuteChanged();

        // The placeholder rows (loading, error) are not versions: no loader lookup for them.
        if (!IsLoaderSelected || value is null || !IsRealVersion(value))
            return;

        _loaderVersionsCts?.Cancel();
        LoaderVersions.Clear();
        SelectedLoaderVersion = null;

        _loaderVersionsCts = new CancellationTokenSource();
        LoadLoaderVersionsAsync(_loaderVersionsCts.Token).SafeFireAndForget(ex => Status = $"Ошибка: {ex.Message}");

        UpdateSuggestedName();
    }

    /// <summary>Prefills "Моя сборка 1.20.1" until the user types something of their own.</summary>
    private void UpdateSuggestedName()
    {
        if (!_initialized || !string.IsNullOrWhiteSpace(Name))
            return;

        if (!string.IsNullOrWhiteSpace(SelectedMcVersion))
            Name = $"Моя сборка {SelectedMcVersion}";
    }

    private async Task LoadLoaderVersionsAsync(CancellationToken cancellationToken)
    {
        var loaderId = ToLoaderId(SelectedLoader);
        var mcVersion = SelectedMcVersion;
        var installer = _modLoaderService.FindInstaller(loaderId);

        if (installer is null || string.IsNullOrWhiteSpace(mcVersion))
            return;

        // No request is made when the version or the loader is not selected yet.
        try
        {
            Status = $"Получение версий {installer.DisplayName} для {mcVersion}...";
            var versions = await installer.GetLoaderVersionsAsync(mcVersion, cancellationToken).ConfigureAwait(true);

            LoaderVersions.Clear();
            foreach (var version in versions)
                LoaderVersions.Add(version);

            SelectedLoaderVersion = LoaderVersions.FirstOrDefault();
            Status = LoaderVersions.Count == 0
                ? $"{installer.DisplayName} не поддерживает {mcVersion}"
                : $"Версий {installer.DisplayName}: {LoaderVersions.Count}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Status = $"Не удалось получить версии {installer.DisplayName}: {ex.Message}";
        }
    }

    private bool CanCreate()
        => !IsCreating
           && !IsLoadingMcVersions
           && !string.IsNullOrWhiteSpace(Name)
           && IsRealVersion(SelectedMcVersion ?? string.Empty)
           && (!IsLoaderSelected || !string.IsNullOrWhiteSpace(SelectedLoaderVersion));

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task CreateAsync(CancellationToken cancellationToken)
    {
        IsCreating = true;
        Progress = 0;
        Status = IsLoaderSelected
            ? $"Установка {SelectedLoader} {SelectedLoaderVersion} для {SelectedMcVersion}..."
            : $"Подготовка {SelectedMcVersion}...";

        var progress = new Progress<InstallerProgressChangedEventArgs>(e =>
        {
            var total = e.TotalTasks;
            Progress = total > 0 ? Math.Clamp(e.ProgressedTasks * 100.0 / total, 0, 100) : 0;
            Status = $"Установка: {e.ProgressedTasks}/{total}";
        });

        try
        {
            var request = new CustomBuildRequest(
                Name: Name,
                McVersion: SelectedMcVersion!,
                Loader: ToLoaderId(SelectedLoader),
                LoaderVersion: IsLoaderSelected ? SelectedLoaderVersion : null,
                MaxRamMb: UseCustomRam ? CustomRamMb : null);

            var result = await _buildService
                .CreateAsync(request, ModpackPaths.GetRootDirectory(), progress, cancellationToken)
                .ConfigureAwait(true);

            if (!result.Success || result.Manifest is null)
            {
                Progress = 0;
                Status = result.ErrorMessage ?? "Не удалось создать сборку";
                return;
            }

            Progress = 100;
            Result = result.Manifest;
            Status = $"Сборка «{result.Manifest.Name}» создана";
            Created?.Invoke(this, result.Manifest);
        }
        catch (OperationCanceledException)
        {
            Status = "Создание отменено";
        }
        finally
        {
            IsCreating = false;
        }
    }
}
