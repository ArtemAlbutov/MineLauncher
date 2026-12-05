namespace MineLauncher.Core.Services;

/// <summary>
/// Copies a damaged JSON file next to itself before the owner starts a new document. The original is kept:
/// a corrupted accounts list or mod registry is still the only copy of the user's data, and a silent
/// overwrite would destroy it. Quarantine is best effort and never throws.
/// </summary>
public static class FileQuarantine
{
    /// <summary>Returns the path of the preserved copy, or null when the file does not exist / cannot be copied.</summary>
    public static string? TryPreserve(string path, string reason = "corrupt")
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
            var candidate = $"{path}.{reason}-{stamp}";
            for (var index = 2; File.Exists(candidate); index++)
                candidate = $"{path}.{reason}-{stamp}-{index}";

            File.Copy(path, candidate, overwrite: false);
            return candidate;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
