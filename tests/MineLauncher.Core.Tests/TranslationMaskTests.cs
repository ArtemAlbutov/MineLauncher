using MineLauncher.Core.Modrinth;
using Xunit;

namespace MineLauncher.Core.Tests;

/// <summary>
/// The "disguise" pass: what the translator gets must hold no term, path or link, and what comes back must
/// rebuild the very same Markdown. That is the acceptance criteria of the description translation, checked
/// without a network call.
/// </summary>
public sealed class TranslationMaskTests
{
    [Fact]
    public void RoundTripsAWholeModPage()
    {
        const string markdown = "# Feature\n\nA **Fabric** mod for Minecraft 1.21.\n\n- Works with NeoForge\n- Needs the Fabric API\n\n" +
            "| Loader | Version |\n|---|---|\n| Fabric | 1.21 |\n\n" +
            "```bash\nBootstrap/build/libs/mymod-1.0.jar\n```\n\n" +
            "Use `java -jar mod.jar` and see [the docs](https://example.com/docs).\n\n![](https://cdn.modrinth.com/a.png)";

        var mask = TranslationMask.Create(markdown);

        Assert.Equal(markdown, mask.Restore(mask.Masked));
    }

    [Fact]
    public void CodeFenceKeepsItsBackticksAndItsBody()
    {
        const string markdown = "Intro.\n\n```java\nint x = 1;\n```\n\nOutro.";

        var mask = TranslationMask.Create(markdown);

        Assert.DoesNotContain("int x = 1;", mask.Masked);
        Assert.Equal(markdown, mask.Restore(mask.Masked));
    }

    [Theory]
    [InlineData("Fabric")]
    [InlineData("Forge")]
    [InlineData("NeoForge")]
    [InlineData("Quilt")]
    [InlineData("Minecraft")]
    [InlineData("OptiFine")]
    [InlineData("Sodium")]
    [InlineData("Iris")]
    [InlineData("Loader")]
    [InlineData("GUI")]
    [InlineData("Mojang")]
    [InlineData("Modrinth")]
    [InlineData("MCCustomSkinLoader")]
    [InlineData("ModLauncher")]
    [InlineData("Runtime")]
    [InlineData("API")]
    [InlineData("JAR")]
    [InlineData("Java")]
    [InlineData("JSON")]
    [InlineData("Mod")]
    public void TechnicalTermsAreMasked(string term)
    {
        var mask = TranslationMask.Create($"This mod runs on {term}.");

        Assert.DoesNotContain(term, mask.Masked, StringComparison.Ordinal);
        Assert.Contains("[[TERM_", mask.Masked);
    }

    [Fact]
    public void TermsAreMatchedOnWordBoundaries()
    {
        var mask = TranslationMask.Create("Modpack authors publish mods; a Jar file is not a JAR.");

        Assert.Contains("Modpack", mask.Masked);
        Assert.Contains("mods", mask.Masked);
        Assert.Contains("Jar", mask.Masked);
        Assert.Contains("[[TERM_", mask.Masked);
    }

    [Fact]
    public void LongestTermWins()
    {
        var mask = TranslationMask.Create("NeoForge and Forge");

        Assert.DoesNotContain("NeoForge", mask.Masked);
        Assert.DoesNotContain("Forge", mask.Masked);
    }

    [Fact]
    public void PathsAndLinksAreNotTranslated()
    {
        var mask = TranslationMask.Create("Download `Bootstrap/build/libs/mymod.jar` or [this](https://example.com/Fabric/x).");

        Assert.DoesNotContain("Bootstrap/build", mask.Masked);
        Assert.DoesNotContain("https://", mask.Masked);
        Assert.Contains("[[CODE_", mask.Masked);
        Assert.Contains("[[LINK_", mask.Masked);
    }

    [Fact]
    public void ShortHeadingIsMaskedWhole()
    {
        var mask = TranslationMask.Create("## Feature");

        Assert.Equal("[[HEAD_1]] Feature", mask.Masked);
    }

    [Fact]
    public void HeadingIsChunkedAlone()
    {
        var mask = TranslationMask.Create("# Features\n\nSome text");

        Assert.Equal(["[[HEAD_1]] Features", "Some text"], mask.Chunks(1_500));
    }

    [Fact]
    public void TableAndFenceAreBlocksOfTheirOwn()
    {
        var mask = TranslationMask.Create("Before.\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n```sh\nls\n```\n\nAfter.");

        var chunks = mask.Chunks(1_500);

        Assert.Contains(chunks, chunk => chunk.Contains("[[TABLE_", StringComparison.Ordinal));
        Assert.Contains("Before.", chunks);
        Assert.Contains("After.", chunks);
    }

    [Fact]
    public void HeadingIsTranslatedAndRestored()
    {
        const string markdown = "# Feature\n\nRuns on Fabric, see [docs](https://example.com).";
        var mask = TranslationMask.Create(markdown);

        // Google keeps "Feature" as is and returns the placeholder alone ("[[HEADWORD_1]]"), so the test
        // writes that answer.
        var translated = mask.Restore(mask.Masked
            .Replace("[[HEAD_1]]", "#")
            .Replace("Feature", "Особенности")
            .Replace("Runs on", "Работает на"));

        Assert.Contains("# Особенности", translated);
        Assert.Contains("Fabric", translated);
        Assert.Contains("[docs](https://example.com)", translated);
    }

    [Fact]
    public void PlaceholdersSurviveSpacesAndTranslatedKindNames()
    {
        var mask = TranslationMask.Create("Runs on Fabric");
        var term = mask.Masked[mask.Masked.IndexOf("[[TERM_", StringComparison.Ordinal)..];

        var number = term[(term.IndexOf('_') + 1)..^2];
        var translated = mask.Restore(mask.Masked.Replace(term, "[[ ТЕРМ_" + number + " ]]").Replace("Runs on", "Работает на"));

        Assert.Equal("Работает на Fabric", translated);
    }

    [Fact]
    public void PlaceholderWithoutSeparatorIsRestored()
    {
        // Google sometimes drops the underscore: "[[TERM1]]" is still the same placeholder.
        var mask = TranslationMask.Create("Runs on Fabric");

        var translated = mask.Restore(mask.Masked.Replace("[[TERM_1]]", "[[TERM1]]"));

        Assert.Equal("Runs on Fabric", translated);
    }

    [Fact]
    public void LostNumberIsRestoredByKind()
    {
        var mask = TranslationMask.Create("Runs on Fabric.\n\nNeeds Fabric.");

        var translated = mask.Restore(mask.Masked.Replace("[[TERM_2]]", "[[TERM_7]]"));

        Assert.Equal("Runs on Fabric.\n\nNeeds Fabric.", translated);
    }

    [Fact]
    public void FailedChunkWhichIsKeptMaskedStillGivesTheOriginal()
    {
        const string markdown = "## Install";

        var mask = TranslationMask.Create(markdown);

        // A chunk the service refused is appended as is: restoring it gives back the source line.
        Assert.Equal(markdown, mask.Restore(mask.Chunks(1_500).Last()));
    }

    [Fact]
    public void UnclosedPlaceholder_DoesNotHangTheSplitter()
    {
        // A malformed body can hold "[[" without its closer. HardSplit must still advance instead of
        // producing an empty part and looping forever.
        var chunks = TranslationMask.Create("[[unclosed " + new string('a', 3000)).Chunks(100).ToList();

        Assert.NotEmpty(chunks);
        Assert.All(chunks, chunk => Assert.False(string.IsNullOrWhiteSpace(chunk)));
    }

    [Theory]
    [InlineData("[![Discord](https://img.shields.io/discord/1.svg)](https://discord.gg/abc)")]
    [InlineData("[![GitHub](https://img.shields.io/github/stars/x.svg)](https://github.com/x/y)")]
    public void ImageLinksAreMaskedWhole(string badge)
    {
        var mask = TranslationMask.Create($"Join us!\n\n{badge}\n");

        // No half of a badge may reach the translator: a lost label would come back as a bare "[](https://...)".
        Assert.DoesNotContain("discord.gg", mask.Masked, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("github.com", mask.Masked, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("shields.io", mask.Masked);
        Assert.Contains("[[IMG_", mask.Masked);
        Assert.Equal($"Join us!\n\n{badge}", mask.Restore(mask.Masked));
    }

    [Fact]
    public void NestedLinkInLabelIsMaskedWhole()
    {
        const string markdown = "See [the [icon] page](https://example.com/x) for details.";

        var mask = TranslationMask.Create(markdown);

        Assert.DoesNotContain("example.com", mask.Masked);
        Assert.Equal(markdown, mask.Restore(mask.Masked));
    }

    [Theory]
    [InlineData("Works on Fabric.", true)]
    [InlineData("Работает на Fabric.\n\n![icon](https://cdn.modrinth.com/a.png)", true)]
    // An empty alt text is valid: Modrinth HTML (<img src="...">) is converted to exactly this.
    [InlineData("Текст\n\n![](https://cdn.modrinth.com/a.png)", true)]
    [InlineData("Join [](https://discord.gg/x)", false)]
    [InlineData("Join [](https://discord.gg/x) and [](https://github.com/y).", false)]
    [InlineData("Banner:\n\n![shot](broken-link)", false)]
    [InlineData("```sh\nls\n", false)]
    public void MarkupIntegrityCheckRejectsBrokenBodies(string body, bool expected)
        => Assert.Equal(expected, TranslationMask.KeepsMarkup(body));

    [Theory]
    [InlineData("https://modrinth.com/mod/sodium", "sodium")]
    [InlineData("https://modrinth.com/mod/fabric-api/version/1.2.3", "fabric-api")]
    [InlineData("https://modrinth.com/project/sodium?tab=description", "sodium")]
    [InlineData("https://www.modrinth.com/mod/sodium", "sodium")]
    public void ModrinthProjectLinksAreRecognised(string url, string slug)
    {
        Assert.True(ModrinthProjectLink.TryParse(url, out var parsed));
        Assert.Equal(slug, parsed);
    }

    [Theory]
    [InlineData("https://discord.gg/abc")]
    [InlineData("https://github.com/someone/project")]
    [InlineData("https://modrinth.com/modpack/foo")]
    [InlineData("https://example.com/mod/sodium")]
    [InlineData("not a link")]
    [InlineData("")]
    public void OtherLinksAreLeftToTheBrowser(string url)
        => Assert.False(ModrinthProjectLink.TryParse(url, out _));
}
