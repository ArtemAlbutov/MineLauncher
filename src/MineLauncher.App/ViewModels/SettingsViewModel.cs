using System.IO;
using Avalonia.Media;
using CmlLib.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MineLauncher.App.Services;
using MineLauncher.Core.Appearance;
using MineLauncher.Core.Configuration;
using MineLauncher.Core.Settings;

namespace MineLauncher.App.ViewModels;

/// <summary>The settings screen: values are applied on save and used by the next launch.</summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsStore _store;
    private readonly FilePickerService _filePicker;
    private readonly LogsViewModel _logs;
    private readonly MinecraftPath _gamePath;
    private readonly LauncherConfigProvider _configProvider;
    private readonly ThemeService _themeService;

    /// <summary>Guards the hex/RGB group: one edit must not bounce between its four representations.</summary>
    private bool _accentSync;

    public SettingsViewModel(
        SettingsStore store,
        FilePickerService filePicker,
        LogsViewModel logs,
        MinecraftPath gamePath,
        LauncherConfigProvider configProvider,
        ThemeService themeService)
    {
        _store = store;
        _filePicker = filePicker;
        _logs = logs;
        _gamePath = gamePath;
        _configProvider = configProvider;
        _themeService = themeService;
        LoadFrom(store.Current);
        _status = $"Файл настроек: {Path.GetFullPath(store.FilePath)}";
    }

    // ============ Appearance ============

    /// <summary>Accent colours offered as one-click swatches; any other colour goes in through hex or RGB.</summary>
    public IReadOnlyList<AccentPreset> AccentPresets { get; } = AccentPreset.All;

    [ObservableProperty]
    private LauncherTheme _selectedTheme = LauncherTheme.Dark;

    public bool IsDarkTheme => SelectedTheme == LauncherTheme.Dark;

    public bool IsLightTheme => SelectedTheme == LauncherTheme.Light;

    /// <summary>Accent as typed: <c>#RRGGBB</c>. Applied live, persisted with the rest of the form.</summary>
    [ObservableProperty]
    private string _accentHex = ThemePalette.DefaultAccentHex;

    [ObservableProperty]
    private bool _isAccentHexValid = true;

    [ObservableProperty]
    private int _accentR = ThemePalette.DefaultAccent.R;

    [ObservableProperty]
    private int _accentG = ThemePalette.DefaultAccent.G;

    [ObservableProperty]
    private int _accentB = ThemePalette.DefaultAccent.B;

    /// <summary>Highlighted swatch, or null when the typed colour is not one of the presets.</summary>
    [ObservableProperty]
    private IBrush _accentSwatch = new SolidColorBrush(Color.Parse(ThemePalette.DefaultAccentHex));

    partial void OnSelectedThemeChanged(LauncherTheme value)
    {
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(IsLightTheme));

        // LoadFrom also sets the theme; previewing there would repaint with the default accent first.
        if (!_accentSync)
            ApplyPreview();
    }

    [RelayCommand]
    private void ApplyAccent(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex))
            AccentHex = hex;
    }

    partial void OnAccentHexChanged(string value)
    {
        if (_accentSync)
            return;

        if (!RgbColor.TryParse(value, out var color))
        {
            // Half-typed "#12" keeps the previous colour on screen instead of flashing the default.
            IsAccentHexValid = false;
            return;
        }

        IsAccentHexValid = true;
        SyncAccent(color);
        ApplyPreview();
    }

    partial void OnAccentRChanged(int value) => OnAccentComponentChanged();

    partial void OnAccentGChanged(int value) => OnAccentComponentChanged();

    partial void OnAccentBChanged(int value) => OnAccentComponentChanged();

    [RelayCommand]
    private void SelectTheme(string? theme)
        => SelectedTheme = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase)
            ? LauncherTheme.Light
            : LauncherTheme.Dark;

    [RelayCommand]
    private void ResetAccent() => AccentHex = ThemePalette.DefaultAccentHex;

    private void OnAccentComponentChanged()
    {
        if (_accentSync)
            return;

        IsAccentHexValid = true;
        SyncAccent(new RgbColor(
            (byte)Math.Clamp(AccentR, 0, 255),
            (byte)Math.Clamp(AccentG, 0, 255),
            (byte)Math.Clamp(AccentB, 0, 255)));
        ApplyPreview();
    }

    /// <summary>Mirrors one colour into the hex field, the RGB boxes, the swatch and the preset highlight.</summary>
    private void SyncAccent(RgbColor color)
    {
        _accentSync = true;
        try
        {
            AccentR = color.R;
            AccentG = color.G;
            AccentB = color.B;
            AccentHex = color.ToHex();
            AccentSwatch = new SolidColorBrush(Color.Parse(color.ToHex()));

            foreach (var preset in AccentPresets)
                preset.IsActive = preset.Matches(color);
        }
        finally
        {
            _accentSync = false;
        }
    }

    /// <summary>Repaints the live window immediately; saving only makes the choice survive a restart.</summary>
    private void ApplyPreview()
        => _themeService.Apply(SelectedTheme, RgbColor.TryParse(AccentHex, out var color) ? color.ToHex() : _themeService.AccentHex);

    // ============ Game folder, Java, memory ============

    [ObservableProperty]
    private string? _javaPath;

    /// <summary>
    /// Game root ("mcPath"). Empty means automatic: a working launcher install stays where it is, a fresh
    /// install adopts an existing %APPDATA%\.minecraft. Takes effect after a restart: the path is built once.
    /// </summary>
    [ObservableProperty]
    private string? _gameDirectory;

    /// <summary>Folder the game is actually launched from right now.</summary>
    public string EffectiveGameDirectory => _gamePath.BasePath;

    public string GameDirectoryHint =>
        $"Сейчас: {_gamePath.BasePath}. Смена папки применится после перезапуска лаунчера.";

    /// <summary>Provision the version-appropriate JRE from Adoptium when no explicit path is set.</summary>
    [ObservableProperty]
    private bool _autoDownloadJava = true;

    [ObservableProperty]
    private int _maxRamMb = 4096;

    [ObservableProperty]
    private string _jvmArgsText = string.Empty;

    /// <summary>Named JVM argument sets; "Свой вариант" reveals the free-form text box.</summary>
    public IReadOnlyList<JvmPreset> JvmPresets { get; } = JvmPreset.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomJvmPreset))]
    private JvmPreset _selectedJvmPreset = JvmPreset.All[0];

    public bool IsCustomJvmPreset => SelectedJvmPreset.IsCustom;

    partial void OnSelectedJvmPresetChanged(JvmPreset value)
    {
        // Presets overwrite the argument list; "custom" keeps whatever is already typed.
        if (!value.IsCustom)
            JvmArgsText = string.Join(Environment.NewLine, value.Arguments);
    }

    [ObservableProperty]
    private int _screenWidth = 1280;

    [ObservableProperty]
    private int _screenHeight = 720;

    /// <summary>Raised after a successful save so the live launch settings follow immediately.</summary>
    public event EventHandler<LauncherSettings>? SettingsSaved;

    /// <summary>Removes the Modrinth image cache (<c>%APPDATA%\MineLauncher\cache</c>).</summary>
    [RelayCommand]
    private void ClearCache()
    {
        try
        {
            if (Directory.Exists(ImageLoader.CacheDirectory))
                Directory.Delete(ImageLoader.CacheDirectory, recursive: true);

            Status = Directory.Exists(ImageLoader.CacheDirectory)
                ? "Кеш не удалось очистить полностью, проверьте права"
                : "Кеш очищен, иконки будут загружены заново";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Не удалось очистить кеш: {ex.Message}";
        }
    }

    [ObservableProperty]
    private string _modrinthUserAgent = LauncherSettings.DefaultModrinthUserAgent;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private bool _isSaving;

    /// <summary>Version shown in the "about" block.</summary>
    public string Version => typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    /// <summary>Версия, на которой «Что нового» уже показали; null у свежей установки.</summary>
    public string? LastSeenVersion => _store.Current.LastSeenVersion;

    /// <summary>Текущий фид обновлений; пустое значение означает, что обновления отключены.</summary>
    public string UpdateFeedDisplay => string.IsNullOrWhiteSpace(_configProvider.Config.UpdateFeedUrl)
        ? "Фид не задан — обновления отключены"
        : $"Текущий фид: {_configProvider.Config.UpdateFeedUrl}";

    /// <summary>Где задаётся адрес фида, чтобы его можно было поменять без догадок.</summary>
    public string UpdateFeedHint =>
        "Фид задаётся в launcher.json (updateFeedUrl) или appsettings.json (Update:FeedUrl).";

    /// <summary>Пишет версию отдельным сохранением, не трогая несохранённые правки формы настроек.</summary>
    public async Task RememberVersionAsync(string version, CancellationToken cancellationToken = default)
    {
        var settings = (_store.Current with { LastSeenVersion = version }).Normalize();
        await _store.SaveAsync(settings, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Placeholder until the public repository exists.</summary>
    public const string RepositoryUrl = "https://github.com/yourname/minelauncher";

    public const string ModrinthUrl = "https://modrinth.com";

    [RelayCommand]
    private void OpenWebsite(string? url)
    {
        Status = MainWindowViewModel.OpenWebPage(url)
            ? $"Открыто: {url}"
            : $"Не удалось открыть браузер: {url}";
    }

    [RelayCommand]
    private async Task BrowseJavaAsync()
    {
        var path = await _filePicker.PickJavaExecutableAsync().ConfigureAwait(true);
        if (path is not null)
            JavaPath = path;
    }

    [RelayCommand]
    private void ResetJavaPath() => JavaPath = null;

    [RelayCommand]
    private async Task BrowseGameDirectoryAsync()
    {
        var path = await _filePicker.PickFolderAsync().ConfigureAwait(true);
        if (path is not null)
            GameDirectory = path;
    }

    [RelayCommand]
    private void UseVanillaGameDirectory()
        => GameDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

    [RelayCommand]
    private void ResetGameDirectory() => GameDirectory = null;

    [RelayCommand]
    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(JavaPath) && !File.Exists(JavaPath))
        {
            Status = "Файл Java не найден, укажите существующий java.exe или оставьте поле пустым";
            return;
        }

        IsSaving = true;
        try
        {
            var mcPath = string.IsNullOrWhiteSpace(GameDirectory) ? null : GameDirectory.Trim();
            if (mcPath is not null && File.Exists(mcPath))
            {
                Status = "Путь указывает на файл, а не на папку игры";
                return;
            }

            var previousRoot = _store.Current.McPath;
            var settings = new LauncherSettings
            {
                JavaPath = JavaPath,
                McPath = mcPath,
                AutoDownloadJava = AutoDownloadJava,
                DefaultMaxRamMb = MaxRamMb,
                ModrinthUserAgent = ModrinthUserAgent,
                ExtraJvmArgs = JvmArgsText
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToArray(),
                ScreenWidth = ScreenWidth,
                ScreenHeight = ScreenHeight,
                LastSeenVersion = _store.Current.LastSeenVersion,
                Theme = SelectedTheme,
                AccentColor = AccentHex
            }.Normalize();

            await _store.SaveAsync(settings, cancellationToken).ConfigureAwait(true);
            LoadFrom(settings);
            SettingsSaved?.Invoke(this, settings);
            Status = !string.Equals(previousRoot, settings.McPath, StringComparison.OrdinalIgnoreCase)
                ? "Настройки сохранены. Папка игры применится после перезапуска лаунчера."
                : "Настройки сохранены, применятся при следующем запуске игры";
            _logs.AppendLauncher(Status);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Не удалось сохранить настройки: {ex.Message}";
        }
        finally
        {
            IsSaving = false;
        }
    }

    /// <summary>
    /// Persists only the RAM value, so a change on the launch screen survives a restart without saving the
    /// whole settings form (which may hold unsaved edits).
    /// </summary>
    /// <summary>Total time in game; the launch screen shows it as a stat.</summary>
    public string PlaytimeLabel
    {
        get
        {
            var span = TimeSpan.FromSeconds(_store.Current.PlaytimeSeconds);
            if (span.TotalMinutes < 1)
                return "—";

            return span.TotalHours >= 1
                ? $"{(int)span.TotalHours} ч {span.Minutes} мин"
                : $"{span.Minutes} мин";
        }
    }

    public string SessionsLabel => _store.Current.SessionsPlayed switch
    {
        0 => "—",
        1 => "1 запуск",
        var count when count % 10 is >= 2 and <= 4 && count % 100 is < 12 or > 14 => $"{count} запуска",
        var count => $"{count} запусков"
    };

    public string LastPlayedLabel => _store.Current.LastPlayedAt is { } at
        ? at.ToLocalTime().ToString("dd.MM.yyyy HH:mm")
        : "—";

    /// <summary>
    /// Adds a finished session to the statistics. Called when the last game process is gone, so a launcher
    /// that is closed mid-game loses at most the session it is still running.
    /// </summary>
    public async Task RecordSessionAsync(TimeSpan duration, CancellationToken cancellationToken = default)
    {
        if (duration <= TimeSpan.Zero)
            return;

        var current = _store.Current;
        var settings = (current with
        {
            PlaytimeSeconds = current.PlaytimeSeconds + (long)duration.TotalSeconds,
            SessionsPlayed = current.SessionsPlayed + 1,
            LastPlayedAt = DateTimeOffset.UtcNow
        }).Normalize();

        await _store.SaveAsync(settings, cancellationToken).ConfigureAwait(true);

        OnPropertyChanged(nameof(PlaytimeLabel));
        OnPropertyChanged(nameof(SessionsLabel));
        OnPropertyChanged(nameof(LastPlayedLabel));
    }

    public async Task PersistRamAsync(int ramMb, CancellationToken cancellationToken = default)
    {
        var settings = (_store.Current with { DefaultMaxRamMb = ramMb }).Normalize();
        await _store.SaveAsync(settings, cancellationToken).ConfigureAwait(true);
    }

    private void LoadFrom(LauncherSettings settings)
    {
        JavaPath = settings.JavaPath;
        GameDirectory = settings.McPath;
        AutoDownloadJava = settings.AutoDownloadJava;
        MaxRamMb = settings.DefaultMaxRamMb;
        JvmArgsText = string.Join(Environment.NewLine, settings.ExtraJvmArgs);
        ModrinthUserAgent = settings.ModrinthUserAgent;
        ScreenWidth = settings.ScreenWidth;
        ScreenHeight = settings.ScreenHeight;

        _accentSync = true;
        try
        {
            SelectedTheme = settings.Theme;
            AccentHex = settings.AccentColor;
            SyncAccent(RgbColor.TryParse(settings.AccentColor, out var accent) ? accent : ThemePalette.DefaultAccent);
        }
        finally
        {
            _accentSync = false;
        }

        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(IsLightTheme));

        // Restore the preset that matches the stored arguments, or fall back to "custom".
        var current = settings.ExtraJvmArgs;
        var preset = JvmPreset.All.FirstOrDefault(p => !p.IsCustom && p.Arguments.SequenceEqual(current))
                     ?? JvmPreset.Custom;

        SelectedJvmPreset = preset;
        OnPropertyChanged(nameof(SelectedJvmPreset));
        OnPropertyChanged(nameof(IsCustomJvmPreset));
    }
}

/// <summary>One-click accent colour offered on the settings screen.</summary>
public sealed partial class AccentPreset : ObservableObject
{
    /// <summary>Material-first palette plus the Minecraft tones players expect.</summary>
    public static IReadOnlyList<AccentPreset> All { get; } = new[]
    {
        new AccentPreset("Материал", "#6750A4"),
        new AccentPreset("Изумруд", "#7DDC92"),
        new AccentPreset("Индиго", "#4C6FFF"),
        new AccentPreset("Океан", "#3AA0C9"),
        new AccentPreset("Бирюза", "#29B6A8"),
        new AccentPreset("Лайм", "#9BD44E"),
        new AccentPreset("Золото", "#E9B949"),
        new AccentPreset("Мандарин", "#F08A3C"),
        new AccentPreset("Редстоун", "#E05A47"),
        new AccentPreset("Аметист", "#B072E0"),
        new AccentPreset("Роза", "#E269A8"),
        new AccentPreset("Графит", "#8C99AB")
    };

    public AccentPreset(string name, string hex)
    {
        Name = name;
        Hex = hex;
        Swatch = new SolidColorBrush(Color.Parse(hex));
    }

    public string Name { get; }

    public string Hex { get; }

    public IBrush Swatch { get; }

    /// <summary>Marks the swatch that matches the current accent; the ring is the only selection indicator.</summary>
    [ObservableProperty]
    private bool _isActive;

    public bool Matches(RgbColor color)
        => string.Equals(Hex, color.ToHex(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>A named set of JVM flags offered on the settings screen.</summary>
public sealed record JvmPreset(string Label, IReadOnlyList<string> Arguments, bool IsCustom = false)
{
    public static JvmPreset Custom { get; } = new("Свой вариант", Array.Empty<string>(), IsCustom: true);

    public static IReadOnlyList<JvmPreset> All { get; } = new[]
    {
        new JvmPreset("Стандартный", new[]
        {
            "-XX:+UseG1GC",
            "-XX:+UnlockExperimentalVMOptions",
            "-XX:G1NewSizePercent=20"
        }),
        // No -Xmx here: the RAM slider is the single source of the heap size. A hardcoded -Xmx2G would silently
        // override every value the user picks.
        new JvmPreset("Для слабых ПК (SerialGC)", new[] { "-XX:+UseSerialGC" }),
        Custom
    };

    public override string ToString() => Label;
}
