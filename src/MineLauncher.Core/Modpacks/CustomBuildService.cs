using CmlLib.Core.Installers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.Core.ModLoaders;
using MineLauncher.Core.Services;

namespace MineLauncher.Core.Modpacks;

/// <summary>Request to create a launcher-managed build ("сборка"): a Minecraft version plus an optional loader.</summary>
/// <param name="Name">User-visible name, e.g. "Моя сборка 1.20.1".</param>
/// <param name="McVersion">Minecraft version id.</param>
/// <param name="Loader">"vanilla", "forge" or "fabric" (<see cref="ModLoaderIds"/>).</param>
/// <param name="LoaderVersion">Required for forge/fabric, ignored for vanilla.</param>
/// <param name="MaxRamMb">Per-build RAM; null means "use the launcher setting".</param>
public sealed record CustomBuildRequest(
    string Name,
    string McVersion,
    string Loader,
    string? LoaderVersion,
    int? MaxRamMb = null);

/// <param name="Manifest">The written manifest; null when the build was not created.</param>
public sealed record CustomBuildResult(ModpackManifest? Manifest, bool Success, string? ErrorMessage)
{
    public static CustomBuildResult Fail(string error) => new(null, false, error);
}

/// <summary>
/// Creates and removes launcher-managed builds. A build is a modpack folder holding its own
/// <c>mods/</c>, <c>options.txt</c> and resources, while <c>versions/</c>, <c>libraries/</c> and
/// <c>assets/</c> stay shared with the main game directory through the modpack linker.
/// </summary>
public sealed class CustomBuildService
{
    private readonly ModLoaderService _modLoaderService;
    private readonly ModpackRegistry _registry;
    private readonly ILogger<CustomBuildService> _logger;

    /// <summary>Two creates must never reserve the same folder: the check and the create are one critical section.</summary>
    private static readonly object FolderGate = new();

    public CustomBuildService(
        ModLoaderService modLoaderService,
        ModpackRegistry registry,
        ILogger<CustomBuildService>? logger = null)
    {
        _modLoaderService = modLoaderService;
        _registry = registry;
        _logger = logger ?? NullLogger<CustomBuildService>.Instance;
    }

    /// <summary>
    /// Installs the loader (if any) and writes the build into <c>{modpacksRoot}/{folder}</c>.
    /// Nothing is created when validation or installation fails.
    /// <para>
    /// The build is identified by its folder, never by the CmlLib launch version: Vanilla 1.21.11 and Fabric
    /// 1.21.11 may coexist, because each gets its own folder. A name already used by another build is refused so
    /// the list never shows two builds the user cannot tell apart.
    /// </para>
    /// </summary>
    public async Task<CustomBuildResult> CreateAsync(
        CustomBuildRequest request,
        string modpacksRoot,
        IProgress<InstallerProgressChangedEventArgs>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var validationError = Validate(request);
        if (validationError is not null)
            return CustomBuildResult.Fail(validationError);

        var existing = await _registry.ListAsync(modpacksRoot, cancellationToken).ConfigureAwait(false);
        if (existing.Any(m => string.Equals(m.Name, request.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
            return CustomBuildResult.Fail($"Сборка «{request.Name.Trim()}» уже существует, выберите другое название");

        var launchVersionName = BuildLaunchVersionName(request);
        if (launchVersionName is null)
            return CustomBuildResult.Fail("Не удалось определить имя версии для выбранного загрузчика");

        string? folderName = null;
        try
        {
            // The folder is claimed (created exclusively) before the loader runs: a folder that exists is a
            // build, so a second create can never write its manifest over the first one's.
            folderName = ReserveFolderName(modpacksRoot, request.Name);
            var folder = Path.Combine(modpacksRoot, folderName);

            if (!string.Equals(request.Loader, ModLoaderIds.Vanilla, StringComparison.OrdinalIgnoreCase))
            {
                // Awaited on purpose: a build whose loader is still downloading is a build that cannot start.
                // No-op when this exact combination is already installed (CmlLib checks versions/ first).
                launchVersionName = await _modLoaderService
                    .InstallAsync(request.Loader, request.McVersion, request.LoaderVersion!, progress, cancellationToken)
                    .ConfigureAwait(false);

                // The build points at what the installer produced, not at the name guessed before it ran: a
                // different name (a rewritten loader version) would launch a version that is not on disk.
                var written = launchVersionName;
                if (string.IsNullOrWhiteSpace(launchVersionName))
                    launchVersionName = BuildLaunchVersionName(request);

                if (string.IsNullOrWhiteSpace(launchVersionName))
                    throw new InvalidOperationException("Загрузчик не создал версию для запуска");

                _logger.LogInformation(
                    "Сборка «{Name}»: установщик вернул «{Returned}», в манифест пишется «{Written}» (совпадают: {Same})",
                    request.Name.Trim(), written, launchVersionName,
                    string.Equals(written, launchVersionName, StringComparison.OrdinalIgnoreCase));
            }

            var manifest = new ModpackManifest(
                Name: request.Name.Trim(),
                Source: ModpackTypes.Custom,
                VersionId: folderName,
                McVersion: request.McVersion,
                Loader: request.Loader,
                LoaderVersion: request.LoaderVersion,
                LaunchVersionName: launchVersionName,
                FolderName: folderName,
                OriginalFileName: string.Empty,
                ImportedAt: DateTimeOffset.UtcNow,
                Junction: false,
                CopyFallback: false,
                FilesOk: 0,
                FilesFailed: 0,
                Type: ModpackTypes.Custom,
                MaxRamMb: request.MaxRamMb);

            await ModpackManifestJson.WriteAsync(folder, manifest, cancellationToken).ConfigureAwait(false);
            return new CustomBuildResult(manifest, true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A build that never got its manifest leaves no half-created folder behind.
            TryRemoveReservedFolder(modpacksRoot, folderName);
            return ex is UnauthorizedAccessException
                ? CustomBuildResult.Fail($"Нет прав на запись: {ex.Message}")
                : CustomBuildResult.Fail($"Ошибка файловой системы: {ex.Message}");
        }
        catch (InvalidDataException ex)
        {
            TryRemoveReservedFolder(modpacksRoot, folderName);
            return CustomBuildResult.Fail($"Загрузчик вернул некорректные данные: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            TryRemoveReservedFolder(modpacksRoot, folderName);
            return CustomBuildResult.Fail("Создание сборки отменено");
        }
        catch (Exception ex)
        {
            TryRemoveReservedFolder(modpacksRoot, folderName);
            _logger.LogError(ex, "Сборка «{Name}» не создана: установка загрузчика упала", request.Name.Trim());
            return CustomBuildResult.Fail($"Не удалось установить загрузчик: {ex.Message}");
        }
    }

    /// <summary>CmlLib version ids: vanilla is the MC version, fabric <c>fabric-loader-{l}-{mc}</c>, forge <c>{mc}-forge-{l}</c>.</summary>
    public static string? BuildLaunchVersionName(CustomBuildRequest request)
    {
        var loader = request.Loader.ToLowerInvariant();
        return loader switch
        {
            ModLoaderIds.Vanilla => request.McVersion,
            ModLoaderIds.Fabric when !string.IsNullOrWhiteSpace(request.LoaderVersion)
                => $"fabric-loader-{request.LoaderVersion}-{request.McVersion}",
            ModLoaderIds.Forge when !string.IsNullOrWhiteSpace(request.LoaderVersion)
                => $"{request.McVersion}-forge-{request.LoaderVersion}",
            _ => null
        };
    }

    private static string? Validate(CustomBuildRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return "Укажите название сборки";

        if (request.Name.Trim().Length > 64)
            return "Название длиннее 64 символов";

        if (string.IsNullOrWhiteSpace(request.McVersion))
            return "Выберите версию Minecraft";

        var loader = request.Loader.ToLowerInvariant();
        if (loader is not (ModLoaderIds.Vanilla or ModLoaderIds.Fabric or ModLoaderIds.Forge))
            return "Поддерживаются только Vanilla, Fabric и Forge";

        // No upper bound on the game version: which Minecraft versions Forge supports is decided by Forge
        // itself (the loader list comes from the Forge maven), never by this launcher.
        if (loader != ModLoaderIds.Vanilla && string.IsNullOrWhiteSpace(request.LoaderVersion))
            return "Выберите версию загрузчика";

        if (request.MaxRamMb is { } ram && ram is < 512 or > 32768)
            return "Память должна быть от 512 до 32768 МБ";

        return null;
    }

    /// <summary>
    /// Picks a free folder for the build and creates it: the build name, with " (2)", " (3)"… on collision.
    /// The existing folder is re-checked on every step, so a concurrent create gets the next free name
    /// instead of writing its manifest over another build.
    /// </summary>
    private static string ReserveFolderName(string modpacksRoot, string name)
    {
        lock (FolderGate)
        {
            Directory.CreateDirectory(modpacksRoot);

            var baseName = ModpackImporter.SanitizeFolderName(name.Trim());
            var candidate = baseName;
            var counter = 2;

            while (Directory.Exists(Path.Combine(modpacksRoot, candidate)))
            {
                candidate = $"{baseName} ({counter})";
                counter++;
            }

            Directory.CreateDirectory(Path.Combine(modpacksRoot, candidate));
            return candidate;
        }
    }

    /// <summary>Best-effort cleanup of a folder reserved for a build that then failed to be created.</summary>
    private static void TryRemoveReservedFolder(string modpacksRoot, string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
            return;

        try
        {
            var folder = Path.Combine(modpacksRoot, folderName);
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The empty folder is harmless: the list ignores folders without a manifest.
        }
    }
}
