using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace MineLauncher.App.Services;

/// <summary>
/// Images of a mod description, as Modrinth writes them.
/// <para>
/// A dead remote link (removed file, rotated CDN URL, blocked host, non-image answer) makes the renderer paint
/// its own "image not found" bitmap or a red frame around the alt text. So only an image that really decoded
/// is kept in the Markdown: <see cref="PruneBrokenImagesAsync"/> loads every remote image through the same
/// cache the screenshot thumbnails use and erases the ones that did not survive — no frame, no placeholder,
/// no broken-link text left on the page.
/// </para>
/// </summary>
public static partial class MarkdownImagePlugin
{
    /// <summary>One timeout for a whole description: a slow CDN must not hold the page.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Modrinth descriptions are re-rendered on translate; a second pass over the same links costs one
    /// cache hit each, but the verdict is already known and is reused.
    /// </summary>
    private static readonly Dictionary<string, bool> Verdicts = new(StringComparer.Ordinal);

    /// <summary>The verdict cache lives for the session; past this size it is cleared, not grown.</summary>
    private const int MaxVerdicts = 2_000;

    /// <summary>
    /// Returns the Markdown with every image that cannot be decoded removed. Images are loaded in parallel,
    /// each one only once per session (the disk/memory cache of <see cref="ImageLoader"/> answers the rest).
    /// </summary>
    public static async Task<string> PruneBrokenImagesAsync(string markdown, CancellationToken cancellationToken = default)
    {
        var urls = ExtractRemoteImages(markdown).Distinct(StringComparer.Ordinal).ToList();
        if (urls.Count == 0)
            return markdown;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(Budget);

        var alive = new HashSet<string>(StringComparer.Ordinal);

        // Written from parallel workers: a plain Dictionary is not thread-safe.
        var known = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        lock (Verdicts)
        {
            foreach (var url in urls)
                if (Verdicts.TryGetValue(url, out var ok))
                    known[url] = ok;
        }

        try
        {
            await Parallel.ForEachAsync(urls.Where(u => !known.ContainsKey(u)).ToArray(),
                    new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = budget.Token },
                    async (url, token) =>
                    {
                        // ImageLoader never throws: a missing image is a null answer, not a failed request.
                        var bitmap = await ImageLoader.GetOrLoadAsync(url, ImageLoader.CreateClient()).ConfigureAwait(false);
                        known[url] = bitmap is not null;
                    })
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The 20-second budget expired. The verdicts collected so far are valid; an unresolved image is
            // treated as dead and removed, so the page never paints a broken frame.
        }

        foreach (var (url, ok) in known)
        {
            lock (Verdicts)
            {
                if (Verdicts.Count > MaxVerdicts)
                    Verdicts.Clear();

                Verdicts[url] = ok;
            }

            if (ok)
                alive.Add(url);
        }

        return RemoteImageRegex().Replace(markdown, match =>
            alive.Contains(match.Groups["url"].Value) ? match.Value : string.Empty);
    }

    /// <summary>
    /// <c>![](bad-link)</c> -> nothing: a scheme-less URL is what a dead image looks like after sanitizing,
    /// and the renderer would show both a broken frame and the URL as text.
    /// </summary>
    public static string StripBrokenImageLinks(string markdown)
        => BrokenImageRegex().Replace(markdown, string.Empty);

    /// <summary>URLs of every remote Markdown image, in document order (duplicates included).</summary>
    public static IReadOnlyList<string> ExtractRemoteImages(string markdown)
    {
        var urls = new List<string>();
        foreach (Match match in RemoteImageRegex().Matches(markdown))
            urls.Add(match.Groups["url"].Value);
        return urls;
    }

    [GeneratedRegex(@"!\[(?<alt>[^\]]*)\]\(\s*<?(?<url>https?://[^)\s>]+)>?\s*\)")]
    private static partial Regex RemoteImageRegex();

    [GeneratedRegex(@"!\[[^\]]*\]\((?!https?://|avares://|file://)[^)]*\)")]
    private static partial Regex BrokenImageRegex();
}
