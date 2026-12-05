namespace MineLauncher.Core.Modpacks;

/// <summary>
/// Moves a build folder between the game root and the trash, including when they sit on different volumes.
/// <see cref="Directory.Move"/> throws ERROR_NOT_SAME_DEVICE there, which used to make delete/restore impossible
/// for an <c>mcPath</c> on another drive. The fallback copies real content, recreates junctions as junctions
/// (never copying the shared target), then removes the source without following any link.
/// </summary>
internal static class SafeDirectoryMove
{
    private const int ErrorNotSameDevice = unchecked((int)0x80070011);

    public static void Move(string source, string destination)
    {
        try
        {
            Directory.Move(source, destination);
            return;
        }
        catch (IOException ex) when (ex.HResult == ErrorNotSameDevice)
        {
            // Cross-volume: fall through to copy + delete.
        }

        try
        {
            CopyTree(source, destination);
        }
        catch
        {
            // A half-copied destination must not look like a build: remove it, the source is still intact.
            TryDeleteTree(destination);
            throw;
        }

        ModpackLinker.DeleteDirectoryTree(source);
    }

    /// <summary>Copies a tree, preserving directory junctions as junctions and never walking into their targets.</summary>
    internal static void CopyTree(string source, string destination)
    {
        if (!Directory.Exists(source) && !ModpackLinker.IsDirectoryLink(source))
            throw new DirectoryNotFoundException($"Папка не найдена: {source}");

        Directory.CreateDirectory(destination);

        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            var name = Path.GetFileName(entry);
            var target = Path.Combine(destination, name);

            if (ModpackLinker.IsDirectoryLink(entry))
            {
                // A link is a link, not its content: copying the shared libraries/assets would duplicate gigabytes
                // and the following source deletion would then leave two independent copies.
                var linkTarget = ResolveLinkTarget(entry);
                if (linkTarget is not null &&
                    ModpackLinker.TryCreateJunction(target, linkTarget, out _))
                {
                    continue;
                }

                // Dangling or unreadable link: an empty folder preserves the build structure, and the linker
                // rebinds it to the shared root on the next launch.
                Directory.CreateDirectory(target);
                continue;
            }

            if (Directory.Exists(entry))
            {
                CopyTree(entry, target);
                continue;
            }

            File.Copy(entry, target, overwrite: false);
        }
    }

    private static string? ResolveLinkTarget(string linkPath)
    {
        try
        {
            var target = new DirectoryInfo(linkPath).LinkTarget;
            if (string.IsNullOrWhiteSpace(target))
                return null;

            return Path.IsPathRooted(target)
                ? target
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(linkPath) ?? string.Empty, target));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static void TryDeleteTree(string path)
    {
        try
        {
            ModpackLinker.DeleteDirectoryTree(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the original exception still describes the failed move.
        }
    }
}
