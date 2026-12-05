using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MineLauncher.Core.Modpacks;

/// <summary>
/// Lists the imported modpacks by scanning <c>{modpacksRoot}/*/.minelauncher-modpack.json</c>.
/// A broken manifest (hand-edited, half-deleted folder) is skipped with a log entry, never thrown.
/// <para>
/// A build is identified by its <see cref="ModpackManifest.FolderName"/>: several builds may share one
/// <see cref="ModpackManifest.LaunchVersionName"/> (Vanilla 1.21.11 and Fabric 1.21.11), so the launch version
/// is never used for uniqueness. Every folder is listed, in folder order, whatever versions they point to.
/// </para>
/// </summary>
public sealed class ModpackRegistry
{
    private readonly ILogger<ModpackRegistry> _logger;

    public ModpackRegistry(ILogger<ModpackRegistry>? logger = null)
    {
        _logger = logger ?? NullLogger<ModpackRegistry>.Instance;
    }

    public Task<IReadOnlyList<ModpackManifest>> ListAsync(string modpacksRoot, CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<ModpackManifest>>(() =>
        {
            var result = new List<ModpackManifest>();
            if (!Directory.Exists(modpacksRoot))
                return result;

            string[] folders;
            try
            {
                folders = Directory.GetDirectories(modpacksRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A root that cannot be read is not "no builds": the caller keeps the list it already shows.
                throw;
            }

            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    // A build in the modpacks root is identified by the folder it lives in; a manifest naming
                    // another build is not trusted (it could redirect deletion or a move).
                    var manifest = ModpackManifestJson.TryRead(folder, requireFolderNameMatch: true);
                    if (manifest is null)
                    {
                        // One unreadable folder must never hide the rest of the builds.
                        _logger.LogWarning("Skipping modpack folder {Folder}: manifest missing or invalid", folder);
                        continue;
                    }

                    result.Add(manifest);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or NotSupportedException or PathTooLongException or System.Security.SecurityException)
                {
                    _logger.LogWarning(ex, "Skipping modpack folder {Folder}", folder);
                }
            }

            return result
                .OrderByDescending(m => m.ImportedAt)
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, cancellationToken);

    public async Task<ModpackManifest?> GetAsync(string buildId, string modpacksRoot, CancellationToken cancellationToken = default)
    {
        var all = await ListAsync(modpacksRoot, cancellationToken).ConfigureAwait(false);
        return all.FirstOrDefault(m => IsSameBuild(m, buildId));
    }

    /// <summary>Stores the Modrinth project icon in the manifest, so the build list can render it offline.</summary>
    public async Task SetIconAsync(string modpackFolder, string? iconUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(iconUrl))
            return;

        try
        {
            var manifest = ModpackManifestJson.TryRead(modpackFolder);
            if (manifest is null || !string.IsNullOrWhiteSpace(manifest.IconUrl))
                return;

            await ModpackManifestJson
                .WriteAsync(modpackFolder, manifest with { IconUrl = iconUrl }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            _logger.LogWarning(ex, "Cannot store the Modrinth icon for {Folder}", modpackFolder);
        }
    }

    /// <summary>
    /// True when <paramref name="build"/> is the build named <paramref name="buildId"/>. The folder is the id; the
    /// stored version id is still accepted for manifests written by older launcher builds.
    /// </summary>
    public static bool IsSameBuild(ModpackManifest build, string? buildId)
        => !string.IsNullOrWhiteSpace(buildId)
           && (string.Equals(build.FolderName, buildId, StringComparison.OrdinalIgnoreCase)
               || string.Equals(build.VersionId, buildId, StringComparison.OrdinalIgnoreCase));
}
