namespace MineLauncher.Core.Settings;

using System.Text.RegularExpressions;
using MineLauncher.Core.Appearance;


/// <summary>
/// User-tunable settings persisted to <c>%APPDATA%\MineLauncher\launcher.json</c>.
/// Provider credentials (Ely.by client id/secret) come from the application configuration instead.
/// </summary>
public sealed record LauncherSettings
{
    public static readonly string DefaultModrinthUserAgent = LauncherVersion.UserAgent;

    /// <summary>
    /// Встроенный User-Agent прошлых сборок ("MineLauncher/1.7.4 (contact@example.com)"): он уже записан
    /// в launcher.json и без этой замены пережил бы обновление лаунчера.
    /// </summary>
    private static readonly Regex BuiltInUserAgent = new(
        @"^MineLauncher/\d+\.\d+(?:\.\d+)? \(contact@example\.com\)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>G1GC tuned arguments; applied on top of the launcher defaults.</summary>
    public static IReadOnlyList<string> DefaultExtraJvmArgs { get; } = new[]
    {
        "-XX:+UseG1GC",
        "-XX:+UnlockExperimentalVMOptions",
        "-XX:G1NewSizePercent=20"
    };

    // Declared after the argument list: the instance initializer of Default reads it.
    public static LauncherSettings Default { get; } = new();

    /// <summary>Explicit java.exe path; null or empty means "search automatically".</summary>
    public string? JavaPath { get; init; }

    /// <summary>Download the JRE a build needs from Adoptium when no explicit <see cref="JavaPath"/> is set.</summary>
    public bool AutoDownloadJava { get; init; } = true;

    /// <summary>
    /// Game root ("mcPath" in launcher.json). Null means "choose automatically": a working install under
    /// %APPDATA%\.minelauncher stays there, a fresh install adopts an existing %APPDATA%\.minecraft.
    /// </summary>
    public string? McPath { get; init; }

    /// <summary>
    /// Версия, на которой «Что нового» уже показали. Null — свежая установка: окно не появляется,
    /// версия просто запоминается (иначе первый запуск выглядел бы как обновление).
    /// </summary>
    public string? LastSeenVersion { get; init; }

    public int DefaultMaxRamMb { get; init; } = 4096;

    public string ModrinthUserAgent { get; init; } = DefaultModrinthUserAgent;

    public IReadOnlyList<string> ExtraJvmArgs { get; init; } = DefaultExtraJvmArgs;

    public int ScreenWidth { get; init; } = 1280;

    public int ScreenHeight { get; init; } = 720;

    /// <summary>Dark or light colour scheme of the launcher window.</summary>
    public LauncherTheme Theme { get; init; } = LauncherTheme.Dark;

    /// <summary>
    /// Accent colour of the whole UI as <c>#RRGGBB</c>. Every accent token (hover, tinted cards, focus ring)
    /// is derived from it at runtime; an unreadable value falls back to the launcher green.
    /// </summary>
    public string AccentColor { get; init; } = ThemePalette.DefaultAccentHex;

    /// <summary>Total time spent in game, accumulated on every finished session.</summary>
    public long PlaytimeSeconds { get; init; }

    /// <summary>How many times the game was launched; "never played" is zero.</summary>
    public int SessionsPlayed { get; init; }

    /// <summary>Local start of the last session, shown on the launch screen.</summary>
    public DateTimeOffset? LastPlayedAt { get; init; }

    public LauncherSettings Normalize()
    {
        var ram = DefaultMaxRamMb is >= 512 and <= 32768 ? DefaultMaxRamMb : 4096;
        var width = ScreenWidth is >= 320 and <= 7680 ? ScreenWidth : 1280;
        var height = ScreenHeight is >= 240 and <= 4320 ? ScreenHeight : 720;
        var ua = string.IsNullOrWhiteSpace(ModrinthUserAgent) ? DefaultModrinthUserAgent : ModrinthUserAgent.Trim();

        // A hand-edited or half-typed accent must never leave the UI without a colour.
        var accent = RgbColor.TryParse(AccentColor, out var parsedAccent)
            ? parsedAccent.ToHex()
            : ThemePalette.DefaultAccentHex;

        // Старый встроенный UA следует за версией сборки; у пользовательского значения формат другой.
        if (BuiltInUserAgent.IsMatch(ua))
            ua = DefaultModrinthUserAgent;
        var args = (ExtraJvmArgs ?? Array.Empty<string>())
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .ToArray();

        return this with
        {
            PlaytimeSeconds = Math.Max(0, PlaytimeSeconds),
            SessionsPlayed = Math.Max(0, SessionsPlayed),
            ScreenWidth = width,
            ScreenHeight = height,
            DefaultMaxRamMb = ram,
            ModrinthUserAgent = ua,
            AccentColor = accent,
            JavaPath = string.IsNullOrWhiteSpace(JavaPath) ? null : JavaPath.Trim(),
            McPath = string.IsNullOrWhiteSpace(McPath) ? null : McPath.Trim(),
            LastSeenVersion = string.IsNullOrWhiteSpace(LastSeenVersion) ? null : LastSeenVersion.Trim(),
            ExtraJvmArgs = args
        };
    }
}
