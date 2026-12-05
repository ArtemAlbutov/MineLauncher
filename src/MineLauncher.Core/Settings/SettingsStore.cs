using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.Core.Appearance;
using MineLauncher.Core.Services;

namespace MineLauncher.Core.Settings;

/// <summary>
/// Loads and saves <see cref="LauncherSettings"/>. A missing, unreadable or malformed file yields
/// the defaults; the launcher never fails to start because of settings.
/// <para>
/// The same <c>launcher.json</c> also holds the <c>ely</c> and <c>modrinth</c> sections read by
/// <see cref="MineLauncher.Core.Configuration.LauncherConfigProvider"/>. Saving therefore merges the settings
/// properties into the JSON already on disk instead of rewriting the whole document: foreign sections survive a save.
/// </para>
/// <para>
/// The merge is a read-modify-write under one process-wide lock that also covers the rename, so a second writer
/// of the file (the config provider, another instance of this store) can never be overwritten by stale content.
/// </para>
/// </summary>
public sealed class SettingsStore
{
    /// <summary>
    /// Serializes every write to <c>launcher.json</c> in the process. The file has several owners, and two of
    /// them saving at the same moment would each write a document missing the other's fields.
    /// </summary>
    private static readonly SemaphoreSlim FileGate = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // launcher.json is hand-edited: tolerate comments and trailing commas.
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>Top-level properties owned by <see cref="LauncherSettings"/>; everything else in the file is preserved.</summary>
    private static readonly string[] OwnedKeys =
    {
        "javaPath",
        "mcPath",
        "autoDownloadJava",
        "defaultMaxRamMb",
        "modrinthUserAgent",
        "extraJvmArgs",
        "screenWidth",
        "screenHeight",
        "lastSeenVersion",
        "theme",
        "accentColor",
        "playtimeSeconds",
        "sessionsPlayed",
        "lastPlayedAt"
    };

    /// <summary>
    /// Properties of an older launcher that no longer exist. Their keys are dropped on save so the file does not
    /// accumulate options the UI no longer offers.
    /// </summary>
    private static readonly string[] RetiredKeys =
    {
        "keepLauncherOpenOnGameStart",
        "minimizeToTrayOnGameStart"
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ILogger<SettingsStore> _logger;

    public SettingsStore(string? filePath = null, ILogger<SettingsStore>? logger = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath) ? GetDefaultFilePath() : filePath;
        _logger = logger ?? NullLogger<SettingsStore>.Instance;
        Current = Load(FilePath) ?? LauncherSettings.Default;
    }

    public string FilePath { get; }

    public LauncherSettings Current { get; private set; } = LauncherSettings.Default;

    public static string GetDefaultFilePath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MineLauncher",
            "launcher.json");

    public async Task<LauncherSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var loaded = await Task.Run(() => Load(FilePath), cancellationToken).ConfigureAwait(false);
            if (loaded is not null)
                Current = loaded;
            return Current;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SaveAsync(LauncherSettings settings, CancellationToken cancellationToken = default)
    {
        var normalized = settings.Normalize();

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            // Foreign sections (ely, modrinth, hand-written keys) are read back from disk right here and kept:
            // only the settings properties are replaced. The gate makes this the single writer of the file, so
            // the ely credentials written by another owner are never dropped by a stale copy of the document.
            await FileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var root = ReadRoot(FilePath);
                Merge(root, normalized);

                // Atomic replace: a crash mid-write must not destroy the previous settings.
                var tmp = FilePath + ".tmp";
                try
                {
                    await using (var stream = File.Create(tmp))
                        await JsonSerializer.SerializeAsync(stream, root, JsonOptions, cancellationToken).ConfigureAwait(false);

                    File.Move(tmp, FilePath, overwrite: true);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tmp))
                            File.Delete(tmp);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // The settings themselves are already written or untouched.
                    }
                }
            }
            finally
            {
                FileGate.Release();
            }

            Current = normalized;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Reads the file as a mutable tree. A missing or broken file yields an empty object, so the save simply
    /// starts a new document instead of dropping the settings.
    /// </summary>
    private JsonObject ReadRoot(string path)
    {
        if (!File.Exists(path))
            return new JsonObject();

        try
        {
            var json = File.ReadAllText(path);
            return JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            }) as JsonObject ?? new JsonObject();
        }
        catch (JsonException ex)
        {
            // The next save merges into an empty object, so keep the hand-written file before it is replaced.
            FileQuarantine.TryPreserve(path);
            _logger.LogWarning(ex, "Settings file {Path} is unreadable, it will be rewritten", path);
            return new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Settings file {Path} is unreadable, it will be rewritten", path);
            return new JsonObject();
        }
    }

    /// <summary>Copies every owned property from <paramref name="settings"/>; dropped and retired properties are removed.</summary>
    private static void Merge(JsonObject root, LauncherSettings settings)
    {
        var own = JsonSerializer.SerializeToNode(settings, JsonOptions) as JsonObject ?? new JsonObject();

        // Theme is stored as a word, not as an enum number: launcher.json is meant to be readable and editable.
        own["theme"] = JsonValue.Create(settings.Theme.ToString().ToLowerInvariant());

        foreach (var key in OwnedKeys)
        {
            if (own.TryGetPropertyValue(key, out var value) && value is not null)
                root[key] = value.DeepClone();
            else
                root.Remove(key);
        }

        foreach (var key in RetiredKeys)
            root.Remove(key);
    }

    private LauncherSettings? Load(string path)
    {
        if (!File.Exists(path))
            return LauncherSettings.Default;

        try
        {
            // Read the file by hand so corrupted JSON never escapes as an exception.
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<SettingsFile>(json, JsonOptions);
            return parsed?.ToSettings().Normalize() ?? LauncherSettings.Default;
        }
        catch (JsonException ex)
        {
            FileQuarantine.TryPreserve(path);
            _logger.LogWarning(ex, "Settings file {Path} is unreadable, using defaults", path);
            return LauncherSettings.Default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Settings file {Path} is unreadable, using defaults", path);
            return LauncherSettings.Default;
        }
    }

    /// <summary>Disk shape: null means "not present in the file", so defaults are kept.</summary>
    private sealed class SettingsFile
    {
        public string? JavaPath { get; set; }

        public string? McPath { get; set; }

        public bool? AutoDownloadJava { get; set; }

        public int? DefaultMaxRamMb { get; set; }

        public string? ModrinthUserAgent { get; set; }

        public List<string>? ExtraJvmArgs { get; set; }

        public int? ScreenWidth { get; set; }

        public int? ScreenHeight { get; set; }

        public string? LastSeenVersion { get; set; }

        /// <summary>
        /// Read as a raw element: launcher.json is hand-edited, so both <c>"dark"</c> and <c>0</c> are accepted
        /// and a wrong shape must not fail the whole file.
        /// </summary>
        public JsonElement? Theme { get; set; }

        public JsonElement? AccentColor { get; set; }

        public long? PlaytimeSeconds { get; set; }

        public int? SessionsPlayed { get; set; }

        public DateTimeOffset? LastPlayedAt { get; set; }

        public LauncherSettings ToSettings()
        {
            var defaults = new LauncherSettings();
            return new LauncherSettings
            {
                JavaPath = JavaPath,
                McPath = McPath,
                AutoDownloadJava = AutoDownloadJava ?? defaults.AutoDownloadJava,
                DefaultMaxRamMb = DefaultMaxRamMb ?? defaults.DefaultMaxRamMb,
                ModrinthUserAgent = ModrinthUserAgent ?? defaults.ModrinthUserAgent,
                ExtraJvmArgs = ExtraJvmArgs ?? LauncherSettings.DefaultExtraJvmArgs,
                ScreenWidth = ScreenWidth ?? defaults.ScreenWidth,
                ScreenHeight = ScreenHeight ?? defaults.ScreenHeight,
                LastSeenVersion = LastSeenVersion,
                Theme = ReadTheme(Theme),
                AccentColor = ReadText(AccentColor) ?? defaults.AccentColor,
                PlaytimeSeconds = Math.Max(0, PlaytimeSeconds ?? 0),
                SessionsPlayed = Math.Max(0, SessionsPlayed ?? 0),
                LastPlayedAt = LastPlayedAt
            };
        }

        private static string? ReadText(JsonElement? element)
            => element is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

        private static LauncherTheme ReadTheme(JsonElement? element)
        {
            if (element is not { } value)
                return LauncherTheme.Dark;

            if (value.ValueKind == JsonValueKind.String &&
                Enum.TryParse<LauncherTheme>(value.GetString(), ignoreCase: true, out var theme))
                return theme;

            if (value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var number) && number == (int)LauncherTheme.Light)
                return LauncherTheme.Light;

            return LauncherTheme.Dark;
        }
    }
}
