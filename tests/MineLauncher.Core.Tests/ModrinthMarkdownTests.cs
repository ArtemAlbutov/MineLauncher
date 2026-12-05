using MineLauncher.Core.Modrinth;
using Xunit;

namespace MineLauncher.Core.Tests;

public sealed class ModrinthMarkdownTests
{
    [Fact]
    public void RemovesCenteredParagraphTags()
    {
        var html = "<p align=\"center\">\n<img src=\"https://cdn.modrinth.com/a.png\">\n</p>\nSome text";

        var result = ModrinthMarkdown.SanitizeHtml(html);

        Assert.DoesNotContain("<p", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</p>", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("align=", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("![](https://cdn.modrinth.com/a.png)", result);
        Assert.Contains("Some text", result);
    }

    [Fact]
    public void ConvertsLinksAndEmphasis()
    {
        var html = "Read the <a href=\"https://example.com/docs\">docs</a> and <b>mind</b> the <i>notes</i>";

        var result = ModrinthMarkdown.SanitizeHtml(html);

        Assert.Contains("[docs](https://example.com/docs)", result);
        Assert.Contains("**mind**", result);
        Assert.Contains("*notes*", result);
    }

    [Fact]
    public void ConvertsLineBreaksAndHeadings()
    {
        var result = ModrinthMarkdown.SanitizeHtml("first<br>second<br/>third\n<h2>Title</h2>body");

        Assert.Contains("first\nsecond\nthird", result);
        Assert.Contains("## Title", result);
        Assert.DoesNotContain("<br", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<h2", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void KeepsMarkdownIntact()
    {
        const string markdown = "# Sodium\n\n**Fast** rendering, see [docs](https://example.com).\n\n- item";

        Assert.Equal(markdown, ModrinthMarkdown.SanitizeHtml(markdown).Replace("\n\n- item", "\n\n- item"));
    }

    [Theory]
    [InlineData("[x](javascript:alert(1))")]
    [InlineData("[x](java&#x73;cript:alert(1))")]
    [InlineData("[x](java&#115;cript:alert(1))")]
    [InlineData("[x](java\tscript:alert(1))")]
    [InlineData("[x](data:text/html;base64,PHNjcmlwdD4=)")]
    [InlineData("[x](file:///C:/Windows/System32/calc.exe)")]
    [InlineData("[x](C:\\Windows\\notepad.exe)")]
    public void NeutralizesExecutableAndLocalTargets(string markdown)
    {
        var result = ModrinthMarkdown.SanitizeHtml(markdown);

        Assert.DoesNotContain("javascript", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:text", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("file:", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("C:\\Windows", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("](#)", result);
    }

    [Theory]
    [InlineData("[docs](https://example.com/docs)")]
    [InlineData("[mail](mailto:user@example.com)")]
    [InlineData("[relative](/docs/page)")]
    [InlineData("![icon](https://cdn.modrinth.com/a.png)")]
    public void KeepsSafeTargets(string markdown)
    {
        Assert.Equal(markdown, ModrinthMarkdown.SanitizeHtml(markdown));
    }

    [Fact]
    public void EmptyBodyGivesFriendlyPlaceholder()
    {
        Assert.Equal("У мода нет описания.", ModrinthMarkdown.Prepare(null));
        Assert.Equal("У мода нет описания.", ModrinthMarkdown.Prepare("   "));
    }

    [Fact]
    public void TruncatesHugeBodies()
    {
        var huge = new string('a', ModrinthMarkdown.MaxChars + 1000);

        var result = ModrinthMarkdown.Prepare(huge);

        Assert.EndsWith("…описание сокращено", result);
        Assert.True(result.Length < huge.Length);
    }
}


