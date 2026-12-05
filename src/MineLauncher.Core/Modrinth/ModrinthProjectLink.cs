namespace MineLauncher.Core.Modrinth;

/// <summary>
/// A Modrinth link of a description points at another project ("this", "here"). Such a link is opened on the
/// launcher's own page; a badge of Discord or GitHub is not ours to show and stays with the browser.
/// </summary>
public static class ModrinthProjectLink
{
    /// <summary>
    /// Pulls the project slug out of <c>modrinth.com/mod/{slug}</c> (also <c>/project/{slug}</c>, a version page and
    /// a query string). Returns false for every other site and for a link that is not a project page.
    /// </summary>
    public static bool TryParse(string? url, out string slug)
    {
        slug = string.Empty;
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            !IsModrinthHost(uri.Host))
        {
            return false;
        }

        // /mod/{slug}/version/{id} and /mod/{slug}?x=y both lead to the project page.
        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length < 2)
            return false;

        var kind = segments[0];
        if (!string.Equals(kind, "mod", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(kind, "project", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        slug = Uri.UnescapeDataString(segments[1]);
        return slug.Length > 0;
    }

    private static bool IsModrinthHost(string host)
        => string.Equals(host, "modrinth.com", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".modrinth.com", StringComparison.OrdinalIgnoreCase);
}
