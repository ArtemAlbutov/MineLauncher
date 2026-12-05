using Avalonia;
using CmlLib.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MineLauncher.App.Services;
using MineLauncher.App.ViewModels;
using MineLauncher.App.Views;
using MineLauncher.Core.Auth;
using MineLauncher.Core.Configuration;
using MineLauncher.Core.Java;
using MineLauncher.Core.ModLoaders;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Modrinth;
using MineLauncher.Core.Services;
using MineLauncher.Core.Settings;
using MineLauncher.Core.Skins;
using System.Net;

namespace MineLauncher.App;

internal static class Program
{
    public static IHost? Host { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        // A windowless build otherwise dies without a trace: keep every unhandled exception on disk and tell
        // the user where it is instead of leaving a vanished window.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            WriteCrashLog("AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrashLog("TaskScheduler", e.Exception);
            e.SetObserved();
        };

        try
        {
            // Velopack hooks (install/update/uninstall) must run before anything else.
            Velopack.VelopackApp.Build().Run();

            // One launcher per user: two instances write the same accounts.json, launcher.json, registries and
            // manifests, and the last writer silently wins. A Local\ mutex only covers one Windows session, while
            // those files are per-user and shared by every session; the lock file is released by the OS on exit.
            using var singleInstance = AcquireSingleInstance(out var alreadyRunning);
            if (alreadyRunning)
            {
                ShowAlreadyRunning();
                return;
            }

            Host = CreateHostBuilder(args).Build();
            Host.Start();

            try
            {
                BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            }
            finally
            {
                Host.StopAsync().GetAwaiter().GetResult();
                Host.Dispose();
            }
        }
        catch (Exception ex)
        {
            var path = WriteCrashLog("Main", ex);
            ShowFatalError(path);
        }
    }

    /// <summary>Appends a timestamped crash report to <c>%APPDATA%\MineLauncher\logs\crash.log</c>.</summary>
    private static string WriteCrashLog(string source, Exception? exception)
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MineLauncher",
            "logs",
            "crash.log");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var text = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] {source}{Environment.NewLine}" +
                       $"{exception}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(path, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The crash itself is already fatal; a read-only profile must not throw from the handler.
        }

        return path;
    }

    private static void ShowFatalError(string logPath)
    {
        try
        {
            MessageBoxW(IntPtr.Zero,
                "MineLauncher аварийно завершился." + Environment.NewLine +
                "Подробности сохранены в:" + Environment.NewLine + logPath,
                "MineLauncher",
                0x00000010); // MB_ICONERROR
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    private static IHostBuilder CreateHostBuilder(string[] args) =>
        Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder(args)
            // The app is a windowless build: without a file sink every diagnostic of the mod installer
            // (a phantom entry dropped, the path that was checked, a refused install) is written nowhere.
            .ConfigureLogging(logging => logging.AddProvider(new LogFileSink()))
            .ConfigureServices((context, services) =>
            {
                services.AddSingleton(_ =>
                {
                    // The settings file also stores the Modrinth User-Agent; read it before any client is built.
                    var settingsStore = new SettingsStore();
                    var fallback = BuildElyFallback();
                    if (fallback.Modrinth.UserAgent != settingsStore.Current.ModrinthUserAgent)
                        fallback = fallback with { Modrinth = new LauncherConfig.ModrinthSection(settingsStore.Current.ModrinthUserAgent) };

                    return new LauncherConfigProvider(GetDefaultFilePath(), fallback);
                });
                services.AddHttpClient();

                // Every named client shares one tuned handler profile: a wider connection pool per server
                // (the parallel installers run up to sixteen downloads at a time), a stable pooled connection
                // for the whole session and transparent gzip/br for the JSON answers.
                services.ConfigureHttpClientDefaults(builder =>
                {
                    builder.ConfigurePrimaryHttpMessageHandler(CreateHttpHandler);
                    builder.SetHandlerLifetime(TimeSpan.FromMinutes(10));
                });

                services.AddSingleton<SettingsStore>();
                services.AddSingleton<ThemeService>();

                // A ~45 MB download is slower than the factory default 100 s timeout of a normal API call.
                services.AddSingleton(sp =>
                {
                    var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient("adoptium");
                    client.Timeout = TimeSpan.FromMinutes(30);
                    return new JavaManager(client, logger: sp.GetRequiredService<ILogger<JavaManager>>());
                });

                services.AddSingleton(_ => new AccountStore());
                services.AddSingleton(_ => new OfflineAuthProvider());
                services.AddSingleton<MicrosoftAuthProvider>();
                services.AddSingleton<ElyAuthProvider>();
                services.AddSingleton<AuthlibInjector>();

                // The game root ("mcPath" in launcher.json). Builds, installers and the game itself must all sit
                // on it: a build installed into the default folder and launched from another one is a build the
                // launcher cannot find ("Cannot find fabric-loader-...").
                services.AddSingleton(_ =>
                {
                    var config = _.GetRequiredService<LauncherConfigProvider>();
                    // Без "mcPath" папка выбирается автоматически: существующая установка лаунчера остаётся
                    // на месте, а свежая установка подхватывает уже существующую %APPDATA%\.minecraft.
                    var gameDirectory = LauncherConfig.ResolveGameDirectory(config.Config, config.FilePath);
                    return new MinecraftPath(gameDirectory);
                });

                // Exactly one CmlLib launcher for the whole app: two of them fetch and write the same
                // version_manifest_v2.json (the "file is used by another process" crash in Create build).
                services.AddSingleton(sp => MinecraftLaunchService.CreateSharedLauncher(sp.GetRequiredService<MinecraftPath>()));

                services.AddSingleton(sp => new MinecraftLaunchService(
                    gameDirectory: sp.GetRequiredService<MinecraftPath>().BasePath,
                    microsoftAuth: sp.GetRequiredService<MicrosoftAuthProvider>(),
                    authlibInjector: sp.GetRequiredService<AuthlibInjector>(),
                    settingsStore: sp.GetRequiredService<SettingsStore>(),
                    launcher: sp.GetRequiredService<MinecraftLauncher>(),
                    javaManager: sp.GetRequiredService<JavaManager>(),
                    logger: sp.GetRequiredService<ILogger<MinecraftLaunchService>>()));

                services.AddSingleton(sp => new ForgeInstaller(sp.GetRequiredService<MinecraftLauncher>()));
                services.AddSingleton(sp => new FabricInstaller(
                    sp.GetRequiredService<MinecraftLauncher>().MinecraftPath,
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient("fabric"),
                    sp.GetRequiredService<MinecraftLauncher>()));
                services.AddSingleton<IModLoaderInstaller>(sp => sp.GetRequiredService<ForgeInstaller>());
                services.AddSingleton<IModLoaderInstaller>(sp => sp.GetRequiredService<FabricInstaller>());
                // ModLoaderService takes the shared CmlLib launcher, not a path.
                services.AddSingleton(sp => new ModLoaderService(
                    sp.GetRequiredService<MinecraftLauncher>(),
                    sp.GetServices<IModLoaderInstaller>()));

                services.AddSingleton(sp => new ModrinthClient(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient("modrinth"),
                    sp.GetRequiredService<SettingsStore>().Current.ModrinthUserAgent));
                // A modpack or a large mod is far bigger than an API answer: the factory default of 100 s would
                // abort a slow but healthy download halfway. The client is a long-lived singleton, so the
                // timeout is raised once and applies to every file it streams.
                // The logger is what puts "why was this install refused" into %APPDATA%\MineLauncher\logs\launcher.log.
                services.AddSingleton(sp =>
                {
                    var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient("modrinth-files");
                    client.Timeout = TimeSpan.FromMinutes(30);
                    return new ModInstaller(
                        sp.GetRequiredService<ModrinthClient>(),
                        client,
                        sp.GetRequiredService<ILogger<ModInstaller>>());
                });

                services.AddSingleton<OfflineSkinProvider>();
                services.AddSingleton<MicrosoftSkinProvider>();
                services.AddSingleton<ElySkinProvider>();
                services.AddSingleton(sp => new SkinService(new ISkinProvider[]
                {
                    sp.GetRequiredService<MicrosoftSkinProvider>(),
                    sp.GetRequiredService<ElySkinProvider>(),
                    sp.GetRequiredService<OfflineSkinProvider>()
                }));

                services.AddSingleton<UpdateService>();
                services.AddSingleton<LogDirectoryProvider>();
                services.AddSingleton<LogsViewModel>();
                services.AddSingleton<SettingsViewModel>();
                services.AddSingleton<ModsCatalogViewModel>();
                // Description translator: the free Google endpoint needs no key, only a JSON-free client.
                services.AddSingleton(sp => new TranslateService(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient("translate")));
                services.AddSingleton(sp => new ModDetailsViewModel(
                    sp.GetRequiredService<ModrinthClient>(),
                    sp.GetRequiredService<ModInstaller>(),
                    sp.GetRequiredService<TranslateService>(),
                    () => sp.GetRequiredService<ModsCatalogViewModel>().SelectedModpack,
                    manifest => ModpackPaths.GetFolder(ModpackPaths.GetRootDirectory(), manifest)));
                services.AddSingleton<ModpackRegistry>();
                services.AddSingleton(sp =>
                {
                    // Same reason as the mod files: import streams the archive, and a slow link must not be
                    // cut off by the 100 s factory default.
                    var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient("modpack-files");
                    client.Timeout = TimeSpan.FromMinutes(30);
                    return new ModpackImporter(
                        client,
                        versionName => Directory.Exists(Path.Combine(
                            sp.GetRequiredService<MinecraftLaunchService>().GameDirectory, "versions", versionName)));
                });
                services.AddSingleton<ModpackExporter>();
                services.AddSingleton<IConfirmationService, DialogConfirmationService>();
                services.AddSingleton<ModpackLinker>();
                services.AddSingleton<CustomBuildService>();
                services.AddSingleton<ModpackTrashService>();
                services.AddSingleton<AttachedBuildService>();
                services.AddSingleton<ClipboardService>();

                services.AddSingleton<FilePickerService>();
                // Singleton, like ModpacksViewModel that holds it: the dialog view model resets its own form in
                // EnsureLoadedAsync (PrepareForNewDialog), so every open starts clean.
                services.AddSingleton<CreateBuildViewModel>();

                // The modpacks screen lists builds as soon as it is built, so building it at startup means the
                // saved build is active (and the catalog scans its folder) without opening the modpacks tab first.
                services.AddSingleton(_ =>
                {
                    var modpacks = new ModpacksViewModel(
                        _.GetRequiredService<ModpackRegistry>(),
                        _.GetRequiredService<ModpackImporter>(),
                        _.GetRequiredService<ModpackExporter>(),
                        _.GetRequiredService<ModpackLinker>(),
                        _.GetRequiredService<ModLoaderService>(),
                        _.GetRequiredService<MinecraftLaunchService>(),
                        _.GetRequiredService<FilePickerService>(),
                        _.GetRequiredService<CustomBuildService>(),
                        _.GetRequiredService<CreateBuildViewModel>(),
                        _.GetRequiredService<ModrinthClient>(),
                        _.GetRequiredService<IHttpClientFactory>().CreateClient("modpack-files"),
                        _.GetRequiredService<ModpackTrashService>(),
                        _.GetRequiredService<AttachedBuildService>(),
                        _.GetRequiredService<IConfirmationService>());

                    // The view model refreshes itself once in its constructor: a second refresh here raced it
                    // (two rebuilds of the same list at startup) and is not needed.
                    return modpacks;
                });
                services.AddSingleton<MainWindowViewModel>();
                services.AddSingleton<MainWindow>();
            });

    /// <summary>
    /// Connection profile shared by every named client built through <see cref="IHttpClientFactory"/>.
    /// A pool of 32 sockets per server lets the parallel mod/modpack installers keep their workers busy;
    /// the factory's own default budget would otherwise serialize them behind one connection per server.
    /// Pooled connections live ten minutes so a page of cards does not re-handshake for each icon, and
    /// compressed answers are accepted.
    /// </summary>
    internal static SocketsHttpHandler CreateHttpHandler() => new()
    {
        MaxConnectionsPerServer = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        AutomaticDecompression = DecompressionMethods.All,
        EnableMultipleHttp2Connections = true
    };

    /// <summary>Ely.by client credentials from appsettings.json; launcher.json values win when present.</summary>
    private static LauncherConfig BuildElyFallback()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            // Shipped secret of the distributed build; absent in a plain source checkout.
            .AddJsonFile("appsettings.Release.json", optional: true, reloadOnChange: false)
            // Debug-only local override, never shipped.
            .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false)
            .Build();

        var ely = configuration.GetSection("Ely");
        var modrinth = configuration.GetSection("Modrinth");

        var port = ely.GetValue<int?>(nameof(LauncherConfig.ElySection.RedirectPort)) ?? LauncherConfig.DefaultRedirectPort;
        // Off unless the provider supports PKCE; see LauncherConfig.ElySection.UsePkce.
        var usePkce = ely.GetValue<bool?>("Pkce") ?? false;
        var userAgent = modrinth[nameof(LauncherConfig.ModrinthSection.UserAgent)];
        var updateFeedUrl = configuration["Update:FeedUrl"];

        return new LauncherConfig(
            new LauncherConfig.ElySection(
                ely[nameof(LauncherConfig.ElySection.ClientId)],
                ely[nameof(LauncherConfig.ElySection.ClientSecret)],
                port is >= 1 and <= 65535 ? port : LauncherConfig.DefaultRedirectPort,
                usePkce),
            new LauncherConfig.ModrinthSection(
                string.IsNullOrWhiteSpace(userAgent) ? LauncherConfig.DefaultModrinthUserAgent : userAgent),
            UpdateFeedUrl: string.IsNullOrWhiteSpace(updateFeedUrl) ? null : updateFeedUrl.Trim());
    }

    private static string? GetDefaultFilePath() => LauncherConfigProvider.GetDefaultFilePath();

    /// <summary>
    /// Lock over the shared <c>%APPDATA%\MineLauncher</c> files. The stream is held for the process lifetime;
    /// <see cref="FileShare.None"/> makes a second process fail to open it, and the OS drops the handle on a crash,
    /// so there is never a stale lock. A profile that cannot be written starts without the lock instead of refusing
    /// to launch.
    /// </summary>
    private static FileStream? AcquireSingleInstance(out bool alreadyRunning)
    {
        alreadyRunning = false;

        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "MineLauncher");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "launcher.lock");

            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
            {
                // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION: another launcher holds the file.
                alreadyRunning = true;
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Read-only or locked-down profile: no cross-process lock is possible, the launcher still starts.
        }

        return null;
    }

    /// <summary>A second launch says so instead of fighting the first one over the same files.</summary>
    private static void ShowAlreadyRunning()
    {
        try
        {
            MessageBoxW(IntPtr.Zero,
                "MineLauncher уже запущен. Закройте его окно и запустите снова.",
                "MineLauncher",
                0x00000040); // MB_ICONINFORMATION
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // A platform without user32 has nothing to show; the process still exits cleanly.
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}

