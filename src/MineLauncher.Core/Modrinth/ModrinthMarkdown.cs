using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MineLauncher.Core.Modrinth;

/// <summary>
/// Modrinth "body" fields are Markdown with embedded HTML (centered paragraphs, images, badges).
/// The Avalonia Markdown control renders Markdown only, so the HTML is converted here:
/// images and links become Markdown, wrappers and emphasis are rewritten, leftovers are stripped.
/// </summary>
public static partial class ModrinthMarkdown
{
    /// <summary>Modrinth bodies above this size are cut before rendering (large mods exceed 1 MB).</summary>
    public const int MaxChars = 400_000;

    public static string Prepare(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "У мода нет описания.";

        var text = body.Length <= MaxChars
            ? body
            : body[..MaxChars] + "\n\n…описание сокращено";

        return SanitizeHtml(text);
    }

    public static string SanitizeHtml(string markdown)
    {
        // <img src="..."> -> ![](...); Modrinth alt texts are messy, so they are dropped.
        var text = HtmlImageRegex().Replace(markdown, m => $"\n![]({m.Groups["src"].Value})\n");

        // <a href="x">label</a> -> [label](x), before the remaining tags are removed.
        text = HtmlLinkRegex().Replace(text, m => $"[{m.Groups["label"].Value.Trim()}]({m.Groups["href"].Value})");

        text = HtmlHeadingRegex().Replace(text, m =>
            "\n" + new string('#', int.Parse(m.Groups["level"].Value)) + " " + m.Groups["text"].Value.Trim() + "\n");

        text = BoldTagRegex().Replace(text, "**$1**");
        text = StrongTagRegex().Replace(text, "**$1**");
        text = ItalicTagRegex().Replace(text, "*$1*");

        // <hr> becomes a Markdown horizontal rule; dropping the tag alone leaves an empty bullet.
        text = HorizontalRuleRegex().Replace(text, "\n\n---\n\n");

        // Self-closing line breaks first: <br> must become a newline, not vanish.
        text = BreakTagRegex().Replace(text, "\n");

        // Wrapper/formatting tags: drop the tag, keep the inner text.
        text = WrapperTagRegex().Replace(text, string.Empty);

        // Leftover tags would render as literal text.
        text = AnyTagRegex().Replace(text, string.Empty);

        // A link or an image must never carry an executable scheme: the page hands a click to the shell.
        // The second pass normalizes HTML entities and control characters first: "java&#x73;cript:" or
        // "java\tscript:" is the same scheme for the renderer and must be caught as well.
        text = NeutralizeUnsafeTargets(text);
        text = UnsafeUrlRegex().Replace(text, "$1#");

        return ExtraNewLinesRegex().Replace(text, "\n\n").Trim();
    }

    [GeneratedRegex(@"<img\b[^>]*?\bsrc\s*=\s*[""'](?<src>[^""']+)[""'][^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlImageRegex();

    [GeneratedRegex(@"<a\b[^>]*?\bhref\s*=\s*[""'](?<href>[^""']+)[""'][^>]*>(?<label>.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlLinkRegex();

    [GeneratedRegex(@"<h(?<level>[1-6])\b[^>]*>(?<text>.*?)</h\k<level>\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlHeadingRegex();

    [GeneratedRegex(@"<b\b[^>]*>(.*?)</b\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BoldTagRegex();

    [GeneratedRegex(@"<strong\b[^>]*>(.*?)</strong\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex StrongTagRegex();

    [GeneratedRegex(@"<i\b[^>]*>(.*?)</i\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ItalicTagRegex();

    [GeneratedRegex(@"<hr\b[^>]*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakTagRegex();

    [GeneratedRegex(@"</?(p|div|center|span|section|details|summary|font|small|big)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex WrapperTagRegex();

    [GeneratedRegex(@"</?[a-zA-Z][^>]*>")]
    private static partial Regex AnyTagRegex();

    /// <summary>
    /// Replaces every Markdown link/image target whose scheme is not a plain web/mail scheme with "#".
    /// HTML entities and control characters are decoded/stripped before the scheme test, so obfuscated
    /// <c>java&amp;#x73;cript:</c>, <c>java\tscript:</c> and <c>data:</c> cannot reach the shell.
    /// </summary>
    internal static string NeutralizeUnsafeTargets(string markdown)
    {
        return MarkdownTargetRegex().Replace(markdown, match =>
        {
            var target = match.Groups["target"].Value;
            return IsSafeTarget(target)
                ? match.Value
                : match.Groups["open"].Value + "#" + match.Groups["close"].Value;
        });
    }

    private static bool IsSafeTarget(string rawTarget)
    {
        if (string.IsNullOrWhiteSpace(rawTarget))
            return true;

        // Decode twice: some sources are HTML-escaped twice before they reach the renderer.
        var decoded = WebUtility.HtmlDecode(WebUtility.HtmlDecode(rawTarget)).Trim();

        // Angle brackets are Markdown's "literal URL" syntax, not part of the scheme.
        if (decoded.Length >= 2 && decoded[0] == '<' && decoded[^1] == '>')
            decoded = decoded[1..^1].Trim();

        var normalized = new StringBuilder(decoded.Length);
        foreach (var c in decoded)
        {
            // Whitespace/control characters inside a scheme are ignored by browsers ("java\tscript:").
            // Angle brackets and quotes would only make the scheme test miss, so they are dropped as well.
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '\u200B' or '\u200C' or '\u200D' or '\uFEFF'
                or '<' or '>' or '"')
            {
                continue;
            }

            normalized.Append(c);
        }

        var value = normalized.ToString();
        if (value.Length == 0 || value[0] is '#' or '/' or '?' or '.')
            return true;

        var colon = value.IndexOf(':');
        if (colon < 0)
            return true;

        // A Windows drive letter ("C:...") is not a URI scheme; it is a local path and must not be opened.
        if (colon == 1 && char.IsAsciiLetter(value[0]))
            return false;

        var scheme = value[..colon];
        return scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
               || scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
               || scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A Markdown link/image target with an optional angle bracket and title. The whole inside of the
    /// parentheses is captured: a scheme with a tab or a space in it must reach <see cref="IsSafeTarget"/>,
    /// not make the regex skip the target.
    /// </summary>
    [GeneratedRegex(@"(?<open>!?\[[^\]\n]*\]\(\s*)(?<target>[^)\n]*)(?<close>\))")]
    private static partial Regex MarkdownTargetRegex();

    /// <summary>
    /// <c>](javascript:...)</c>, <c>](data:...)</c>, <c>](file:...)</c>: an executable or local target.
    /// Kept as a fast first pass; <see cref="NeutralizeUnsafeTargets"/> handles the obfuscated forms.
    /// The parentheses are kept and the target replaced with "#", so the Markdown stays parseable.
    /// </summary>
    [GeneratedRegex(@"(?i)(\]\(\s*)(?:javascript|vbscript|data|file):[^)\s]*")]
    private static partial Regex UnsafeUrlRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExtraNewLinesRegex();
}
