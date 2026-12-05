using System.Diagnostics;
using System.Net;
using System.Text;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.Auth.Microsoft;
using CmlLib.Core.Installers;
using CmlLib.Core.ProcessBuilder;
using CmlLib.Core.VersionLoader;
using CmlLib.Core.VersionMetadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.Core.Auth;
using MineLauncher.Core.Configuration;
using MineLauncher.Core.Java;
using MineLauncher.Core.ModLoaders;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Settings;

namespace MineLauncher.Core.Services;

/// <remarks>
/// CmlLib keeps a downloader per launcher instance and rewrites <c>version_manifest_v2.json</c> while several
/// callers may read it, which surfaced as "file is used by another process". The instance is therefore shared
/// (registered as a singleton in DI) and every operation that touches the CmlLib caches — version listing,
/// install/build and the loader installers — is serialized through one <see cref="SemaphoreSlim"/>.
/// </remarks>
public sealed class MinecraftLaunchService
{
    private readonly MinecraftPath _path;
    private readonly MinecraftLauncher _launcher;
    private readonly MicrosoftAuthProvider? _microsoftAuth;
    private readonly AuthlibInjector? _authlibInjector;
    private readonly SettingsStore? _settingsStore;
    private readonly JavaManager? _javaManager;
    private readonly ILogger<MinecraftLaunchService> _logger;

    /// <summary>One manifest/version-file operation at a time; waiting for a running game is not included.</summary>
    private readonly SemaphoreSlim _gate = OperationGate;

    /// <summary>
    /// Process-wide install progress: the status bar subscribes to it, so a download is visible in the UI no
    /// matter which screen started it.
    /// </summary>
    public static InstallProgressHub ProgressHub { get; } = new();

    public MinecraftLaunchService(
        string? gameDirectory = null,
        MicrosoftAuthProvider? microsoftAuth = null,
        AuthlibInjector? authlibInjector = null,
        SettingsStore? settingsStore = null,
        MinecraftLauncher? launcher = null,
        JavaManager? javaManager = null,
        ILogger<MinecraftLaunchService>? logger = null,
        LauncherConfig? config = null,
        string? configFilePath = null)
    {
        // The game root is a launcher-wide decision (launcher.json, "mcPath"): every service built without an
        // explicit folder has to land on the same one, otherwise the builds, the installers and the launch
        // look at different versions/ folders.
        gameDirectory ??= config is null ? null : LauncherConfig.GetGameDirectory(config, configFilePath ?? "");

        var root = string.IsNullOrWhiteSpace(gameDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minelauncher")
            : gameDirectory;

        _path = launcher?.MinecraftPath ?? new MinecraftPath(root);
        _launcher = launcher ?? CreateSharedLauncher(_path);
        _microsoftAuth = microsoftAuth;
        _authlibInjector = authlibInjector;
        _settingsStore = settingsStore;
        _javaManager = javaManager;
        _logger = logger ?? NullLogger<MinecraftLaunchService>.Instance;

        // The launch service is the one place that knows where the game lives: log it once, absolutely.
        _logger.LogInformation("Игровая папка лаунчера: {BasePath} (версии: {Versions})", _path.BasePath, _path.Versions);
    }

    /// <summary>
    /// Path shared by the whole app: the launcher, the mod loader installers and the version listing.
    /// Every instance built on it queues on the same <see cref="OperationGate"/>.
    /// </summary>
    public static readonly MinecraftPath SharedPath = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minelauncher"));

    /// <summary>
    /// Process-wide lock over the CmlLib caches. <see cref="SharedPath"/> is a static, so instances created
    /// outside DI (tests, the modpack launcher) must not read/write the same files concurrently either.
    /// </summary>
    internal static SemaphoreSlim OperationGate { get; } = new(1, 1);

    /// <summary>The shared CmlLib launcher (one downloader, one version loader for the whole process).</summary>
    public static MinecraftLauncher CreateSharedLauncher(MinecraftPath? path = null)
    {
        // CreateDefault() builds a launcher on CmlLib's own default root (%APPDATA%\.minecraft), and with an
        // explicit VersionLoader that default is final: the MinecraftPath has to be passed in the parameters,
        // otherwise everything is installed and launched from ".minecraft" while this launcher reports the
        // configured folder.
        var target = path ?? SharedPath;
        var parameters = MinecraftLauncherParameters.CreateDefault();
        parameters.MinecraftPath = target;
        parameters.HttpClient = SharedHttpClient.Value;

        // Only one JSON loader: a second Mojang loader would fetch the same manifest for every call.
        // The v1 manifest is the one CmlLib 4.1.0 defaults to; the cached files stay compatible with it.
        parameters.VersionLoader = new VersionLoaderCollection
        {
            new LocalJsonVersionLoader(target),
            new MojangJsonVersionLoader(parameters.HttpClient)
        };

        // CmlLib's default installer runs four checkers and eight downloaders and verifies the SHA-1 of every
        // single file on every launch. On an installed version that means hashing thousands of assets (minutes
        // of disk work) and re-downloading anything whose hash does not match. Existing files are now accepted
        // by size alone, and more of them travel at once.
        parameters.GameInstaller = new ParallelGameInstaller(
            InstallCheckerCount,
            InstallDownloaderCount,
            InstallQueueCapacity,
            parameters.HttpClient)
        {
            CheckFileSize = true,
            CheckFileChecksum = false
        };

        var launcher = new MinecraftLauncher(parameters);

        // A launcher that does not sit on the requested folder is a silent misconfiguration: say it out loud.
        if (!string.Equals(launcher.MinecraftPath.BasePath, target.BasePath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"CmlLib игнорирует игровую папку: запрошена {target.BasePath}, получена {launcher.MinecraftPath.BasePath}");
        }

        return launcher;
    }

    /// <summary>
    /// Runs <paramref name="work"/> while holding <see cref="OperationGate"/>. Nested calls (the loader installers
    /// run inside the build pipeline) are detected through <see cref="IsGateHeldInCurrentFlow"/> and run directly.
    /// </summary>
    public static async Task<T> RunSerializedAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default)
    {
        if (IsGateHeldInCurrentFlow())
            return await work().ConfigureAwait(false);

        await OperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        EnterGateFlow();
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            LeaveGateFlow();
            OperationGate.Release();
        }
    }

    /// <summary>Awaitable variant of <see cref="RunSerializedAsync{T}"/> for work without a result.</summary>
    public static async Task RunSerializedAsync(Func<Task> work, CancellationToken cancellationToken = default)
    {
        if (IsGateHeldInCurrentFlow())
        {
            await work().ConfigureAwait(false);
            return;
        }

        await OperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        EnterGateFlow();
        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            LeaveGateFlow();
            OperationGate.Release();
        }
    }

    /// <summary>
    /// One connection pool for every CmlLib call: the launcher keeps it for its whole lifetime.
    /// <para>
    /// The pool has to be wider than <see cref="InstallDownloaderCount"/>: besides the game files CmlLib
    /// fetches the manifest and the asset index over the same client, and pooled connections are reused
    /// for the whole session instead of a fresh TLS handshake per file.
    /// </para>
    /// </summary>
    private static readonly Lazy<HttpClient> SharedHttpClient = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 128,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = DecompressionMethods.All,
            EnableMultipleHttp2Connections = true
        };

        // A big library on a slow link can legitimately take minutes when the pool is busy; the default
        // 100 s per request would abort that download and fail the whole install.
        var client = new HttpClient(new CountingHandler(handler)) { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(LauncherVersion.UserAgent);
        return client;
    });

    /// <summary>Files checked in parallel when an install starts (existence and size only).</summary>
    internal const int InstallCheckerCount = 16;

    /// <summary>Files downloaded in parallel. The Mojang CDN serves this many connections per client well.</summary>
    internal const int InstallDownloaderCount = 32;

    /// <summary>Queue between the checker and downloader stages: a big install must not stall the pipeline.</summary>
    internal const int InstallQueueCapacity = 8192;

    /// <summary>
    /// Gate nesting depth for the current async flow. <see cref="AsyncLocal{T}"/> follows the execution
    /// context across <c>await</c> (a thread-static counter would leak to whatever thread resumes the continuation
    /// and make an unrelated caller believe the gate is already taken).
    /// </summary>
    private static readonly AsyncLocal<int> GateDepth = new();

    private static bool IsGateHeldInCurrentFlow() => GateDepth.Value > 0;

    private static void EnterGateFlow() => GateDepth.Value++;

    private static void LeaveGateFlow() => GateDepth.Value--;



    public string GameDirectory => _path.BasePath;

    /// <summary>RAM used when the caller has no explicit value (the settings default, 4 GB out of the box).</summary>
    public int DefaultMaxRamMb => _settingsStore?.Current.DefaultMaxRamMb ?? 4096;

    /// <summary>
    /// Runs the whole install + launch pipeline with a callback for every Minecraft log line,
    /// including the ones written before the game window appeared.
    /// </summary>
    public async Task<LaunchResult> LaunchWithLogsAsync(
        string versionName,
        string? gameDirectory,
        StoredAccount account,
        int maxRamMb,
        IProgress<InstallerProgressChangedEventArgs>? progress,
        Action<LogLine> onLog,
        CancellationToken cancellationToken = default)
    {
        EventHandler<LogLine> handler = (_, line) => onLog(line);
        LogReceived += handler;
        try
        {
            return await LaunchAsync(versionName, gameDirectory, account, maxRamMb, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            LogReceived -= handler;
        }
    }

    /// <summary>Raised for every line the started game writes to stdout/stderr.</summary>
    public event EventHandler<LogLine>? LogReceived;

    /// <summary>
    /// Raised on a background thread exactly once when the game process exits. After the game is closed
    /// the launcher window is shown again; the handlers must marshal to the UI thread themselves.
    /// </summary>
    public event EventHandler<GameExitedEventArgs>? GameExited;

    /// <summary>CmlLib path/launcher of the shared game root; reused by the mod loader installers.</summary>
    public MinecraftPath MinecraftPath => _path;

    public MinecraftLauncher Launcher => _launcher;

    /// <summary>
    /// Release versions for the vanilla picker without installing anything.
    /// <para>
    /// The list comes from <see cref="MinecraftLauncher.GetAllVersionsAsync"/>, which merges the folders of
    /// <c>versions/</c> with the Mojang manifest. CmlLib reports a local folder as <c>Type = "local"</c> and,
    /// because it is merged first, it shadows the manifest entry of the same name. Filtering by
    /// <c>Type = "release"</c> therefore dropped exactly the versions that were already installed: once
    /// <c>versions/1.20.1</c> existed, 1.20.1 could no longer be chosen for a new build. The release test is
    /// the name (plain digits and dots — no snapshot or loader build matches it), not the metadata source.
    /// </para>
    /// Shares the serialized CmlLib path, so it never races with an install or with another caller
    /// reading the same manifest: the answer is a <c>version_manifest_v2.json</c> race no more.
    /// </summary>
    public Task<IReadOnlyList<string>> GetRemoteVersionsAsync(CancellationToken cancellationToken = default)
        => RunSerializedAsync(async () =>
        {
            var collection = await _launcher.GetAllVersionsAsync(cancellationToken).ConfigureAwait(false);

            var all = collection.ToList();

            // Releases only: snapshots, old_alpha and old_beta never belong in the picker, and a name that is
            // not plain digits and dots is not vanilla ("rd-132211", "13w41b"). Both numbering schemes are
            // ordered by the same comparer: 26.1 (2026) > 1.21.11 > 1.21.10 > 1.21.9.
            var valid = SelectPickerVersions(all);

            _logger.LogInformation(
                "Найдено версий: {Total}, из них релизов для списка: {Valid}. Первая версия: {First}",
                all.Count, valid.Count, valid.Count > 0 ? valid[0] : "нет");

            // The drop of a version is never silent: the log names what the collection offered and what was dropped.
            var dropped = all.Where(v => !MinecraftVersionOrder.IsReleaseName(v.Name))
                .Select(v => $"{v.Name} ({v.Type ?? "?"})")
                .ToList();
            if (dropped.Count > 0)
                _logger.LogDebug("Отброшено версий с неожиданным именем: {Names}", string.Join(", ", dropped));

            return valid;
        }, cancellationToken);

    /// <summary>
    /// Version names the "Create build" picker offers, from the merged CmlLib collection. Local folders
    /// (<c>Type = "local"</c>) are deliberately included: they shadow the same release of the Mojang manifest,
    /// so relying on <c>Type = "release"</c> would hide every already installed version.
    /// </summary>
    internal static IReadOnlyList<string> SelectPickerVersions(IEnumerable<IVersionMetadata> versions)
        => MinecraftVersionOrder.OrderForPicker(versions.Select(version => version.Name));

    /// <summary>
    /// Launches a version on behalf of a stored account (offline, Microsoft, Ely.by). When <paramref name="gameDirectory"/>
    /// differs from the main game directory (a modpack folder) the game runs with a private
    /// <see cref="MinecraftPath"/> rooted there, while libraries/versions/assets stay shared with the main
    /// game directory (usually via junctions created by the modpack linker).
    /// </summary>
    public async Task<LaunchResult> LaunchAsync(
        string versionName,
        string? gameDirectory,
        StoredAccount account,
        int maxRamMb,
        IProgress<InstallerProgressChangedEventArgs>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(versionName))
            return new LaunchResult(false, 0, versionName, account.Username, "Версия не выбрана");

        // The version id becomes versions/<name>/<name>.json. A hand-edited manifest must not turn it into a path.
        if (!ModpackManifest.IsValidVersionName(versionName))
            return new LaunchResult(false, 0, versionName, account.Username, "Некорректное имя версии для запуска");

        if (string.IsNullOrWhiteSpace(account.Username))
            return new LaunchResult(false, 0, versionName, account.Username, "Ник не задан");

        var isEly = string.Equals(account.ProviderId, "ely", StringComparison.OrdinalIgnoreCase);

        try
        {
            var runPath = _path;
            var launcher = _launcher;

            if (!string.IsNullOrWhiteSpace(gameDirectory) &&
                !string.Equals(Path.GetFullPath(gameDirectory), Path.GetFullPath(_path.BasePath), StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(gameDirectory))
                    return new LaunchResult(false, 0, versionName, account.Username, "Папка модпака не найдена");

                runPath = CreateSharedPath(gameDirectory);

                // versions/ and libraries/ are shared through junctions, so the main launcher sees this version too.
                // A modpack shares versions/ through a junction, so the main launcher usually knows it already;
                // with a copy fallback (no junction) the version lives only in the modpack folder.
                if (launcher.Versions is null || !launcher.Versions.Contains(versionName))
                    launcher = CreateSharedLauncher(runPath);
            }

            var session = await CreateSessionAsync(account, cancellationToken).ConfigureAwait(false);
            if (session is null)
                return new LaunchResult(false, 0, versionName, account.Username,
                    "Не удалось получить сессию аккаунта, выполните повторный вход");

            var settings = _settingsStore?.Current ?? new LauncherSettings();

            // Explicit path wins; otherwise the version-appropriate JRE is provisioned once and reused.
            var javaPath = ResolveJavaPath(settings.JavaPath);
            if (javaPath is null && settings.AutoDownloadJava && _javaManager is not null)
            {
                var requiredJava = JavaManager.GetRequiredJavaVersion(versionName);
                var javaProgress = new Progress<string>(message => RaiseLog("launcher", message));
                var java = await _javaManager
                    .EnsureJavaAsync(requiredJava, javaProgress, cancellationToken)
                    .ConfigureAwait(false);

                if (java is { Success: true, JavaPath: not null })
                {
                    // An already installed runtime is silent on the progress channel; say which one is used.
                    RaiseLog("launcher", $"Java {requiredJava}: {java.JavaPath}");
                    javaPath = java.JavaPath;
                }
                else
                {
                    RaiseLog("launcher",
                        $"Java {requiredJava} не подготовлена: {java.ErrorMessage}. Запуск продолжит CmlLib.");
                }
            }

            var extraJvmArguments = new List<MArgument>();
            if (isEly)
            {
                var agent = await EnsureElyAgentAsync(cancellationToken).ConfigureAwait(false);
                if (agent.JarPath is null)
                    return new LaunchResult(false, 0, versionName, account.Username, $"Ely-запуск недоступен: {agent.Error}");

                extraJvmArguments.Add(new MArgument($"-javaagent:{agent.JarPath}=ely.by"));
            }

            foreach (var argument in settings.ExtraJvmArgs)
                extraJvmArguments.Add(new MArgument(argument));

            // The CmlLib caches are process-wide files: install and argument building are serialized, the
            // game process itself starts after the gate is released (nobody waits for the game to exit).
            var process = await RunSerializedAsync(async () =>
            {
                // A missing versions/ folder is what ends "Cannot find fabric-loader-...-1.21.11": create the whole
                // tree up front instead of hoping CmlLib makes it (a permission or path bug there is silent).
                var versionsDirectory = EnsureVersionsDirectory(runPath);

                // CmlLib caches the version list of its launcher. A loader installed after this launcher was
                // created (a fresh build, a hand-edited manifest) is invisible until the list is read again,
                // and BuildProcessAsync then fails with "Cannot find fabric-loader-...-1.21.11".
                await RefreshVersionsAsync(launcher, versionName, runPath, cancellationToken)
                    .ConfigureAwait(false);

                // Still missing on disk: install the loader right now, whatever the manifest claims. The check used
                // to be skipped when the launcher sat on runPath, which is exactly the "Cannot find" case.
                if (!IsVersionOnDisk(versionsDirectory, versionName))
                {
                    // The base game first: a loader can only be installed on a version CmlLib actually has, and
                    // "create build" installs the loader alone. Everything is written into versionsDirectory,
                    // i.e. the launcher's own game folder — never into another launcher's tree.
                    await EnsureBaseVersionAsync(launcher, versionName, versionsDirectory, cancellationToken)
                        .ConfigureAwait(false);

                    LogBoth($"Версия «{versionName}» отсутствует в {versionsDirectory}: принудительная установка загрузчика");
                    await TryRepairLoaderAsync(launcher, versionName, cancellationToken).ConfigureAwait(false);
                }

                await LogVersionsBeforeLaunchAsync(launcher, versionName, versionsDirectory, runPath, cancellationToken)
                    .ConfigureAwait(false);

                                // InstallAsync with the progress callbacks: InstallAndBuildProcessAsync in 4.1.0 drops them (bug).
                var installKey = "launch:" + versionName;
                using (ProgressHub.Begin(installKey, "Проверка файлов", $"Версия {versionName}"))
                {
                    try
                    {
                        await launcher.InstallAsync(versionName, new HubProgress(ProgressHub, installKey, "Скачивание", progress), null, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The full stack goes to the log file: this is the error the window only shortens to a status line.
                        LogError($"InstallAsync «{versionName}» упал", ex);
                        throw;
                    }
                }

                // Force CmlLib to read versions/ again so it sees the loader that was just installed there.
                await launcher.GetAllVersionsAsync(cancellationToken).ConfigureAwait(false);

                // Still unknown to this launcher (it was built on another root, or its cached list is stale):
                // build it on runPath (never mutates "launcher" from a lambda).
                RefreshLauncher(ref launcher, runPath, versionName);

                var launchOption = new MLaunchOption
                {
                    Session = session,
                    Path = runPath,
                    MaximumRamMb = maxRamMb,
                    ScreenWidth = settings.ScreenWidth,
                    ScreenHeight = settings.ScreenHeight,
                    JavaPath = javaPath,
                    ExtraJvmArguments = extraJvmArguments
                };

                try
                {
                    return await launcher.BuildProcessAsync(versionName, launchOption, cancellationToken).ConfigureAwait(false);
                }
                catch (KeyNotFoundException ex)
                {
                    // CmlLib looked the version up in a list it had cached before the loader was installed.
                    // Repair the loader, read the folder again and build once more instead of failing the launch.
                    LogError($"BuildProcessAsync «{versionName}» не нашёл версию, повторная установка", ex);
                    var repaired = await TryRepairLoaderAsync(launcher, versionName, cancellationToken).ConfigureAwait(false);
                    await launcher.GetAllVersionsAsync(cancellationToken).ConfigureAwait(false);
                    RefreshLauncher(ref launcher, runPath, versionName);

                    if (!repaired && !IsVersionOnDisk(versionsDirectory, versionName))
                    {
                        LogBoth($"Версия «{versionName}» отсутствует в {versionsDirectory} и не восстановлена");
                    }

                    return await launcher.BuildProcessAsync(versionName, launchOption, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogError($"BuildProcessAsync «{versionName}» упал", ex);
                    throw;
                }
            }, cancellationToken).ConfigureAwait(false);

            var arguments = process.StartInfo.Arguments ?? string.Empty;

            if (isEly)
            {
                // CmlLib 4.1.0 emits ExtraJvmArguments after -cp, which is too late for a java agent.
                var (reordered, isPresent) = MoveJavaAgentToFront(arguments);
                if (!isPresent)
                    return new LaunchResult(false, 0, versionName, account.Username,
                        "authlib-injector не найден в аргументах запуска, Ely-запуск отменён");

                if (!IsJavaAgentFirst(reordered))
                    return new LaunchResult(false, 0, versionName, account.Username,
                        "internal error: MoveJavaAgentToFront failed, report");

                arguments = reordered;
                process.StartInfo.Arguments = arguments;
            }

            // A build starts with the player's own keybinds and server list instead of a blank file.
            SeedPlayerFiles(runPath.BasePath);

            // The language is a property of the game directory, so it is written before the process starts.
            EnsureRussianLanguage(runPath.BasePath);

            AttachOutputCapture(process.StartInfo);
            process.EnableRaisingEvents = true;
            process.OutputDataReceived += (_, e) => RaiseLog("stdout", e.Data);
            process.ErrorDataReceived += (_, e) => RaiseLog("stderr", e.Data);
            process.Exited += (_, _) =>
            {
                var exitCode = SafeExitCode(process);
                RaiseLog("launcher", $"Minecraft завершился (код {exitCode})");
                RaiseGameExited(process.Id, exitCode);
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            return new LaunchResult(true, process.Id, versionName, account.Username);
        }
        catch (OperationCanceledException)
        {
            return new LaunchResult(false, 0, versionName, account.Username, "Запуск отменён");
        }
        catch (Exception ex)
        {
            LogError($"Запуск «{versionName}» провалился", ex);
            return new LaunchResult(false, 0, versionName, account.Username, ex.Message);
        }
    }

    /// <summary>
    /// Writes <c>lang:ru_ru</c> into <c>options.txt</c> of the game directory before the game starts.
    /// A missing file is created with that single line; an existing <c>lang:</c> line is replaced in place
    /// and every other option is preserved. Legacy <c>lang:ru_RU</c> spellings are normalised too.
    /// Returns false when the file cannot be written; the launch itself must not fail because of it.
    /// </summary>
    public static bool EnsureRussianLanguage(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
            return false;

        try
        {
            Directory.CreateDirectory(gameDirectory);
            var path = Path.Combine(gameDirectory, "options.txt");

            if (!File.Exists(path))
            {
                // FileShare.ReadWrite: a game (or another launcher process) may hold options.txt open.
                using var created = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(created, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                writer.Write(GameRussianLanguage + Environment.NewLine);
                return true;
            }

            string[] lines;
            using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var streamReader = new StreamReader(reader, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                lines = streamReader.ReadToEnd().Replace("\r\n", "\n").Split('\n');
                if (lines.Length > 0 && lines[^1].Length == 0)
                    Array.Resize(ref lines, lines.Length - 1);
            }

            var updated = new string[lines.Length];
            var found = false;

            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].StartsWith("lang:", StringComparison.OrdinalIgnoreCase))
                {
                    updated[i] = GameRussianLanguage;
                    found = true;
                }
                else
                {
                    updated[i] = lines[i];
                }
            }

            if (found && lines.SequenceEqual(updated, StringComparer.Ordinal))
                return true;

            if (!found)
            {
                Array.Resize(ref updated, updated.Length + 1);
                updated[^1] = GameRussianLanguage;
            }

            using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            using var targetWriter = new StreamWriter(target, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            foreach (var line in updated)
                targetWriter.WriteLine(line);

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            System.Diagnostics.Debug.WriteLine($"options.txt lang update failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>The exact <c>options.txt</c> line the game expects for Russian.</summary>
    internal const string GameRussianLanguage = "lang:ru_ru";

    /// <summary>Per-player files copied from the shared game root into a build that has none of its own.</summary>
    private static readonly string[] PlayerFiles = { "options.txt", "servers.dat" };

    /// <summary>
    /// Copies <c>options.txt</c> and <c>servers.dat</c> from the shared game root into a build that has none yet.
    /// A player switching from another launcher keeps keybinds, video settings and the server list; the files are
    /// copied, not linked, so a build can change its options without touching the root.
    /// </summary>
    private void SeedPlayerFiles(string buildDirectory)
    {
        if (string.IsNullOrWhiteSpace(buildDirectory))
            return;

        try
        {
            if (string.Equals(Path.GetFullPath(buildDirectory), Path.GetFullPath(_path.BasePath), StringComparison.OrdinalIgnoreCase))
                return;

            foreach (var name in PlayerFiles)
            {
                var source = Path.Combine(_path.BasePath, name);
                var target = Path.Combine(buildDirectory, name);
                if (File.Exists(source) && !File.Exists(target))
                {
                    Directory.CreateDirectory(buildDirectory);
                    File.Copy(source, target);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The game creates its own files; a failed seed is not a failed launch.
        }
    }

    /// <summary>A faulty exit handler must never crash the process-exit thread.</summary>
    private void RaiseGameExited(int processId, int exitCode)
    {
        try
        {
            GameExited?.Invoke(this, new GameExitedEventArgs(processId, exitCode));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    /// <summary>
    /// Build directory whose shared folders point at the main game directory. A folder that already holds real
    /// content stays local: an attached instance owns its <c>versions/</c>, and replacing it with the launcher's
    /// list would make a version that exists only in that instance impossible to launch.
    /// </summary>
    private MinecraftPath CreateSharedPath(string gameDirectory)
    {
        // Same layout as _path: the primary game directory under the instance's own root, the shared folders
        // under _path's own root. Using _path.Versions here would break when _path is itself a modpack root (its
        // versions/ is a junction to the shared one): the modpack launcher would then never find the main game dir.
        // Never SharedPath here: that static is only the default root, the configured "mcPath" replaces it.
        var path = new MinecraftPath(gameDirectory);
        path.Library = ChooseSharedFolder(path.Library, _path.Library);
        path.Versions = ChooseSharedFolder(path.Versions, _path.Versions);
        path.Resource = ChooseSharedFolder(path.Resource, _path.Resource);
        path.Assets = ChooseSharedFolder(path.Assets, _path.Assets);
        path.Runtime = ChooseSharedFolder(path.Runtime, _path.Runtime);
        path.CreateDirs();
        return path;
    }

    /// <summary>
    /// Real content means "this folder belongs to the build"; a missing, empty or junction folder is shared.
    /// An imported modpack links its folders to the main game directory (junction), an attached instance keeps
    /// its own real folders.
    /// </summary>
    internal static string ChooseSharedFolder(string localPath, string sharedPath)
        => HasLocalContent(localPath) ? localPath : sharedPath;

    private static bool HasLocalContent(string path)
    {
        try
        {
            if (!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return false;

            return Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            // An unreadable folder is treated as shared: the launch must still find the main game files.
            return false;
        }
    }

    /// <summary>
    /// Reads the version list of <paramref name="launcher"/> again, so a loader that was installed after the
    /// launcher was created is visible to <c>InstallAsync</c>/<c>BuildProcessAsync</c>, and writes what it found to
    /// the log. A loader build that is genuinely missing is installed once more instead of failing the launch.
    /// Must run inside <see cref="RunSerializedAsync{T}"/>: CmlLib rewrites its cached manifest.
    /// </summary>
    private async Task RefreshVersionsAsync(
        MinecraftLauncher launcher,
        string versionName,
        MinecraftPath runPath,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> names;
        try
        {
            var collection = await launcher.GetAllVersionsAsync(cancellationToken).ConfigureAwait(false);
            names = collection.Select(v => v.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A manifest that cannot be read must not block the launch: CmlLib reports the real error itself.
            RaiseLog("launcher", $"Не удалось обновить список версий: {ex.Message}");
            return;
        }

        var found = names.Contains(versionName, StringComparer.OrdinalIgnoreCase)
                    || launcher.Versions?.Contains(versionName) == true;
        RaiseLog("launcher",
            $"Доступно версий: {names.Count} (папка {runPath.BasePath}). «{versionName}» {(found ? "найдена" : "не найдена")}.");
        RaiseLog("launcher", names.Count > 0 ? "Версии: " + string.Join(", ", names) : "Список версий пуст");

        if (found)
            return;

        // The loader of this build was never installed (or its folder was deleted): install it now, which is
        // exactly what wrote this version the first time.
        var repaired = await TryRepairLoaderAsync(launcher, versionName, cancellationToken).ConfigureAwait(false);
        RaiseLog("launcher", repaired
            ? $"Загрузчик доустановлен: «{versionName}»"
            : $"Версия «{versionName}» отсутствует на диске, запуск невозможен");
    }

    /// <summary>
    /// Replaces <paramref name="launcher"/> with one built on <paramref name="runPath"/> when that launcher
    /// cannot see <paramref name="versionName"> in its version list. <c>versions/&lt;name&gt;/&lt;name&gt;.json</c>
    /// on disk is the proof: CmlLib's own list is only a cache of it.
    /// </summary>
    private static void RefreshLauncher(ref MinecraftLauncher launcher, MinecraftPath runPath, string versionName)
    {
        var alreadyOnRunPath = string.Equals(
            launcher.MinecraftPath.BasePath, runPath.BasePath, StringComparison.OrdinalIgnoreCase);

        if (alreadyOnRunPath && launcher.Versions?.Contains(versionName) == true)
            return;

        // Unknown to this launcher, or the wrong root: a fresh one on runPath reads versions/ from scratch
        // (LocalJsonVersionLoader), which is what makes BuildProcessAsync find the version.
        launcher = CreateSharedLauncher(runPath);
    }

    /// <summary>
    /// Installs the plain Minecraft version a loader build inherits from (<c>fabric-loader-0.20.1-1.21.11</c> →
    /// <c>1.21.11</c>) into <paramref name="versionsDirectory"/>, with live progress, before the loader runs.
    /// A build created in the launcher installs only the loader, so without this the base version would be
    /// pulled from whenever the launch happens — visible in the UI as "nothing is downloading" until it starts.
    /// </summary>
    private async Task EnsureBaseVersionAsync(
        MinecraftLauncher launcher,
        string versionName,
        string versionsDirectory,
        CancellationToken cancellationToken)
    {
        var baseName = ModLoaderService.Classify(versionName, InheritsFrom: null).McVersion;
        if (string.IsNullOrWhiteSpace(baseName) ||
            string.Equals(baseName, versionName, StringComparison.OrdinalIgnoreCase) ||
            IsVersionOnDisk(versionsDirectory, baseName))
        {
            return;
        }

        var installKey = "base:" + baseName;
        using (ProgressHub.Begin(installKey, "Версия игры", $"Minecraft {baseName}"))
        {
            try
            {
                await launcher.InstallAsync(baseName, new HubProgress(ProgressHub, installKey, "Скачивание"), null, cancellationToken)
                    .ConfigureAwait(false);
                LogBoth($"Версия Minecraft {baseName} установлена в {versionsDirectory}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The loader install below reports the real error if the base version is still missing.
                LogError($"Не удалось установить Minecraft {baseName}", ex);
            }
        }
    }

    /// <summary>
    /// Installs the loader a version name implies (<c>fabric-loader-{l}-{mc}</c>, <c>{mc}-forge-{l}</c>) when
    /// <c>versions/</c> lost it. A plain vanilla version is not repaired here: CmlLib installs it on its own.
    /// </summary>
    private async Task<bool> TryRepairLoaderAsync(
        MinecraftLauncher launcher,
        string versionName,
        CancellationToken cancellationToken)
    {
        try
        {
            // The same installers the "Create build" dialog uses: one code path for a version name and file layout.
            var fabric = ModLoaderService.Classify(versionName, InheritsFrom: null);
            IModLoaderInstaller? installer = fabric.Kind switch
            {
                ModLoaderIds.Fabric => new FabricInstaller(
                    launcher.MinecraftPath,
                    SharedHttpClient.Value,
                    launcher),
                ModLoaderIds.Forge => new ForgeInstaller(launcher),
                _ => null,
            };

            if (installer is null || string.IsNullOrWhiteSpace(fabric.LoaderVersion))
                return false;

            // The loader is visible in the UI as its own stage: installing it is a long download too.
            var installKey = "loader:" + versionName;
            var stageLabel = $"{fabric.Kind} {fabric.LoaderVersion}";

            string name;
            using (ProgressHub.Begin(installKey, stageLabel, $"Загрузчик {versionName}"))
            {
                var progress = new HubProgress(ProgressHub, installKey, stageLabel);
                name = await installer
                    .InstallAsync(fabric.McVersion, fabric.LoaderVersion, progress, cancellationToken)
                    .ConfigureAwait(false);
            }

            var collection = await launcher.GetAllVersionsAsync(cancellationToken).ConfigureAwait(false);
            return collection.Any(v => string.Equals(v.Name, versionName, StringComparison.OrdinalIgnoreCase))
                   || string.Equals(name, versionName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RaiseLog("launcher", $"Не удалось доустановить загрузчик «{versionName}»: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Creates <c>&lt;game&gt;/versions</c> (and the rest of the CmlLib tree) and returns its full path. A folder
    /// that cannot be created is a real error and is logged with its reason, never swallowed.
    /// </summary>
    private string EnsureVersionsDirectory(MinecraftPath path)
    {
        var versionsDirectory = path.Versions;
        try
        {
            path.CreateDirs();
            Directory.CreateDirectory(versionsDirectory);
            LogBoth($"Папка версий готова: {versionsDirectory}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogError($"Не удалось создать папку версий {versionsDirectory}", ex);
            throw;
        }

        return versionsDirectory;
    }

    /// <summary>Whether <c>versions/&lt;name&gt;/&lt;name&gt;.json</c> really exists, independent of any cache.</summary>
    private static bool IsVersionOnDisk(string versionsDirectory, string versionName)
    {
        var json = Path.Combine(versionsDirectory, versionName, versionName + ".json");
        return File.Exists(json);
    }

    /// <summary>
    /// Writes what is physically in <c>versions/</c> and what CmlLib thinks it knows: the two sides of the
    /// "Cannot find ..." error, side by side in the log.
    /// </summary>
    private async Task LogVersionsBeforeLaunchAsync(
        MinecraftLauncher launcher,
        string versionName,
        string versionsDirectory,
        MinecraftPath runPath,
        CancellationToken cancellationToken)
    {
        string onDisk;
        try
        {
            onDisk = Directory.Exists(versionsDirectory)
                ? string.Join(", ", Directory.GetDirectories(versionsDirectory).Select(Path.GetFileName))
                : "папки нет";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onDisk = "не читается: " + ex.Message;
        }

        string known;
        try
        {
            // The forced refresh: CmlLib re-reads versions/ and only then sees a just-installed fabric-loader-…
            var collection = await launcher.GetAllVersionsAsync(cancellationToken).ConfigureAwait(false);
            known = string.Join(", ", collection.Select(v => v.Name));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            known = "не читается: " + ex.Message;
            LogError("GetAllVersionsAsync упал", ex);
        }

        LogBoth($"Доступные версии перед запуском (папка {versionsDirectory}): [{onDisk}]");
        LogBoth($"CmlLib знает версии: [{known}]");
        LogBoth($"Запускаемая версия «{versionName}» на диске: {IsVersionOnDisk(versionsDirectory, versionName)}");

        // versions/ is a junction in a modpack, so the launcher list was read from this very folder: a name
        // that is on disk but missing from it is never a data problem and is reported as the launcher bug it is.
        if (IsVersionOnDisk(versionsDirectory, versionName) && launcher.Versions?.Contains(versionName) != true)
        {
            LogBoth($"BUG: «{versionName}» есть в {versionsDirectory}, но список CmlLib её не содержит " +
                    $"(база лаунчера {launcher.MinecraftPath.BasePath}, запуск из {runPath.BasePath})");
        }
    }

    /// <summary>Writes to the log file (ILogger) and to the in-app log view.</summary>
    private void LogBoth(string message)
    {
        _logger.LogInformation("{Message}", message);
        RaiseLog("launcher", message);
    }

    /// <summary>An error with its full stack trace: the log file is the only place it survives.</summary>
    private void LogError(string message, Exception exception)
    {
        _logger.LogError(exception, "{Message}", message);
        RaiseLog("launcher", $"{message}: {exception}");
    }

    private void RaiseLog(string source, string? text)
    {
        if (text is null)
            return;

        try
        {
            LogReceived?.Invoke(this, new LogLine(DateTimeOffset.Now, source, text));
        }
        catch (Exception ex)
        {
            // A faulty subscriber must never take the game process down with it.
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private static int SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }

    /// <summary>
    /// CmlLib only redirects the output when both streams are redirected before start;
    /// the game process is started by the launcher itself, so shell execution stays off.
    /// </summary>
    internal static void AttachOutputCapture(ProcessStartInfo startInfo)
    {
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
    }

    /// <summary>An explicit path is used as is (validated by the caller); null lets CmlLib pick the runtime.</summary>
    private static string? ResolveJavaPath(string? javaPath)
        => string.IsNullOrWhiteSpace(javaPath) || !File.Exists(javaPath) ? null : javaPath;

    /// <summary>Verifies (and downloads on first use) the authlib-injector agent for Ely.by launches.</summary>
    public async Task<AuthlibInjectorResult> EnsureElyAgentAsync(CancellationToken cancellationToken = default)
    {
        if (_authlibInjector is null)
            return AuthlibInjectorResult.Fail("authlib-injector не настроен в лончере");

        try
        {
            return await _authlibInjector.EnsureAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return AuthlibInjectorResult.Fail("загрузка authlib-injector отменена");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AuthlibInjectorResult.Fail($"ошибка файловой системы: {ex.Message}");
        }
    }

    /// <summary>Builds the CmlLib session for any provider; null means "re-login required".</summary>
    internal async Task<MSession?> CreateSessionAsync(StoredAccount account, CancellationToken cancellationToken)
    {
        if (string.Equals(account.ProviderId, "microsoft", StringComparison.OrdinalIgnoreCase))
        {
            if (_microsoftAuth is null)
                return null;

            return await _microsoftAuth.CreateSessionAsync(account, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(account.ProviderId, "ely", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(account.AccessToken))
                return null;

            // For Ely.by the OAuth access token (scope minecraft_server_session) is the game token itself.
            // UserType is intentionally not forced: the default value is what CmlLib sends for Mojang-like sessions.
            return new MSession(account.Username, account.AccessToken, account.Uuid);
        }

        return MSession.CreateOfflineSession(account.Username);
    }

    /// <summary>Static variant used by tests: the session type must follow the provider id.</summary>
    internal static string GetSessionKind(StoredAccount account) => account.ProviderId.ToLowerInvariant() switch
    {
        "microsoft" => "microsoft",
        "ely" => "ely",
        _ => "offline"
    };


    /// <summary>
    /// True when the authlib-injector agent is the very first token of the command line (before -cp/-classpath).
    /// Any other <c>-javaagent</c> in front (e.g. a mixin agent) makes this false as well.
    /// </summary>
    internal static bool IsJavaAgentFirst(string arguments, Func<string, bool>? isAgent = null)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return false;

        isAgent ??= IsAuthlibAgent;

        var tokens = Tokenize(arguments);
        var first = tokens.FirstOrDefault(t => !string.Equals(t.Text, "java", StringComparison.OrdinalIgnoreCase));
        return first.Text is not null && IsAuthlibAgent(first.Text) && isAgent(first.Text);
    }

    /// <summary>
    /// Moves only the authlib-injector <c>-javaagent</c> token to the beginning of the command line, keeping its
    /// quoting; foreign java agents stay where they are. The rest of the line is left byte-for-byte intact,
    /// so a correct argument string comes back unchanged.
    /// </summary>
    internal static (string Arguments, bool IsPresent) MoveJavaAgentToFront(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return (arguments, false);

        var tokens = Tokenize(arguments);
        var agentIndex = tokens.FindIndex(t => IsAuthlibAgent(t.Text));
        if (agentIndex < 0)
            return (arguments, false);

        // "java -javaagent:... ...": the executable must stay in front of the agent.
        var hasJavaPrefix = tokens.Count > 0 && string.Equals(tokens[0].Text, "java", StringComparison.OrdinalIgnoreCase);
        var expectedIndex = hasJavaPrefix ? 1 : 0;
        if (agentIndex == expectedIndex)
            return (arguments, true);

        var moved = new List<string>(tokens.Count);
        if (hasJavaPrefix)
            moved.Add(tokens[0].Text);

        moved.Add(tokens[agentIndex].Text);
        moved.AddRange(tokens.Where((_, index) => index != agentIndex && !(hasJavaPrefix && index == 0)).Select(t => t.Text));
        return (string.Join(' ', moved), true);
    }

    /// <summary>authlib-injector's JAR name is <c>authlib-injector-&lt;version&gt;.jar</c>.</summary>
    internal static bool IsAuthlibAgent(string token)
    {
        var value = token.Trim('"');
        if (!value.StartsWith("-javaagent:", StringComparison.OrdinalIgnoreCase))
            return false;

        var path = value["-javaagent:".Length..];
        var fileName = System.IO.Path.GetFileName(path.Replace('/', '\\'));
        return fileName.StartsWith("authlib-injector-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Splits a Windows command line into tokens. Double quotes group tokens; a backslash-escaped quote (\") and
    /// doubled quotes inside a quoted token are treated as literal characters instead of crashing or splitting.
    /// A leading <c>java</c> executable name is returned as its own token and ignored by the agent checks.
    /// </summary>
    internal static List<ArgumentToken> Tokenize(string arguments)
    {
        var tokens = new List<ArgumentToken>();
        var length = arguments.Length;
        var i = 0;

        while (i < length)
        {
            if (char.IsWhiteSpace(arguments[i]))
            {
                i++;
                continue;
            }

            var start = i;
            var quoted = false;

            while (i < length)
            {
                var c = arguments[i];
                if (c == '\\' && i + 1 < length && arguments[i + 1] == '"')
                {
                    i += 2; // escaped quote: part of the token
                    continue;
                }

                if (c == '"')
                {
                    if (quoted && i + 1 < length && arguments[i + 1] == '"')
                    {
                        i += 2; // doubled quote inside a quoted token
                        continue;
                    }

                    quoted = !quoted;
                    i++;
                    continue;
                }

                if (!quoted && char.IsWhiteSpace(c))
                    break;

                i++;
            }

            tokens.Add(new ArgumentToken(arguments[start..i]));
        }

        return tokens;
    }
}

/// <summary>One whitespace-separated (possibly quoted) token of a command line.</summary>
internal readonly record struct ArgumentToken(string Text);

/// <summary>Ely.by session data passed to the launcher; the access token is the OAuth token itself.</summary>
public sealed record ElyLaunchContext(string AccessToken, string Username, string Uuid);
