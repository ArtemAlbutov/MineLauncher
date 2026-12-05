using System.Text.Json;

namespace MineLauncher.Core.Configuration;

/// <summary>
/// Reads the launcher config once, at startup. Never throws: a missing, unreadable or malformed file
/// yields <see cref="LauncherConfig.Default"/> so the launcher keeps working without optional providers.
/// </summary>
public sealed class LauncherConfigProvider
{
    /// <summary>The static Velopack feed hosted on GitHub Pages.</summary>
    public const string DefaultUpdateFeedUrl = "https://artemalbutov.github.io/MineLauncher/feed/";

    /// <summary>The former Netlify feed; exact matches are migrated to <see cref="DefaultUpdateFeedUrl"/>.</summary>
    private const string RetiredUpdateFeedUrl = "https://minelauncher-feed.netlify.app/";

    private readonly LauncherConfig _config;

    /// <param name="fallback">
    /// Values used when the file does not define the matching section (the host supplies them from
    /// appsettings.json, so Ely.by works out of the box without a hand-written launcher.json).
    /// </param>
    public LauncherConfigProvider(string? filePath = null, LauncherConfig? fallback = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath) ? GetDefaultFilePath() : filePath;
        _config = Load(FilePath, fallback ?? LauncherConfig.Default);
    }

    public string FilePath { get; }

    public LauncherConfig Config => _config;

    public static string GetDefaultFilePath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MineLauncher",
            "launcher.json");

    private static bool IsRetiredFeed(string? url)
        => string.Equals(
            url?.Trim().TrimEnd('/'),
            RetiredUpdateFeedUrl.TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);

    private static LauncherConfig Load(string path, LauncherConfig fallback)
    {
        if (!File.Exists(path))
            return fallback;

        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return fallback;

            var ely = root.TryGetProperty("ely", out var elyElement) && elyElement.ValueKind == JsonValueKind.Object
                ? new LauncherConfig.ElySection(
                    FirstNonEmpty(GetString(elyElement, "clientId"), fallback.Ely.ClientId),
                    FirstNonEmpty(GetString(elyElement, "clientSecret"), fallback.Ely.ClientSecret),
                    GetPort(elyElement, "redirectPort", fallback.Ely.RedirectPort),
                    GetBool(elyElement, "pkce", fallback.Ely.UsePkce))
                : fallback.Ely;

            var userAgent = root.TryGetProperty("modrinth", out var modrinth) && modrinth.ValueKind == JsonValueKind.Object
                ? GetString(modrinth, "userAgent")
                : null;
            var modrinthSection = new LauncherConfig.ModrinthSection(
                string.IsNullOrWhiteSpace(userAgent) ? fallback.Modrinth.UserAgent : userAgent);

            // The update feed lives in launcher.json (survives installer updates); appsettings is the fallback.
            var updateFeedUrl = GetString(root, "updateFeedUrl") ?? fallback.UpdateFeedUrl;

            // The old Netlify feed is retired: an existing launcher.json must not keep polling a dead URL.
            if (IsRetiredFeed(updateFeedUrl))
                updateFeedUrl = DefaultUpdateFeedUrl;

            return new LauncherConfig(ely, modrinthSection, GetString(root, "mcPath"), updateFeedUrl);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return fallback;
        }
    }

    private static string? GetString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>An empty value in launcher.json means "not configured", so the fallback wins.</summary>
    private static string? FirstNonEmpty(string? value, string? fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static int GetPort(JsonElement element, string propertyName, int fallback)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Number)
            return fallback;

        if (!value.TryGetInt32(out var port) || port is < 1 or > 65535)
            return fallback;

        return port;
    }

    private static bool GetBool(JsonElement element, string propertyName, bool fallback)
    {
        if (!element.TryGetProperty(propertyName, out var value))
            return fallback;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback
        };
    }
}
