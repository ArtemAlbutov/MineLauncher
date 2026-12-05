using MineLauncher.Core.Appearance;
using MineLauncher.Core.Settings;
using Xunit;

namespace MineLauncher.Core.Tests;

public sealed class RgbColorTests
{
    [Theory]
    [InlineData("#7DDC92", 0x7D, 0xDC, 0x92)]
    [InlineData("7ddc92", 0x7D, 0xDC, 0x92)]
    [InlineData("  #7DDC92  ", 0x7D, 0xDC, 0x92)]
    [InlineData("#7dC", 0x77, 0xDD, 0xCC)]
    public void TryParse_AcceptsHexForms(string text, int r, int g, int b)
    {
        Assert.True(RgbColor.TryParse(text, out var color));
        Assert.Equal(new RgbColor((byte)r, (byte)g, (byte)b), color);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("#12")]
    [InlineData("#12345")]
    [InlineData("#GGGGGG")]
    [InlineData("rebeccapurple")]
    public void TryParse_RejectsEverythingElse(string? text)
        => Assert.False(RgbColor.TryParse(text, out _));

    [Fact]
    public void ToHex_IsUppercaseSixDigit()
    {
        Assert.Equal("#7DDC92", new RgbColor(0x7D, 0xDC, 0x92).ToHex());
        Assert.Equal("#000000", RgbColor.Black.ToHex());
    }

    [Fact]
    public void Mix_BlendsTowardsTheOtherColour()
    {
        Assert.Equal(RgbColor.Black, RgbColor.Black.Mix(RgbColor.White, 0));
        Assert.Equal(RgbColor.White, RgbColor.Black.Mix(RgbColor.White, 1));
        Assert.Equal(new RgbColor(128, 128, 128), RgbColor.Black.Mix(RgbColor.White, 0.5));
    }

    [Fact]
    public void Luminance_RatesLightAndDarkAccentsDifferently()
    {
        Assert.True(new RgbColor(0x7D, 0xDC, 0x92).RelativeLuminance > 0.4);
        Assert.True(new RgbColor(0x20, 0x1A, 0x4A).RelativeLuminance < 0.1);
    }

    [Fact]
    public void WithLightness_KeepsTheHueAndMovesOnlyTheTone()
    {
        var seed = new RgbColor(0x67, 0x50, 0xA4);
        var light = seed.WithLightness(0.80);

        Assert.Equal(seed.ToHsl().Hue, light.ToHsl().Hue, 2);
        Assert.True(light.ToHsl().Lightness > 0.75);
        Assert.True(light.RelativeLuminance > seed.RelativeLuminance);

        var deep = seed.WithLightness(0.18);
        Assert.True(deep.ToHsl().Lightness < 0.25);
    }

    [Fact]
    public void FromHsl_RoundTripsThroughToHsl()
    {
        var color = RgbColor.FromHsl(0.33, 0.6, 0.5);
        var (hue, saturation, lightness) = color.ToHsl();

        Assert.Equal(0.33, hue, 2);
        Assert.Equal(0.6, saturation, 2);
        Assert.Equal(0.5, lightness, 2);
    }
}

/// <summary>
/// The palette is generated in HCT, so these tests check the Material 3 promises rather than exact hex values:
/// an accessible contrast, tinted neutrals, and a dark scheme that is not pure black.
/// </summary>
public sealed class ThemePaletteTests
{
    private static readonly RgbColor Seed = new(0x67, 0x50, 0xA4);

    private static RgbColor Token(IReadOnlyDictionary<string, string> tokens, string key)
    {
        Assert.True(RgbColor.TryParse(tokens[key], out var color), $"{key} is not a colour: {tokens[key]}");
        return color;
    }

    /// <summary>WCAG 2 contrast ratio between two opaque colours.</summary>
    private static double Contrast(RgbColor a, RgbColor b)
    {
        var la = a.RelativeLuminance;
        var lb = b.RelativeLuminance;
        var (lighter, darker) = la > lb ? (la, lb) : (lb, la);
        return (lighter + 0.05) / (darker + 0.05);
    }

    [Theory]
    [InlineData(LauncherTheme.Light)]
    [InlineData(LauncherTheme.Dark)]
    public void TextOnSurface_MeetsWcagAa(LauncherTheme theme)
    {
        var tokens = ThemePalette.Build(Seed, theme);

        Assert.True(Contrast(Token(tokens, "TextPrimaryBrush"), Token(tokens, "SurfaceBrush")) >= 4.5);
        Assert.True(Contrast(Token(tokens, "TextSecondaryBrush"), Token(tokens, "SurfaceBrush")) >= 4.5);
        Assert.True(Contrast(Token(tokens, "TextPrimaryBrush"), Token(tokens, "AppBackgroundBrush")) >= 4.5);
    }

    [Theory]
    [InlineData(LauncherTheme.Light)]
    [InlineData(LauncherTheme.Dark)]
    public void TextOnAccent_MeetsWcagAa(LauncherTheme theme)
    {
        var tokens = ThemePalette.Build(Seed, theme);
        Assert.True(Contrast(Token(tokens, "TextOnAccentBrush"), Token(tokens, "AccentBrush")) >= 4.5);
    }

    [Fact]
    public void DarkSurface_IsTintedAndNotPureBlack()
    {
        var tokens = ThemePalette.Build(Seed, theme: LauncherTheme.Dark);
        var surface = Token(tokens, "AppBackgroundBrush");

        Assert.True(surface.RelativeLuminance < 0.05);
        Assert.True(surface.R + surface.G + surface.B > 0);
        // Neutrals carry a little of the seed hue: Material 3 never uses a pure grey.
        Assert.True(surface.R != surface.B || surface.G != surface.B);
    }

    [Fact]
    public void LightSurface_IsNotPureWhiteAndDiffersFromTheDarkOne()
    {
        var light = Token(ThemePalette.Build(Seed, LauncherTheme.Light), "AppBackgroundBrush");
        var dark = Token(ThemePalette.Build(Seed, LauncherTheme.Dark), "AppBackgroundBrush");

        Assert.True(light.RelativeLuminance > 0.85);
        Assert.True(light.RelativeLuminance > dark.RelativeLuminance);
    }

    [Fact]
    public void Primary_KeepsTheSeedHue()
    {
        var primary = Token(ThemePalette.Build(Seed, LauncherTheme.Dark), "AccentBrush");
        Assert.InRange(primary.ToHsl().Hue, 0.66, 0.75);
    }

    [Fact]
    public void TonalPill_HasReadableTextInBothSchemes()
    {
        foreach (var theme in new[] { LauncherTheme.Light, LauncherTheme.Dark })
        {
            var tokens = ThemePalette.Build(Seed, theme);
            var container = Token(tokens, "NavActiveBrush");
            var text = Token(tokens, "NavActiveTextBrush");
            Assert.True(Contrast(text, container) >= 4.5);
        }
    }

    [Fact]
    public void EveryTokenIsAColourOrAShadow()
    {
        var tokens = ThemePalette.Build(Seed, LauncherTheme.Dark);

        foreach (var (key, value) in tokens)
        {
            if (key.StartsWith("Shadow", StringComparison.Ordinal))
            {
                Assert.StartsWith("0 ", value);
                continue;
            }

            if (key.StartsWith("Overlay", StringComparison.Ordinal) ||
                key is "AccentSoftBrush" or "AccentRingBrush" or "BadgeAccentBorderBrush"
                    or "ErrorSoftBrush" or "WarningSoftBrush" or "InfoSoftBrush")
            {
                Assert.Matches("^#[0-9A-F]{8}$", value);
                continue;
            }

            Assert.Matches("^#[0-9A-F]{6}$", value);
        }
    }

    [Fact]
    public void Build_IsDeterministicAndDependsOnTheSeed()
    {
        Assert.Equal(
            ThemePalette.Build(Seed, LauncherTheme.Dark),
            ThemePalette.Build(Seed, LauncherTheme.Dark));

        var other = ThemePalette.Build(new RgbColor(0xE0, 0x5A, 0x47), LauncherTheme.Dark);
        Assert.NotEqual(ThemePalette.Build(Seed, LauncherTheme.Dark)["AccentBrush"], other["AccentBrush"]);
    }
}
public sealed class ThemeSettingsTests
{
    [Fact]
    public void Normalize_FallsBackToTheDefaultAccent_WhenTheStoredValueIsUnreadable()
    {
        var settings = new LauncherSettings { AccentColor = "не цвет" }.Normalize();
        Assert.Equal(ThemePalette.DefaultAccentHex, settings.AccentColor);
    }

    [Fact]
    public void Normalize_CanonicalisesHex()
    {
        Assert.Equal("#FF0000", new LauncherSettings { AccentColor = "f00" }.Normalize().AccentColor);
        Assert.Equal("#0A0B0C", new LauncherSettings { AccentColor = "#0a0b0c" }.Normalize().AccentColor);
    }

    [Fact]
    public void Defaults_AreDarkWithTheLauncherGreen()
    {
        var settings = LauncherSettings.Default;
        Assert.Equal(LauncherTheme.Dark, settings.Theme);
        Assert.Equal(ThemePalette.DefaultAccentHex, settings.AccentColor);
    }

    [Fact]
    public async Task Store_RoundTripsThemeAndAccent()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"ml-theme-{Guid.NewGuid():N}");
        var path = Path.Combine(folder, "launcher.json");
        try
        {
            Directory.CreateDirectory(folder);
            var store = new SettingsStore(path);
            await store.SaveAsync(store.Current with
            {
                Theme = LauncherTheme.Light,
                AccentColor = "#4C6FFF"
            });

            var json = await File.ReadAllTextAsync(path);
            Assert.Contains("\"theme\": \"light\"", json, StringComparison.Ordinal);
            Assert.Contains("\"accentColor\": \"#4C6FFF\"", json, StringComparison.Ordinal);

            var reloaded = new SettingsStore(path).Current;
            Assert.Equal(LauncherTheme.Light, reloaded.Theme);
            Assert.Equal("#4C6FFF", reloaded.AccentColor);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Store_ReadsANumericThemeAndAForeignSectionSurvivesTheSave()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"ml-theme-{Guid.NewGuid():N}");
        var path = Path.Combine(folder, "launcher.json");
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(path, """
                {
                  "theme": 1,
                  "accentColor": "#123456",
                  "ely": { "clientId": "abc" }
                }
                """);

            var store = new SettingsStore(path);
            Assert.Equal(LauncherTheme.Light, store.Current.Theme);
            Assert.Equal("#123456", store.Current.AccentColor);

            await store.SaveAsync(store.Current with { AccentColor = "#654321" });

            var json = await File.ReadAllTextAsync(path);
            Assert.Contains("\"theme\": \"light\"", json, StringComparison.Ordinal);
            Assert.Contains("\"clientId\": \"abc\"", json, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
