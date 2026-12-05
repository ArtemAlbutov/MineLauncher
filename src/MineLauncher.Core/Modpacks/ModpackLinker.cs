using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MineLauncher.Core.Modpacks;

public enum ModpackLinkStatus
{
    /// <summary>All shared folders are junctions to the shared game directory.</summary>
    Linked,

    /// <summary>At least one folder had the real content copied instead of being linked.</summary>
    Copied,

    /// <summary>The modpack folder does not exist.</summary>
    MissingModpack
}

/// <summary>Outcome of <see cref="ModpackLinker.EnsureLinksAsync"/>: what happened and the updated manifest.</summary>
public sealed record ModpackLinkResult(ModpackLinkStatus Status, ModpackManifest? Manifest, string? Message)
{
    public bool Success => Status != ModpackLinkStatus.MissingModpack;
}

public enum ModpackDeleteStatus
{
    Deleted,

    /// <summary>The user declined a destructive deletion (a shared folder is not a link).</summary>
    Cancelled,

    MissingModpack
}

public sealed record ModpackDeleteResult(ModpackDeleteStatus Status, IReadOnlyList<string> Warnings)
{
    public bool Success => Status == ModpackDeleteStatus.Deleted;
}

/// <summary>
/// Shares <c>libraries/</c>, <c>versions/</c> and <c>assets/</c> between the main game directory and a
/// modpack folder using junctions. Deletion never follows a link: a junction is removed with
/// <c>recursive: false</c>, so the shared data stays intact even if the link were walked into.
/// </summary>
public sealed class ModpackLinker
{
    private const int CopyChunkSize = 1024 * 1024;

    // CTL_CODE(FILE_DEVICE_FILE_SYSTEM = 0x9, Function = 42, METHOD_BUFFERED = 0, FILE_WRITE_DATA = 1).
    private const uint FsctlDeleteReparsePoint = 0x000900AC;

    // CTL_CODE(FILE_DEVICE_FILE_SYSTEM = 0x9, Function = 44, METHOD_BUFFERED = 0, FILE_WRITE_DATA = 1).
    private const uint FsctlSetReparsePoint = 0x000900A4;

    private const uint IoReparseTagMountPoint = 0xA0000003;


    private readonly ILogger<ModpackLinker> _logger;
    private readonly IConfirmationService _confirmation;

    public ModpackLinker(ILogger<ModpackLinker>? logger = null, IConfirmationService? confirmation = null)
    {
        _logger = logger ?? NullLogger<ModpackLinker>.Instance;
        _confirmation = confirmation ?? AlwaysConfirmService.Instance;
    }

    /// <summary>
    /// Removes every shared folder that is a link to a folder outside <paramref name="sharedRoot"/> and returns
    /// the updated manifest. A build whose versions/ points somewhere else (another launcher's folder, a folder
    /// the user has since moved or deleted) never sees the versions it is launched with, so the launcher rebinds
    /// it to its own folder: the link is dropped, never followed, and the linked content stays where it is.
    /// An already correct build is returned unchanged.
    /// </summary>
    public async Task<ModpackManifest> ReleaseForeignLinksAsync(
        ModpackManifest manifest,
        string modpacksRoot,
        string sharedRoot,
        CancellationToken cancellationToken = default)
    {
        var modpackDir = ModpackManifest.ResolveFolder(modpacksRoot, manifest.FolderName);
        if (modpackDir is null || !Directory.Exists(modpackDir))
            return manifest;

        var shared = Path.GetFullPath(sharedRoot).TrimEnd(Path.DirectorySeparatorChar);
        var released = false;

        foreach (var folder in ModpackManifest.SharedFolders)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var targetDir = Path.Combine(modpackDir, folder);
            if (!IsDirectoryLink(targetDir))
                continue;

            var expected = Path.Combine(shared, folder);
            if (PointsInto(targetDir, expected))
                continue;

            var target = GetLinkTarget(targetDir);
            try
            {
                RemoveDirectoryLink(targetDir);
                TryDelete(targetDir);
                released = true;
                _logger.LogInformation("Модпак «{Name}»: {Folder} отвязана от внешней папки {Target}",
                    manifest.Name, folder, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Модпак «{Name}»: {Folder} не отвязана: {Error}", manifest.Name, folder, ex.Message);
            }
        }

        if (!released)
            return manifest;

        // Nothing is linked right now: the next launch links the folders to the launcher's own game directory.
        var updated = manifest with { Junction = false, CopyFallback = false };
        await ModpackManifestJson.WriteAsync(modpackDir, updated, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    /// <summary>True when the link at <paramref name="linkPath"/> resolves into <paramref name="expectedDir"/>.</summary>
    private static bool PointsInto(string linkPath, string expectedDir)
    {
        var target = GetLinkTarget(linkPath);
        if (target is null)
            return false;

        try
        {
            var full = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar);
            return string.Equals(full, Path.GetFullPath(expectedDir).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Target of a junction, or null when it cannot be read (a dangling link is unreadable too).</summary>
    private static string? GetLinkTarget(string linkPath)
    {
        try
        {
            return new DirectoryInfo(linkPath).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Idempotent: an existing junction is left alone, a copy fallback is never retried as a link
    /// (the user already agreed to copying). Missing shared folders are created empty; CmlLib fills them.
    /// </summary>
    public async Task<ModpackLinkResult> EnsureLinksAsync(
        ModpackManifest manifest,
        string modpacksRoot,
        string sharedRoot,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var modpackDir = ModpackManifest.ResolveFolder(modpacksRoot, manifest.FolderName);
        if (modpackDir is null)
            return new ModpackLinkResult(ModpackLinkStatus.MissingModpack, null, "Некорректное имя папки сборки");
        if (!Directory.Exists(modpackDir))
            return new ModpackLinkResult(ModpackLinkStatus.MissingModpack, null, "Папка модпака не найдена");

        if (manifest.CopyFallback)
        {
            return new ModpackLinkResult(ModpackLinkStatus.Copied, manifest,
                "Общие папки скопированы ранее (ссылки недоступны)");
        }

        Directory.CreateDirectory(sharedRoot);

        var allCopied = false;
        var anyJunction = false;
        var created = false;
        var keptLocal = false;
        var savesUnlinked = false;
        var linkFailures = new List<string>();

        foreach (var folder in ModpackManifest.SharedFolders)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sharedDir = Path.Combine(sharedRoot, folder);
            var targetDir = Path.Combine(modpackDir, folder);

            // A dangling junction reports Directory.Exists = false but is still a link: leave it alone.
            if (IsDirectoryLink(targetDir))
            {
                anyJunction = true;
                Directory.CreateDirectory(sharedDir);
                continue;
            }

            // CmlLib fills the shared folders during the first install; they only have to exist.
            Directory.CreateDirectory(sharedDir);

            if (directoryExists(targetDir) && Directory.EnumerateFileSystemEntries(targetDir).Any())
            {
                // Real content already in place: never delete it, keep it as is. This is not a copy fallback:
                // the folder stays local, and the other folders are still linked (and repaired) normally.
                keptLocal = true;
                continue;
            }

            if (directoryExists(targetDir))
                Directory.Delete(targetDir, recursive: false);

            progress?.Report($"Связывание папки {folder}...");
            if (TryCreateJunction(targetDir, sharedDir, out var error))
            {
                anyJunction = true;
                created = true;
                continue;
            }

            // Миры — единственное, что нельзя копировать: копия разойдётся с оригиналом и займёт гигабайты.
            // Если ссылку создать не удалось, сборка живёт со своей папкой saves/, а попытка повторится
            // при следующем запуске (Junction не выставляется).
            if (string.Equals(folder, "saves", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Junction for {Folder} failed: {Error}; the folder stays local", folder, error);
                savesUnlinked = true;
                linkFailures.Add(folder);
                continue;
            }

            _logger.LogWarning("Junction for {Folder} failed: {Error}; falling back to copy", folder, error);
            linkFailures.Add(folder);
            await CopyDirectoryAsync(sharedDir, targetDir, progress, cancellationToken).ConfigureAwait(false);
            allCopied = true;
        }

        var updated = manifest with
        {
            // "Linked" only when every shared folder is a link; a copy or an unlinked saves/ downgrades the build.
            Junction = anyJunction && !allCopied && !savesUnlinked,
            CopyFallback = allCopied
        };

        if (updated != manifest)
            await ModpackManifestJson.WriteAsync(modpackDir, updated, cancellationToken).ConfigureAwait(false);

        if (allCopied)
        {
            var reason = linkFailures.Count > 0
                ? $"не удалось создать ссылки ({string.Join(", ", linkFailures)}), папки скопированы"
                : "папки модпака уже содержат данные, ссылки не создавались";
            return new ModpackLinkResult(ModpackLinkStatus.Copied, updated, reason);
        }

        var message = !created && savesUnlinked
            ? "Часть папок не связана: миры останутся в папке сборки"
            : !created && keptLocal
                ? "Часть папок уже содержит данные и оставлена в сборке"
                : !created ? "Общие папки уже связаны" : null;

        return new ModpackLinkResult(ModpackLinkStatus.Linked, updated, message);
    }

    /// <summary>
    /// Removes the modpack folder and its manifest. Junction folders are removed as links only.
    /// A real (non-link) shared folder is deleted only after the user confirms, because its content
    /// is not shared and would be lost.
    /// </summary>
    public async Task<ModpackDeleteResult> DeleteModpackAsync(
        ModpackManifest manifest,
        string modpacksRoot,
        CancellationToken cancellationToken = default)
    {
        var modpackDir = ModpackManifest.ResolveFolder(modpacksRoot, manifest.FolderName);
        if (modpackDir is null)
            return new ModpackDeleteResult(ModpackDeleteStatus.MissingModpack, new[] { "некорректное имя папки сборки" });
        if (!Directory.Exists(modpackDir))
            return new ModpackDeleteResult(ModpackDeleteStatus.MissingModpack, Array.Empty<string>());

        var warnings = new List<string>();

        foreach (var folder in ModpackManifest.SharedFolders)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var path = Path.Combine(modpackDir, folder);
            if (!Directory.Exists(path))
                continue;

            if (IsDirectoryLink(path))
                continue;

            // Not a link: the content lives only inside the modpack folder.
            warnings.Add($"папка {folder}/ модпака не является ссылкой, удаление затронет её содержимое");

            var confirmed = await _confirmation
                .ConfirmAsync(
                    "Удаление модпака",
                    $"Папка {folder}/ модпака не является ссылкой на общую папку — её содержимое будет удалено.",
                    cancellationToken)
                .ConfigureAwait(false);

            if (!confirmed)
            {
                _logger.LogInformation("Modpack deletion cancelled by the user ({Folder} is not a link)", folder);
                return new ModpackDeleteResult(ModpackDeleteStatus.Cancelled, warnings);
            }
        }

        try
        {
            foreach (var folder in ModpackManifest.SharedFolders)
            {
                var path = Path.Combine(modpackDir, folder);
                if (!directoryExists(path))
                    continue;

                if (IsDirectoryLink(path))
                {
                    // A junction must be removed as a link: unbind the reparse point, then drop the empty folder.
                    // Directory.Delete(link, ...) is not relied on here — it can surface AccessDenied for a
                    // junction on some machines, and recursive:true would risk walking into the target.
                    RemoveDirectoryLink(path);
                    TryDelete(path);
                }
                else
                {
                    DeleteDirectoryTree(path);
                }
            }

            // Everything else (mods/, config/, saves/, the manifest) belongs to the modpack.
            DeleteDirectoryTree(modpackDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Failed to delete modpack {Folder}", modpackDir);
            return new ModpackDeleteResult(ModpackDeleteStatus.MissingModpack,
                warnings.Append($"не удалось удалить папку модпака: {ex.Message}").ToList());
        }

        return new ModpackDeleteResult(ModpackDeleteStatus.Deleted, warnings);
    }

    /// <summary>
    /// Directory presence that tolerates a dangling junction (Directory.Exists is false for those,
    /// but the link itself still has to be removed).
    /// </summary>
    internal static bool directoryExists(string path)
    {
        if (Directory.Exists(path))
            return true;

        try
        {
            // A dangling junction does not show up in Directory.Exists, but the entry still has to be removed.
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes the reparse point itself with FSCTL_DELETE_REPARSE_POINT. The target is never touched:
    /// the link's own data stream is cleared, which turns the entry back into a plain empty folder.
    /// </summary>
    internal static void RemoveLinkForCleanup(string path) => RemoveDirectoryLink(path);

    private static void RemoveDirectoryLink(string path)
    {
        var header = new byte[8]; // only ReparseTag is needed for FSCTL_DELETE_REPARSE_POINT
        using var handle = CreateFileW(
            path,
            0x40000000, // GENERIC_WRITE
            0x1 | 0x2,  // FILE_SHARE_READ | FILE_SHARE_WRITE
            IntPtr.Zero,
            3, // OPEN_EXISTING
            0x02000000 | 0x00200000, // FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            var code = Marshal.GetLastWin32Error();
            throw new IOException($"Не удалось открыть ссылку {path}: {new System.ComponentModel.Win32Exception(code).Message}");
        }

        BitConverter.GetBytes(IoReparseTagMountPoint).CopyTo(header, 0);

        if (!DeviceIoControl(handle, FsctlDeleteReparsePoint, header, header.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            var code = Marshal.GetLastWin32Error();
            throw new IOException($"Не удалось удалить ссылку {path}: {new System.ComponentModel.Win32Exception(code).Message}");
        }
    }

    /// <summary>
    /// True only when the path itself is a link to a folder. A plain folder named <c>x</c> plus a dangling
    /// <c>x</c> link can coexist (a dangling junction is invisible to Directory.Exists but File.GetAttributes
    /// resolves it by the plain folder name), so the opened handle has to be checked as well.
    /// </summary>
    internal static bool IsDirectoryLink(string path)
    {
        if (!IsReparsePoint(path))
            return false;

        try
        {
            using var handle = CreateFileW(
                path,
                0, // query attributes only
                0x1 | 0x2, // FILE_SHARE_READ | FILE_SHARE_WRITE
                IntPtr.Zero,
                3, // OPEN_EXISTING
                0x02000000 | 0x00200000, // FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT
                IntPtr.Zero);

            // Dangling target: the link cannot be opened, which is still a link (it has to be removed as one).
            return handle.IsInvalid || GetFileInformationByHandleEx(
                handle,
                0, // FileBasicInfo
                out var info,
                (uint)Marshal.SizeOf<FileBasicInformation>()) && info.FileAttributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Creates a directory junction without spawning cmd.exe: an empty folder gets an
    /// IO_REPARSE_TAG_MOUNT_POINT reparse point, the same thing <c>mklink /J</c> does.
    /// No admin rights are needed and no user-controlled text ever reaches a command line.
    /// </summary>
    internal static bool TryCreateJunction(string linkPath, string targetPath, out string? error)
    {
        error = null;

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            error = "junctions are Windows-only";
            return false;
        }

        if (IsDirectoryLink(linkPath) || Directory.Exists(linkPath))
        {
            error = "link path already exists";
            return false;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
            Directory.CreateDirectory(linkPath);

            var fullTarget = Path.GetFullPath(targetPath);
            if (!TrySetMountPoint(linkPath, fullTarget, out error) || !IsDirectoryLink(linkPath))
            {
                error ??= "failed to set the reparse point";
                TryDelete(linkPath);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
                                   or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            TryDelete(linkPath);
            return false;
        }
    }

    /// <summary>
    /// Writes one REPARSE_DATA_BUFFER with IO_REPARSE_TAG_MOUNT_POINT. The substitute name is the
    /// NT path (<c>\??\C:\...</c>), the print name is the Win32 path Explorer shows.
    /// </summary>
    private static bool TrySetMountPoint(string linkPath, string targetPath, out string? error)
    {
        error = null;

        const int nullCharBytes = 2;

        var substituteBytes = Encoding.Unicode.GetBytes(@"\??\" + targetPath);
        var printBytes = Encoding.Unicode.GetBytes(targetPath);
        var pathBytes = substituteBytes.Length + nullCharBytes + printBytes.Length + nullCharBytes;

        // ReparseDataLength and the name offsets are 16-bit fields.
        if (pathBytes + 8 > ushort.MaxValue)
        {
            error = "target path is too long for a junction";
            return false;
        }

        var dataLength = 8 + pathBytes;
        var buffer = new byte[8 + dataLength];

        BitConverter.GetBytes(IoReparseTagMountPoint).CopyTo(buffer, 0);
        BitConverter.GetBytes((ushort)dataLength).CopyTo(buffer, 4);
        BitConverter.GetBytes((ushort)0).CopyTo(buffer, 6);
        BitConverter.GetBytes((ushort)0).CopyTo(buffer, 8); // SubstituteNameOffset
        BitConverter.GetBytes((ushort)substituteBytes.Length).CopyTo(buffer, 10);
        BitConverter.GetBytes((ushort)(substituteBytes.Length + nullCharBytes)).CopyTo(buffer, 12); // PrintNameOffset
        BitConverter.GetBytes((ushort)printBytes.Length).CopyTo(buffer, 14);
        substituteBytes.CopyTo(buffer, 16);
        printBytes.CopyTo(buffer, 16 + substituteBytes.Length + nullCharBytes);

        using var handle = CreateFileW(
            linkPath,
            0x40000000, // GENERIC_WRITE
            0x1 | 0x2,  // FILE_SHARE_READ | FILE_SHARE_WRITE
            IntPtr.Zero,
            3, // OPEN_EXISTING
            0x02000000 | 0x00200000, // FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        if (!DeviceIoControl(handle, FsctlSetReparsePoint, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        return true;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        Microsoft.Win32.SafeHandles.SafeFileHandle device, uint controlCode, byte[] inBuffer, int inBufferSize,
        IntPtr outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(
        Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, out FileBasicInformation info, uint bufferSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInformation
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public FileAttributes FileAttributes;
        private readonly uint _padding;
    }

    /// <summary>
    /// Deletes a directory tree without ever walking through a junction: a link is unbound and removed as an
    /// empty folder, real content is deleted entry by entry. <c>Directory.Delete(path, recursive: true)</c>
    /// refuses a directory that contains a junction (AccessDenied on Windows), which is exactly a trashed
    /// modpack whose shared folders are links.
    /// </summary>
    internal static void DeleteDirectoryTree(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
            return;
        }

        if (!Directory.Exists(path) && !IsDirectoryLink(path))
            return;

        // Post-order walk with an explicit stack: a deeply nested folder must not overflow the process stack
        // (a StackOverflowException cannot be caught and would kill the launcher without a crash report).
        var pending = new Stack<(string Path, bool Expanded)>();
        pending.Push((path, false));

        while (pending.Count > 0)
        {
            var (current, expanded) = pending.Pop();

            if (IsDirectoryLink(current))
            {
                RemoveDirectoryLink(current);
                TryDelete(current);
                continue;
            }

            if (!expanded)
            {
                if (!Directory.Exists(current))
                    continue;

                // The parent is pushed first and popped last, after every child is gone.
                pending.Push((current, true));

                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    if (Directory.Exists(entry) || IsDirectoryLink(entry))
                        pending.Push((entry, false));
                    else
                        File.Delete(entry);
                }

                continue;
            }

            if (Directory.Exists(current))
                Directory.Delete(current, recursive: false);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (directoryExists(path))
                Directory.Delete(path, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task CopyDirectoryAsync(
        string source,
        string destination,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            progress?.Report($"Копирование {relative}...");

            await using var input = File.OpenRead(file);
            await using var output = File.Create(target);
            await input.CopyToAsync(output, CopyChunkSize, cancellationToken).ConfigureAwait(false);
        }
    }
}
