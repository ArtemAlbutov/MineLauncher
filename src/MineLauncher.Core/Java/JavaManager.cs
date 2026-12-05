using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MineLauncher.Core.Java;

/// <summary>Outcome of a Java runtime check/download.</summary>
/// <param name="JavaPath">Path to <c>javaw.exe</c>; null on failure.</param>
/// <param name="MajorVersion">Requested Java feature version.</param>
public sealed record JavaRuntimeResult(string? JavaPath, int MajorVersion, bool Success, string? ErrorMessage)
{
    public static JavaRuntimeResult Fail(int majorVersion, string error)
        => new(null, majorVersion, false, error);
}

/// <summary>
/// Resolves the Java runtime a Minecraft version needs and provisions it from Adoptium when it is missing.
/// Runtimes live in <c>%APPDATA%\.minelauncher\java\{majorVersion}</c>, so one download serves every build
/// that needs the same Java.
/// </summary>
public sealed class JavaManager
{
    /// <summary>Adoptium v3 binary endpoint: latest GA JRE for Windows x64, packed as a zip.</summary>
    public const string AdoptiumBinaryUrlFormat =
        "https://api.adoptium.net/v3/binary/latest/{0}/ga/windows/x64/jre/hotspot/normal/eclipse";

    public const int MinSupportedMajor = 8;

    /// <summary>Upper bound of the Adoptium feature versions this launcher ever asks for.</summary>
    public const int MaxSupportedMajor = 30;

    private const int CopyBufferSize = 81920;

    /// <summary>Progress is reported at most once per this many bytes when the length is unknown.</summary>
    private const long FallbackProgressStep = 4L * 1024 * 1024;

    private static readonly Regex VersionPattern = new(
        @"(?<![\d.])\d+\.\d+(?:\.\d+)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly HttpClient _httpClient;
    private readonly ILogger<JavaManager> _logger;
    private readonly SemaphoreSlim _installLock = new(1, 1);

    public JavaManager(HttpClient httpClient, string? javaRoot = null, ILogger<JavaManager>? logger = null)
    {
        _httpClient = httpClient;
        Root = string.IsNullOrWhiteSpace(javaRoot) ? GetDefaultRoot() : javaRoot;
        _logger = logger ?? NullLogger<JavaManager>.Instance;
    }

    /// <summary>Location of the managed runtimes: <c>%APPDATA%\.minelauncher\java</c>.</summary>
    public string Root { get; }

    public static string GetDefaultRoot()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ".minelauncher",
            "java");

    /// <summary>Folder that holds one managed runtime, e.g. <c>...\java\21</c>.</summary>
    public string GetInstallDirectory(int majorVersion)
        => Path.Combine(Root, majorVersion.ToString(CultureInfo.InvariantCulture));

    /// <summary>Java 8: every release up to 1.16.5 (1.17 was the first one that required 16).</summary>
    public const int LegacyJavaMajor = 8;

    /// <summary>Java 17: 1.17 – 1.20.4. Adoptium has no Java 16 JRE and 17 runs those versions fine.</summary>
    public const int ModernJavaMajor = 17;

    /// <summary>Java 21: 1.20.5 and newer (and anything unparsable, to stay on the safe side).</summary>
    public const int CurrentJavaMajor = 21;

    /// <summary>First 1.20.x that ships Java 21 class files (1.20.5 was released before, the whole 1.21 line after).</summary>
    public const int FirstJava21Patch = 5;

    /// <summary>First Minecraft 1.x minor version that needs Java 17.</summary>
    public const int FirstJava17Minor = 17;

    /// <summary>First Minecraft 1.x minor version that needs Java 21.</summary>
    public const int FirstJava21Minor = 21;

    /// <summary>
    /// The Java feature version a game version needs:
    /// <list type="bullet">
    ///   <item>1.0 – 1.16.5 → <see cref="LegacyJavaMajor"/> (8);</item>
    ///   <item>1.17 – 1.20.4 → <see cref="ModernJavaMajor"/> (17);</item>
    ///   <item>1.20.5+ and 1.21+ → <see cref="CurrentJavaMajor"/> (21).</item>
    /// </list>
    /// Unparsable or future version ids assume Java 21. The id may be a plain Minecraft version (<c>1.12.2</c>),
    /// a short one (<c>1.21</c>) or a CmlLib version name (<c>fabric-loader-0.16.9-1.21.1</c>, <c>1.20.1-forge-47.2.20</c>).
    /// </summary>
    public static int GetRequiredJavaVersion(string? minecraftVersion)
    {
        if (!TryParseMinecraftVersion(minecraftVersion, out var major, out var minor, out var patch))
            return CurrentJavaMajor;

        // Minecraft has always been 1.x; anything else is a future (or non-Minecraft) numbering scheme.
        if (major != 1)
            return CurrentJavaMajor;

        if (minor >= FirstJava21Minor)
            return CurrentJavaMajor;

        if (minor < FirstJava17Minor)
            return LegacyJavaMajor;

        // 1.17 – 1.20.x: the 1.20 line switched to Java 21 in the middle, at 1.20.5.
        var java21From20 = minor == 20 && patch >= FirstJava21Patch;
        return java21From20 ? CurrentJavaMajor : ModernJavaMajor;
    }

    /// <summary>
    /// Extracts the Minecraft version from a plain id or a loader version name.
    /// <para>
    /// The first standalone <c>1.x</c> token wins: a digit directly in front of it belongs to another number
    /// (<c>1.20.1-forge1.20.1-47.2.20</c>, where only the leading token is the Minecraft id), while a letter in
    /// front is part of a prefix (<c>neoforge-1.21.1</c>). The id may be short (<c>1.21</c> → patch 0).
    /// </para>
    /// </summary>
    internal static bool TryParseMinecraftVersion(string? version, out int major, out int minor, out int patch)
    {
        major = minor = patch = 0;
        if (string.IsNullOrWhiteSpace(version))
            return false;

        foreach (Match match in VersionPattern.Matches(version))
        {
            // "forge1.20.1": digits glued to the left mean this token is a loader version, not a Minecraft one.
            if (match.Index > 0 && char.IsDigit(version[match.Index - 1]))
                continue;

            var parts = match.Value.Split('.');
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedMajor))
                continue;

            if (parsedMajor != 1)
                continue;

            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedMinor))
                continue;

            // "1.1984.2" is not a Minecraft version; such an overflow must not throw.
            var parsedPatch = 0;
            if (parts.Length > 2 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out parsedPatch))
                continue;

            major = parsedMajor;
            minor = parsedMinor;
            patch = parsedPatch;
            return true;
        }

        return false;
    }

    /// <summary>Path to the managed <c>javaw.exe</c>, or null when that Java is not installed yet.</summary>
    public string? FindJavaExecutable(int majorVersion)
    {
        var path = FindJavaExecutableIn(GetInstallDirectory(majorVersion));
        if (path is not null)
            return path;

        _logger.LogDebug("Java {Major} is not installed under {Root}", majorVersion, Root);
        return null;
    }

    /// <summary>
    /// Returns the <c>javaw.exe</c> of the requested Java, downloading and unpacking an Adoptium JRE on first use.
    /// Never throws for network/file errors: the caller decides whether to fail the launch or let CmlLib fall back.
    /// </summary>
    public async Task<JavaRuntimeResult> EnsureJavaAsync(
        int majorVersion,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (majorVersion is < MinSupportedMajor or > MaxSupportedMajor)
            return JavaRuntimeResult.Fail(majorVersion, $"Java {majorVersion} не поддерживается автоскачиванием");

        var installed = FindJavaExecutable(majorVersion);
        if (installed is not null)
            return new JavaRuntimeResult(installed, majorVersion, true, null);

        var staging = Path.Combine(Root, $".java-{majorVersion}-{Guid.NewGuid():N}");
        var archive = staging + ".zip";

        await _installLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another launch may have finished the same download while this one waited for the lock.
            installed = FindJavaExecutable(majorVersion);
            if (installed is not null)
                return new JavaRuntimeResult(installed, majorVersion, true, null);

            Directory.CreateDirectory(Root);

            progress?.Report($"Скачивание Java {majorVersion} (Adoptium)...");
            _logger.LogInformation("Downloading Java {Major} from Adoptium", majorVersion);

            await DownloadAsync(majorVersion, archive, progress, cancellationToken).ConfigureAwait(false);

            progress?.Report($"Распаковка Java {majorVersion}...");
            await Task.Run(() => ZipFile.ExtractToDirectory(archive, staging), cancellationToken).ConfigureAwait(false);

            var extracted = FindJavaExecutableIn(staging)
                ?? throw new InvalidDataException("в архиве Adoptium нет javaw.exe");

            // Adoptium zips wrap everything in one folder; keep only the JRE root (the parent of bin/).
            var jreRoot = Path.GetDirectoryName(Path.GetDirectoryName(extracted));
            if (string.IsNullOrEmpty(jreRoot) || !Directory.Exists(jreRoot))
                jreRoot = staging;

            var target = GetInstallDirectory(majorVersion);
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(jreRoot, target);

            var javaPath = FindJavaExecutable(majorVersion);
            if (javaPath is null)
                throw new InvalidDataException("распакованная Java не содержит javaw.exe");

            progress?.Report($"Java {majorVersion} готова");
            _logger.LogInformation("Java {Major} installed at {Path}", majorVersion, javaPath);
            return new JavaRuntimeResult(javaPath, majorVersion, true, null);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Java {Major} download cancelled", majorVersion);
            return JavaRuntimeResult.Fail(majorVersion, $"загрузка Java {majorVersion} отменена");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Java {Major} download failed", majorVersion);
            return JavaRuntimeResult.Fail(majorVersion, $"не удалось скачать Java {majorVersion}: {ex.Message}");
        }
        catch (InvalidDataException ex)
        {
            _logger.LogWarning(ex, "Java {Major} archive is invalid", majorVersion);
            return JavaRuntimeResult.Fail(majorVersion, $"архив Java {majorVersion} повреждён: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Java {Major} could not be installed", majorVersion);
            return JavaRuntimeResult.Fail(majorVersion, $"ошибка файловой системы: {ex.Message}");
        }
        finally
        {
            _installLock.Release();
            TryDeleteFile(archive);
            TryDeleteDirectory(staging);
        }
    }

    private async Task DownloadAsync(
        int majorVersion,
        string destination,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var url = string.Format(CultureInfo.InvariantCulture, AdoptiumBinaryUrlFormat, majorVersion);

        using var response = await _httpClient
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Adoptium вернул ошибку {(int)response.StatusCode} для Java {majorVersion}");

        var total = response.Content.Headers.ContentLength;

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var target = new FileStream(
            destination, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize, useAsync: true);

        var buffer = new byte[CopyBufferSize];
        long done = 0;
        var lastReportedPercent = -1;
        var lastReportedBytes = 0L;

        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            done += read;

            if (total > 0)
            {
                var percent = (int)Math.Clamp(done * 100 / total.Value, 0, 100);
                if (percent != lastReportedPercent)
                {
                    lastReportedPercent = percent;
                    progress?.Report($"Скачивание Java {majorVersion}: {percent}%");
                }
            }
            else if (done - lastReportedBytes >= FallbackProgressStep)
            {
                lastReportedBytes = done;
                progress?.Report(
                    $"Скачивание Java {majorVersion}: {done / (1024 * 1024)} МБ");
            }
        }

        if (done == 0)
            throw new InvalidDataException("Adoptium вернул пустой файл");
    }

    private static string? FindJavaExecutableIn(string root)
    {
        if (!Directory.Exists(root))
            return null;

        try
        {
            // Prefer bin/javaw.exe; anything else named like it is a last resort (unusual archive layout).
            var candidates = Directory
                .EnumerateFiles(root, "javaw.exe", SearchOption.AllDirectories)
                .ToList();

            return candidates.FirstOrDefault(p =>
                       string.Equals(Path.GetFileName(Path.GetDirectoryName(p)), "bin", StringComparison.OrdinalIgnoreCase))
                   ?? candidates.FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleanup is best effort: a locked archive must not mask the install result.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Same as above: the JRE is already moved out of staging by now.
        }
    }
}
