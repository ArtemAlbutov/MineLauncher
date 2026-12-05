using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MineLauncher.Core.Modrinth;

/// <summary>
/// The "disguise" pass of the description translator. A translator rewrites technical terms (<c>Fabric</c> ->
/// «Ткань»), breaks URLs and file paths, and confuses the structure of a Markdown body. So the body is masked
/// before the request and restored after it:
/// <list type="number">
/// <item>fenced code, tables, images, links and bare URLs become <c>[[FENCE_n]]</c>, <c>[[TABLE_n]]</c>,
/// <c>[[IMG_n]]</c>, <c>[[LINK_n]]</c> and <c>[[URL_n]]</c>;</item>
/// <item>the loader names and other terms that must not be translated become <c>[[TERM_n]]</c>;</item>
/// <item>the leading <c>#</c> of a heading is cut, so short headings (<c>Feature</c>) are really translated;</item>
/// <item>after the answer everything goes back to its place.</item>
/// </list>
/// Everything is masked inside one body: the old translation went paragraph by paragraph, which is why headings
/// were skipped. The body is then sent as a few requests (<see cref="Chunks"/>), one per line or paragraph.
/// </summary>
public sealed partial class TranslationMask
{
    /// <summary>Words the translator must leave alone, matched case-sensitively (<c>mod</c> stays prose).</summary>
    public static readonly IReadOnlyList<string> Terms =
    [
        "MCCustomSkinLoader", "ModLauncher", "NeoForge", "Modrinth", "Minecraft", "OptiFine", "Runtime",
        "Sodium", "Fabric", "Forge", "Quilt", "Mojang", "Loader", "Mods", "Mod", "API", "JAR", "Java",
        "JSON", "GUI", "Iris",
    ];

    /// <summary>The kinds written here, longest first, so a translated name still matches its kind.</summary>
    private static readonly string[] KnownKinds =
        ["HEADWORD", "IMGREF", "FENCE", "TABLE", "CODE", "LINK", "TERM", "IMG", "URL", "HEAD"];

    private readonly Dictionary<string, string> _originals = [];

    /// <summary>The placeholders that have to be a request of their own (a fence, a table, an image).</summary>
    private readonly HashSet<string> _blocks = [];

    private TranslationMask()
    {
    }

    /// <summary>The masked body: what would go to the translator as a single request.</summary>
    public string Masked { get; private set; } = string.Empty;

    /// <summary>Masks <paramref name="markdown"/> and returns the body it belongs to.</summary>
    public static TranslationMask Create(string markdown)
    {
        var mask = new TranslationMask();

        // Leading/trailing blank lines are not content: the page layout supplies them.
        mask.Masked = mask.Mask(markdown.Replace("\r\n", "\n").Trim('\n'));
        return mask;
    }

    /// <summary>
    /// Rebuilds the Markdown from a translated (already masked) text. A placeholder the translator dropped is put
    /// back from the source: losing a code fence or a file path is worse than a repeated word.
    /// A placeholder glued to the previous word (<c>on[[TERM_1]]</c>) gets its space back, so the text does not
    /// turn into one word.
    /// </summary>
    public string Restore(string translated)
    {
        if (string.IsNullOrEmpty(translated))
            return string.Empty;

        // A heading sign glued to the previous word ("Intro.# Title") is the translator's doing: it splits the paragraph.
        translated = GluedHeadingRegex().Replace(translated, "\n\n$1");

        return PlaceholderRegex().Replace(translated, match =>
        {
            // The regex can start a match on the "[" that closes an inner bracket ("[[ ТЕРМ_1 ]]]"): the kind
            // may come back empty, and then the placeholder is left as the translator sent it.
            var parts = PlaceholderRegex().Match(match.Value);
            var kind = parts.Groups["kind"].Length > 0 ? Kind(parts.Groups["kind"].Value) : null;
            if (kind is null)
                return match.Value;

            var original = _originals.TryGetValue($"{kind}_{parts.Groups["n"].Value}", out var found)
                ? found
                : kind == "HEAD"
                    // A heading mark lost its "#": it still separates the blocks when it is put back.
                    ? "\n\n# "
                    // The number is mangled: restore by kind, which the translator usually keeps ("ТЕРМ" reads as TERM).
                    : Representative(kind);

            var glued = match.Index > 0
                        && !char.IsWhiteSpace(translated[match.Index - 1])
                        && !char.IsPunctuation(translated[match.Index - 1])
                        && NeedsSpaceBefore(kind);

            return glued ? " " + original : original;
        });
    }

    /// <summary>A word placeholder glued to the text would merge into it; a block or a link must not grow a space.</summary>
    private static bool NeedsSpaceBefore(string kind)
        => kind is "TERM" or "HEADWORD" or "CODE";

    /// <summary>
    /// Whether a translated body kept its Markdown: no leftover placeholder, no <c>[](url)</c> (an image or link whose
    /// label was lost), no unbalanced link bracket and no broken image. A body that fails this test is not shown:
    /// the page falls back to the original instead, because a description without its icons and links is worse
    /// than an untranslated one.
    /// </summary>
    public static bool KeepsMarkup(string? translated)
    {
        if (string.IsNullOrEmpty(translated))
            return false;

        var text = translated;

        // A placeholder nobody restored would be rendered as literal text.
        if (PlaceholderRegex().IsMatch(text) || text.Contains("[[", StringComparison.Ordinal))
            return false;

        // "[](url)" and "[]()": the label of a link or of an image was dropped.
        if (EmptyLabelRegex().IsMatch(text))
            return false;

        // An image without a readable target paints a broken frame.
        if (BrokenImageRegex().IsMatch(text))
            return false;

        // Code fences must stay pairs, otherwise everything below them turns into a code block. A body without a
        // fence splits into one part, one pair into three.
        return text.Split("```").Length % 2 == 1;
    }

    /// <summary>
    /// Splits the masked body into requests: a heading, a block (fence, table, image) or a paragraph each.
    /// Google glues a short heading ("Feature") to the next line of a long request and skips it; on a line of its
    /// own it is translated.
    /// </summary>
    public IEnumerable<string> Chunks(int maxChars)
    {
        // Every block is framed by the blank lines it stood next to; the body itself is left untouched, so a
        // chunk can be restored exactly as it was when the service refuses it.
        var markers = new List<string>();
        // A fence is its lines as one block (open, code, close): it gets blank lines even at the edges of the body.
        var text = FenceBlockRegex().Replace(Masked, m => "\n\n" + m.Value + "\n\n");
        foreach (var block in _blocks)
            text = Cut(text, block, markers);

        // "a\n\nb\n\nc" -> ["a", "b", "c"]: a blank line is a separator, not a part of a chunk.
        return text.Split("\n\n")
            .Select(chunk => WithoutMarkers(chunk, markers).Trim('\n'))
            .Where(chunk => chunk.Trim().Length > 0)
            // A table or a fence is one request: per line it would lose its header or its code.
            .SelectMany(chunk => chunk.Length <= maxChars || IsBlock(chunk) ? [chunk] : HardSplit(chunk, maxChars))
            .ToList();
    }

    /// <summary>
    /// Puts a block onto lines of its own. The marks that framed it are placeholders of a kind that is never
    /// restored: they are stripped from the request and only show the splitter where a block begins and ends.
    /// </summary>
    private static string Cut(string text, string block, List<string> markers)
    {
        var at = text.IndexOf(block, StringComparison.Ordinal);
        if (at < 0 || IsBlankSeparated(text, at, block.Length))
            return text;

        var index = (markers.Count / 2 + 1).ToString(CultureInfo.InvariantCulture);
        var opening = $"[[XR_{index}x]]";
        var closing = $"[[XR_{index}y]]";
        markers.Add(opening);
        markers.Add(closing);

        return text[..at].TrimEnd('\n') + "\n\n" + opening + block + closing + "\n\n" + text[(at + block.Length)..].TrimStart('\n');
    }

    /// <summary>Whether the block already stands between two blank lines (or the edges of the body).</summary>
    private static bool IsBlankSeparated(string text, int at, int length)
    {
        var before = at == 0 || (text[at - 1] == '\n' && at > 0 && (at == 1 || text[at - 2] == '\n'));
        var end = at + length;
        var after = end == text.Length || (text[end] == '\n' && (end + 1 == text.Length || text[end + 1] == '\n'));
        return before && after;
    }

    private static string WithoutMarkers(string chunk, List<string> markers)
    {
        foreach (var marker in markers)
            chunk = chunk.Replace(marker, string.Empty, StringComparison.Ordinal);
        return chunk;
    }

    /// <summary>A table or a fence is one request: per line it would lose its header or its code.</summary>
    private static bool IsBlock(string chunk)
        => chunk.Contains("[[TABLE_", StringComparison.Ordinal)
           || chunk.TrimStart().StartsWith('|')
           || FenceRegex().IsMatch(chunk.Split('\n')[0])
           || chunk.Contains("[[FENCE_", StringComparison.Ordinal);

    /// <summary>The last resort for a paragraph longer than the request limit: split at a space, never in a placeholder.</summary>
    internal static IEnumerable<string> HardSplit(string chunk, int maxChars)
    {
        var rest = chunk;
        while (rest.Length > maxChars)
        {
            var cut = rest.LastIndexOf('\n', maxChars - 1);
            if (cut <= 0)
                cut = rest.LastIndexOf(". ", maxChars - 1);
            if (cut <= 0)
                cut = rest.LastIndexOf(' ', maxChars - 1);
            if (cut <= 0)
                cut = maxChars;

            var part = rest[..cut];
            var open = part.LastIndexOf("[[", StringComparison.Ordinal);
            if (open >= 0 && part.IndexOf("]]", open, StringComparison.Ordinal) < 0)
                part = part[..open];

            // An unclosed "[[" at the very start would make part empty and leave rest unchanged: an endless
            // loop on a malformed description. Cut the hard way, the placeholder is repaired by Restore.
            if (part.Length == 0)
                part = rest[..Math.Min(maxChars, rest.Length)];

            if (part.Trim().Length > 0)
                yield return part.Trim();
            rest = rest[part.Length..];
        }

        if (rest.Trim().Length > 0)
            yield return rest.Trim();
    }

    /// <summary>Cuts the leading <c>#</c>s of headings and masks blocks and terms. Returns the masked body.</summary>
    private string Mask(string text)
    {
        // Headings go without "#": glued to a symbol Google often keeps a short "Feature" as is.
        text = MaskAll(text, [new("HEAD", HeadingRegex(), IsBlock: false)]);

        // The text of a heading is masked only when it is one word: Google returns a lone capitalized word
        // ("Feature") unchanged, and a sentence is translated better with its own tense and neighbours.
        text = MaskAll(text, [new("HEADWORD", HeadingWordRegex(), IsBlock: false, OnlySingleWord: true)]);
        text = text.TrimEnd('\n');

        // Blocks first: their content may hold any term, and a URL inside a code comment must not be split.
        text = MaskFences(text);
        text = MaskAll(text,
        [
            new("TABLE", TableRegex(), IsBlock: true),

            // An image wrapped in a link ([![icon](img)](url), the Discord/GitHub badges) is masked as one unit
            // before the image and the link rules see its halves: otherwise a half survives as "[](url)".
            new("IMG", ImageLinkRegex(), IsBlock: true),
            new("IMG", ImageRegex(), IsBlock: true),
            new("IMGREF", ReferenceRegex(), IsBlock: true),
            new("CODE", InlineCodeRegex(), IsBlock: true),

            // An escaped character (\[ \] \( \!) is prose, not markup: without this rule the link rule below
            // would close a bracket that is meant to be printed.
            new("CODE", EscapedCharRegex(), IsBlock: false),

            // A link keeps its label and its address: half a link is worse than an untranslated one. Brackets
            // inside the label are allowed, so "[![alt](img)](url)" of a block the rules above did not catch
            // never leaves a bare "[](url)" behind.
            new("LINK", LinkRegex(), IsBlock: true),
            new("LINK", ReleaseRegex(), IsBlock: true),
            new("URL", BareUrlRegex(), IsBlock: false),
        ]);

        // Terms at the very end, in prose only: a URL or a code sample may hold any of the words.
        return MaskAll(text, [new("TERM", TermRegex(), IsBlock: false)]).TrimEnd('\n');
    }

    /// <summary>Splits a fence into a block of code and its two fence lines, so the code itself is never sent.</summary>
    private string MaskFences(string text)
    {
        var output = new StringBuilder(text.Length);
        var code = new StringBuilder();
        var inFence = false;
        foreach (var line in text.Split('\n'))
        {
            if (FenceRegex().IsMatch(line))
            {
                if (inFence && code.Length > 0)
                    output.Append(Store(code.ToString(), "FENCE", isBlock: true));

                code.Clear();
                inFence = !inFence;
                output.Append(Store(line, "CODE")).Append('\n');
                continue;
            }

            if (inFence)
                code.Append(line).Append('\n');
            else
                output.Append(line).Append('\n');
        }

        // An unclosed fence: the rest of the body is code.
        if (code.Length > 0)
            output.Append(Store(code.ToString(), "FENCE", isBlock: true));

        return output.ToString();
    }

    /// <summary>
    /// Applies the rules in order of their matches, so a placeholder made by one rule is never matched again by
    /// the next one, and an inner match (a URL inside a link) is dropped in favour of the outer one.
    /// </summary>
    private string MaskAll(string text, IReadOnlyList<Rule> rules)
    {
        var matches = rules
            .SelectMany(rule => rule.Regex.Matches(text).Cast<Match>().Select(match => (rule, match)))
            .OrderBy(pair => pair.match.Index)
            .ToList();

        var output = new StringBuilder(text.Length + matches.Count * 8);
        var last = 0;
        foreach (var (rule, match) in matches)
        {
            var (index, length, value) = (match.Index, match.Length, match.Value);
            if (rule.OnlySingleWord && value.Contains(' ', StringComparison.Ordinal))
                continue;

            // A match that lies inside the previous one (a URL in a link) is part of it.
            if (index < last)
                continue;

            output.Append(text, last, index - last).Append(Store(value, rule.Kind, rule.IsBlock));
            last = index + length;
        }

        output.Append(text, last, text.Length - last);
        return output.ToString();
    }

    /// <summary>Replaces a value by its placeholder and remembers it for <see cref="Restore"/>.</summary>
    private string Store(string value, string kind, bool isBlock = false)
    {
        var index = _originals.Count(pair => pair.Key.StartsWith(kind + "_", StringComparison.Ordinal)) + 1;
        var placeholder = $"[[{kind}_{index}]]";
        _originals[$"{kind}_{index}"] = value;
        if (isBlock)
            _blocks.Add(placeholder);
        return placeholder;
    }

    /// <summary>Maps a kind as it came back to the kind written here (the translator may translate the name).</summary>
    private static string? Kind(string name)
    {
        foreach (var kind in KnownKinds)
        {
            if (name.StartsWith(kind, StringComparison.OrdinalIgnoreCase))
                return kind;
        }

        return name.ToUpperInvariant() switch
        {
            "ТЕРМ" or "ТЕРМИН" => "TERM",
            "ЗАГОЛОВОК" or "ЗАГОЛОВ" => "HEAD",
            "ТАБЛИЦА" => "TABLE",
            "КОД" => "CODE",
            "ССЫЛКА" => "LINK",
            "АДРЕС" => "URL",
            "ИЗОБРАЖЕНИЕ" => "IMG",
            _ => null,
        };
    }

    /// <summary>The first original of a kind, used when the translator mangled the number of the placeholder.</summary>
    private string Representative(string kind)
    {
        // "TERM_10" is after "TERM_9", not after "TERM_1".
        var first = _originals
            .Select(pair => (pairKey: pair.Key, number: pair.Key.StartsWith(kind + "_", StringComparison.Ordinal)
                && int.TryParse(pair.Key[(kind.Length + 1)..], out var parsed) ? parsed : int.MaxValue, pair.Value))
            .Where(entry => entry.number != int.MaxValue)
            .OrderBy(entry => entry.number)
            .Select(entry => entry.Value)
            .FirstOrDefault();

        return first ?? (kind == "HEAD" ? "#" : string.Empty);
    }

    /// <summary>
    /// One masking rule; <c>OnlySingleWord</c> skips the matches that hold a space.
    /// </summary>
    private sealed record Rule(string Kind, Regex Regex, bool IsBlock, bool OnlySingleWord = false);

    /// <summary>A line that is entirely a fence (indentation and info string allowed).</summary>
    [GeneratedRegex(@"(?m)^[ \t]*```.*$")]
    private static partial Regex FenceRegex();

    /// <summary>A whole fence, from its opening line to its closing one.</summary>
    [GeneratedRegex(@"(?m)^[ \t]*```[^\n]*\n(?:[\s\S]*?\n)?[ \t]*```[ \t]*$")]
    private static partial Regex FenceBlockRegex();

    /// <summary>A run of table rows: a pipe at the start of two lines in a row.</summary>
    [GeneratedRegex(@"(?m)^[ \t]*\|.*(?:\n[ \t]*\|.*)+")]
    private static partial Regex TableRegex();

    /// <summary>A Markdown image: its path must not be translated.</summary>
    [GeneratedRegex(@"!\[[^\]\n]*\]\([^)\n]*\)")]
    private static partial Regex ImageRegex();

    /// <summary>An image wrapped in a link: <c>[![alt](img)](url)</c>, a badge of Discord or GitHub.</summary>
    [GeneratedRegex(@"\[!\[[^\]\n]*\]\([^)\n]*\)\]\([^)\n]*\)")]
    private static partial Regex ImageLinkRegex();

    /// <summary>A Markdown link, including one whose label holds an image.</summary>
    [GeneratedRegex(@"(?<!!)\[(?:[^\]\n]|\[[^\]\n]*\]\([^)\n]*\))*\]\([^)\n]*\)")]
    private static partial Regex LinkRegex();

    /// <summary>An escaped bracket or another escaped character (<c>\[</c>): prose, never markup.</summary>
    [GeneratedRegex(@"\\[\[\]()*_#`!<>~-]")]
    private static partial Regex EscapedCharRegex();

    /// <summary>A line holding a link or a bare URL only: a badge, a release or a changelog button.</summary>
    [GeneratedRegex(@"(?m)^[ \t]*(?:\[[^\]\n]*\]\([^)\n]*\)|https?://\S+)[ \t]*$")]
    private static partial Regex ReleaseRegex();

    /// <summary>A heading sign the translator glued to the previous word.</summary>
    [GeneratedRegex(@"(?<=[^\s#])(#{1,6}[ \t])")]
    private static partial Regex GluedHeadingRegex();

    /// <summary>A reference definition line: <c>[1]: https://example.com/x.png</c>.</summary>
    [GeneratedRegex(@"(?m)^[ \t]*\[[^\]\n]+\]:[ \t]*\S+[ \t]*$")]
    private static partial Regex ReferenceRegex();

    /// <summary>A bare URL.</summary>
    [GeneratedRegex(@"https?://[^\s<>()\[\]]+")]
    private static partial Regex BareUrlRegex();

    [GeneratedRegex(@"(?<!`)`+[^`\n]+?`+(?!`)")]
    private static partial Regex InlineCodeRegex();

    /// <summary>A term on word boundaries: "Mod" does not match "Modpack", "JAR" does not match "jar.jar".</summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}_])(?:MCCustomSkinLoader|ModLauncher|NeoForge|Modrinth|Minecraft|OptiFine|Runtime|Sodium|Fabric|Forge|Quilt|Mojang|Loader|Mods|Mod|API|JAR|Java|JSON|GUI|Iris)(?![\p{L}\p{N}_])")]
    private static partial Regex TermRegex();

    /// <summary>The leading "#"s of a heading, which are kept out of the request.</summary>
    [GeneratedRegex(@"(?m)^[ \t]*#{1,6}(?=\s)")]
    private static partial Regex HeadingRegex();

    /// <summary>The text of a heading, without its "#"s (the lookbehind does not consume them).</summary>
    [GeneratedRegex(@"(?m)(?<=^[ \t]*#{1,6}[ \t])[^\s#]+(?:[ \t]+[^\s#]+)*")]
    private static partial Regex HeadingWordRegex();

    /// <summary>
    /// A link whose label is gone: <c>[](https://...)</c>. An image with an empty alt text
    /// (<c>![](https://...)</c>) is valid Markdown and is produced by the Modrinth HTML conversion,
    /// so it must not be treated as a broken label.
    /// </summary>
    [GeneratedRegex(@"(?<!!)\[\s*\]\(")]
    private static partial Regex EmptyLabelRegex();

    /// <summary>An image whose target cannot be a real image (the translation broke the URL).</summary>
    [GeneratedRegex(@"!\[[^\]\n]*\]\((?!https?://|avares://|file://)[^)\n]*\)")]
    private static partial Regex BrokenImageRegex();

    /// <summary>
    /// A placeholder as it comes back: the translator may put spaces inside the brackets or turn the kind name
    /// into another script ("[[ТЕРМ_3]]", "[[ ТЕРМ _ 3 ]]"), but the number survives.
    /// </summary>
    /// <summary>
    /// The separator between the kind and the number is optional: the translator sometimes returns
    /// <c>[[LINK1]]</c> instead of <c>[[LINK_1]]</c>, and that placeholder still has to be restored.
    /// </summary>
    [GeneratedRegex(@"\[\[\s*(?<kind>[A-Za-zА-Яа-яЁё_-]+?)\s*_?\s*(?<n>\d+)\s*\]\]")]
    private static partial Regex PlaceholderRegex();
}
