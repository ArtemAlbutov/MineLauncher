using System.Text.Json;

namespace MineLauncher.Core.ModLoaders;

/// <summary>
/// Finds an already installed loader version by reading the version jsons directly.
/// The CmlLib installers can hit the network before their "already installed" check,
/// which makes a repeat install slow (or impossible when the loader's maven is unreachable).
/// </summary>
internal static class InstalledVersionLookup
{
    /// <summary>Returns the version id when <c>versions/{folder}/{file}.json</c> exists and inherits from the MC version.</summary>
    internal static string? Find(string versionsDirectory, string folderName, string fileName, string mcVersion)
    {
        var path = Path.Combine(versionsDirectory, folderName, fileName + ".json");
        if (!File.Exists(path))
            return null;

        try
        {
            // FileShare.ReadWrite: a concurrent installer may hold the same json open for writing.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var document = JsonDocument.Parse(stream);

            var root = document.RootElement;
            if (!root.TryGetProperty("inheritsFrom", out var parent) ||
                !string.Equals(parent.GetString(), mcVersion, StringComparison.Ordinal))
            {
                return null;
            }

            return root.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } versionId
                ? versionId
                : folderName;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
