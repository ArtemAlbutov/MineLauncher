namespace MineLauncher.Core.Configuration;

/// <summary>
/// Contents of <c>%APPDATA%\MineLauncher\launcher.json</c>. Missing sections keep their defaults,
/// so an empty/absent file simply disables the optional providers.
/// </summary>
/// <param name="GameDirectory">
/// Root of the Minecraft tree (versions/, libraries/, assets/) the launcher works on. Null means the built-in
/// default under <c>%APPDATA%\.minelauncher</c>.
/// </param>
public sealed record LauncherConfig(LauncherConfig.ElySection Ely, LauncherConfig.ModrinthSection Modrinth, string? GameDirectory = null, string? UpdateFeedUrl = null)
{
    public const int DefaultRedirectPort = 50877;

    /// <summary>Modrinth rejects requests without a descriptive User-Agent, hence the built-in default.</summary>
    public static readonly string DefaultModrinthUserAgent = LauncherVersion.UserAgent;

    public sealed record ModrinthSection(string UserAgent);

    /// <param name="UsePkce">
    /// Ely.by does not document PKCE support (2024 docs) and its token endpoint requires <c>client_secret</c>.
    /// The challenge is therefore opt-in: enable it only after the provider announces PKCE support.
    /// </param>
    public sealed record ElySection(string? ClientId, string? ClientSecret, int RedirectPort, bool UsePkce = false)
    {
        /// <summary>Loopback redirect URI that has to be registered in the Ely.by application settings.</summary>
        public string RedirectUri => $"http://127.0.0.1:{RedirectPort}/oauth/ely/";

        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
    }

    public static LauncherConfig Default { get; } = new(
        new ElySection(null, null, DefaultRedirectPort),
        new ModrinthSection(DefaultModrinthUserAgent));

    /// <summary>
    /// The "mcPath" property of <c>launcher.json</c>: the game root all launcher tabs and instances share.
    /// A relative path is resolved against the folder that contains the config file.
    /// </summary>
    public static string? GetGameDirectory(LauncherConfig config, string configFilePath)
    {
        var value = config.GameDirectory?.Trim();
        if (string.IsNullOrWhiteSpace(value))
            return null;

        try
        {
            return Path.IsPathRooted(value)
                ? Path.GetFullPath(value)
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(configFilePath) ?? string.Empty, value));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// Game root used when launcher.json has no "mcPath". A machine that already has a working launcher install
    /// keeps <c>%APPDATA%\.minelauncher</c>; a fresh install adopts an existing <c>%APPDATA%\.minecraft</c>
    /// (TLauncher, the official launcher), so worlds, resource packs and already downloaded versions stay where
    /// they are and switching launchers loses nothing.
    /// </summary>
    public static string GetDefaultGameDirectory()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var launcherRoot = Path.Combine(appData, ".minelauncher");
        var vanillaRoot = Path.Combine(appData, ".minecraft");

        // Only real installs count: libraries/ is created by the Ely agent cache on a fresh machine.
        var installed = Directory.Exists(Path.Combine(launcherRoot, "versions"))
                        || Directory.Exists(Path.Combine(launcherRoot, "modpacks"));
        if (installed)
            return launcherRoot;

        return Directory.Exists(vanillaRoot) ? vanillaRoot : launcherRoot;
    }

    /// <summary>Configured "mcPath" or the automatic choice above.</summary>
    public static string ResolveGameDirectory(LauncherConfig? config, string? configFilePath)
    {
        if (config is not null)
        {
            var configured = GetGameDirectory(config, configFilePath ?? string.Empty);
            if (configured is not null)
                return configured;
        }

        return GetDefaultGameDirectory();
    }
}
