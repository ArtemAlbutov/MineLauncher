using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MineLauncher.Core.Modrinth;

namespace MineLauncher.App.Services;

/// <summary>
/// Google Translate's public endpoint (the one the web widget uses, no API key), used for Modrinth descriptions.
/// <para>
/// The whole Markdown body is translated, headings and list items included: the old version sent only paragraphs,
/// so headings like <c>Feature</c> were skipped. Technical terms, links and code are protected by
/// <see cref="TranslationMask"/>: the body is masked into <c>[[TERM_n]]</c>/<c>[[CODE_n]]</c>/... placeholders
/// before the request and restored after it, so <c>Fabric</c> stays <c>Fabric</c>, an icon stays an icon and a
/// file path stays a file path.
/// </para>
/// <para>
/// The body is split into paragraphs and sent several at a time (<see cref="MaxConcurrency"/>): a page of ten
/// paragraphs used to wait for ten round trips one after another, which is why "Перевести" felt hung.
/// </para>
/// <para>
/// <c>translate.googleapis.com</c> answers anonymous launchers with <c>429 Too Many Requests</c> (the endpoint the
/// widget uses is throttled per IP), so the request goes to <c>clients5.google.com</c> first and falls back to the
/// old host. The two answer different JSON shapes; both are parsed here.
/// </para>
/// </summary>
public sealed class TranslateService
{
    /// <summary>
    /// Public endpoints, tried in order. clients5 is the one that keeps working when the widget host is
    /// rate-limited; the googleapis host stays as a fallback for networks where clients5 is blocked.
    /// </summary>
    private static readonly string[] Endpoints =
    {
        "https://clients5.google.com/translate_a/t?client=dict-chrome-ex",
        "https://translate.googleapis.com/translate_a/single?client=gtx&dt=t",
    };

    /// <summary>
    /// Characters per request. The limit is the URL, not the text: 1200 Cyrillic characters become ~6.5 KB
    /// after percent-encoding, which still fits every proxy on the way. The old 1500 became an 8 KB URL and
    /// was refused with 414/400 on some networks.
    /// </summary>
    private const int MaxChunkChars = 1_200;

    /// <summary>Modrinth bodies reach hundreds of KB; a page needs a readable description, not a book.</summary>
    private const int MaxTotalChars = 40_000;

    /// <summary>Deadline of the whole translation: a convenience action must never hang the page.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>A placeholder the translator split between two sentences can be sent again as a whole.</summary>
    private const int MaxRetries = 2;

    /// <summary>
    /// Paragraphs in flight at once. Google throttles an anonymous client that floods the endpoint, so the limit
    /// is low; four requests still cut the wait of a long page by about 75%.
    /// </summary>
    private const int MaxConcurrency = 4;

    private readonly HttpClient _http;

    public TranslateService(HttpClient http) => _http = http;

    /// <summary>
    /// Returns the body in Russian, or null when the service could not be asked (offline, blocked) or when the
    /// answer lost its Markdown (the caller then keeps the original and says so).
    /// </summary>
    public async Task<TranslationResult> TranslateToRussianAsync(string markdown, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return TranslationResult.Failed(TranslationFailure.Empty);

        var source = markdown.Length <= MaxTotalChars ? markdown : markdown[..MaxTotalChars];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);

        var mask = TranslationMask.Create(source);
        var chunks = mask.Chunks(MaxChunkChars).ToList();

        // Every chunk keeps its place in the page: the paragraphs are translated out of order, the answer is glued
        // back in order.
        var translated = new string?[chunks.Count];
        try
        {
            await Parallel.ForEachAsync(
                    Enumerable.Range(0, chunks.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrency, CancellationToken = timeout.Token },
                    async (index, token) => translated[index] = await TranslateChunkAsync(chunks[index], token)
                        .ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The deadline, not the user: report it as "no answer" so the page can say so.
            return TranslationResult.Failed(TranslationFailure.NoAnswer);
        }

        // Every request failed: there is no answer to show at all.
        if (translated.All(chunk => chunk is null))
            return TranslationResult.Failed(TranslationFailure.NoAnswer);

        var result = new StringBuilder(source.Length + 256);
        for (var index = 0; index < chunks.Count; index++)
        {
            // A chunk that could not be translated (or lost a placeholder) keeps its original text: a link
            // or an image restored from the source is better than an English page with a missing icon.
            var chunk = translated[index];
            result.Append(mask.Restore(chunk ?? chunks[index])).Append("\n\n");
        }

        var body = ExtraNewLinesRegex.Replace(result.ToString(), "\n\n").Trim();

        // A body that lost an icon, a link or a code fence is not worth showing in Russian: the page falls back
        // to the original instead of rendering "[](https://...)".
        if (!TranslationMask.KeepsMarkup(body))
            return TranslationResult.Failed(TranslationFailure.MarkupBroken);

        return TranslationResult.Success(markdown.Length <= MaxTotalChars
            ? body
            : body + "\n\n…описание сокращено");
    }

    /// <summary>
    /// Sends one chunk of masked text. A placeholder cut by the sentence splitter comes back unbalanced, and that
    /// cannot be restored: such a chunk is sent again as a whole, then kept masked (restored from the source).
    /// </summary>
    private async Task<string?> TranslateChunkAsync(string chunk, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(chunk))
            return chunk;

        var split = chunk.Contains("\n\n", StringComparison.Ordinal) && chunk.Length > MaxChunkChars;
        var current = chunk;

        for (var attempt = 0; ; attempt++)
        {
            var translated = await TranslateSingleAsync(current, cancellationToken).ConfigureAwait(false);
            if (translated is null)
                return null;

            var expected = CountPlaceholders(current);
            var complete = !HasUnbalancedPlaceholder(translated) && CountPlaceholders(translated) == expected;
            if (complete)
                return translated;

            // A dropped placeholder means a link, an image or a code fence would silently disappear from the
            // page. Send the whole chunk once more; a chunk that still loses one keeps its original form.
            if (!split || attempt == MaxRetries)
                return null;

            // The splitter of the endpoint broke a placeholder: the whole chunk again, in one request.
            current = chunk;
            split = false;
        }
    }

    /// <summary>How many masked values a text carries; the answer must carry exactly the same number.</summary>
    private static int CountPlaceholders(string text)
        => string.IsNullOrEmpty(text) ? 0 : PlaceholderRegex.Matches(text).Count;

    /// <summary>
    /// A placeholder has to come back exactly once and whole. The number is all that matters: Google may put
    /// spaces inside the brackets (<c>[[ TERM_1 ]]</c>) or translate the kind name (<c>[[ТЕРМ_1]]</c>).
    /// </summary>
    internal static bool HasUnbalancedPlaceholder(string translated)
    {
        var opened = 0;
        foreach (Match match in PlaceholderRegex.Matches(translated))
        {
            // An opening "[[x" with no closer between it and this match was swallowed by the sentence merge.
            var between = translated[opened..match.Index];
            if (between.Count(c => c == '[') > 0)
                return true;

            opened = match.Index + match.Length;
        }

        return translated[opened..].Contains("[[", StringComparison.Ordinal);
    }

    /// <summary>
    /// One request, endpoint by endpoint. A non-2xx answer (429 included) moves on to the next host instead of
    /// ending the whole translation: with only one host a rate limit meant "перевод не работает".
    /// </summary>
    private async Task<string?> TranslateSingleAsync(string chunk, CancellationToken cancellationToken)
    {
        string query;
        try
        {
            query = Uri.EscapeDataString(chunk);
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException)
        {
            // An unpaired surrogate in a mod description must not reach the page.
            return null;
        }

        foreach (var endpoint in Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var response = await _http
                    .GetAsync($"{endpoint}&sl=auto&tl=ru&q={query}", cancellationToken)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    continue;

                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var text = ParseAnswer(json);
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                // Offline, a blocked host or a timeout: the next endpoint may still answer.
            }
        }

        return null;
    }

    /// <summary>
    /// Pulls the segments out of both known shapes:
    /// <list type="bullet">
    /// <item>clients5: <c>[["перевод","en"],["ещё","en"]]</c>;</item>
    /// <item>translate.googleapis: <c>[[["перевод","source",...],["...","..."]],...]</c>.</item>
    /// </list>
    /// Read with a <see cref="JsonDocument"/> instead of typed models: the array shape is not stable.
    /// </summary>
    internal static string? ParseAnswer(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
                return null;

            var first = root[0];
            if (first.ValueKind == JsonValueKind.String)
                return first.GetString();

            if (first.ValueKind != JsonValueKind.Array || first.GetArrayLength() == 0)
                return null;

            var builder = new StringBuilder();
            if (first[0].ValueKind == JsonValueKind.String)
            {
                // clients5: the top level already holds [translation, source] pairs.
                foreach (var segment in root.EnumerateArray())
                    AppendSegment(segment, builder);
            }
            else
            {
                // translate.googleapis: the pairs are nested one level deeper.
                foreach (var segment in first.EnumerateArray())
                    AppendSegment(segment, builder);
            }

            return builder.Length > 0 ? builder.ToString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Appends the first string of one <c>[text, source, ...]</c> pair.</summary>
    private static void AppendSegment(JsonElement segment, StringBuilder builder)
    {
        if (segment.ValueKind != JsonValueKind.Array || segment.GetArrayLength() == 0)
            return;

        var part = segment[0];
        if (part.ValueKind == JsonValueKind.String)
            builder.Append(part.GetString());
    }

    /// <summary>A placeholder of either script: <c>[[CODE_1]]</c> or <c>[[ ТЕРМ _ 1 ]]</c>.</summary>
    private static readonly Regex PlaceholderRegex = new(
        @"\[\[\s*[A-Za-zА-Яа-яЁё_]+?\s*_?\s*\d+\s*\]\]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ExtraNewLinesRegex = new(@"\n{3,}", RegexOptions.Compiled);
}
