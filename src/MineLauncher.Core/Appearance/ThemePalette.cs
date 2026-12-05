namespace MineLauncher.Core.Appearance;

using MaterialColorUtilities;
using MaterialColorUtilities.Palettes;

/// <summary>
/// Turns one seed colour into every colour token the UI needs, using the Material 3 tone system (HCT): the
/// palette is generated algorithmically instead of being picked by hand, so any seed — including a custom
/// hex typed by the user — yields a harmonious light and dark scheme with predictable contrast.
/// <para>
/// Roles follow the Material 3 spec: primary/secondary/tertiary keep the seed's hue at fixed chroma,
/// neutrals are the same hue at chroma ~6 (never pure grey), and text tones stay at least 40 tone points
/// away from the surface they sit on (WCAG AA).
/// </para>
/// </summary>
public static class ThemePalette
{
    public const string DefaultAccentHex = "#6750A4";

    public static RgbColor DefaultAccent { get; } = new(0x67, 0x50, 0xA4);

    public static IReadOnlyDictionary<string, string> Build(RgbColor seed, LauncherTheme theme)
    {
        var dark = theme == LauncherTheme.Dark;
        var palette = CorePalette.Of(ToArgb(seed));

        // Tones are from the Material 3 colour roles table.
        var primary = Tone(palette.Primary, dark ? 80 : 40);
        var primaryHover = Tone(palette.Primary, dark ? 85 : 35);
        var primaryPressed = Tone(palette.Primary, dark ? 90 : 30);
        var onPrimary = Tone(palette.Primary, dark ? 20 : 100);
        var primaryContainer = Tone(palette.Primary, dark ? 30 : 90);

        var secondaryContainer = Tone(palette.Secondary, dark ? 30 : 90);
        var onSecondaryContainer = Tone(palette.Secondary, dark ? 90 : 10);
        var tertiary = Tone(palette.Tertiary, dark ? 80 : 40);

        var surface = Tone(palette.Neutral, dark ? 6 : 98);
        var surfaceLowest = Tone(palette.Neutral, dark ? 4 : 100);
        var surfaceLow = Tone(palette.Neutral, dark ? 10 : 96);
        var surfaceContainer = Tone(palette.Neutral, dark ? 12 : 94);
        var surfaceHigh = Tone(palette.Neutral, dark ? 17 : 92);
        var surfaceHighest = Tone(palette.Neutral, dark ? 22 : 90);
        var surfaceBright = Tone(palette.Neutral, dark ? 24 : 98);
        var surfaceDim = Tone(palette.Neutral, dark ? 6 : 87);

        var onSurface = Tone(palette.Neutral, dark ? 90 : 10);
        var onSurfaceVariant = Tone(palette.NeutralVariant, dark ? 80 : 30);
        var textTertiary = Tone(palette.NeutralVariant, dark ? 70 : 42);
        var textMuted = Tone(palette.NeutralVariant, dark ? 62 : 52);
        var outline = Tone(palette.NeutralVariant, dark ? 60 : 50);
        var outlineVariant = Tone(palette.NeutralVariant, dark ? 30 : 80);

        var error = Tone(palette.Error, dark ? 80 : 40);
        var errorContainer = Tone(palette.Error, dark ? 30 : 90);
        var warning = HctTone(70, 70, dark ? 82 : 38);
        var success = HctTone(150, 32, dark ? 80 : 34);
        var info = HctTone(250, 45, dark ? 82 : 40);

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Canvas and neutral containers: tinted with the seed hue, never pure grey or pure black.
            ["WindowBackgroundBrush"] = surface,
            ["WindowBackgroundEndBrush"] = surfaceDim,
            ["AppBackgroundBrush"] = surface,
            ["SidebarBrush"] = surfaceLow,
            ["TopBarBrush"] = surfaceLow,
            ["StatusBarBrush"] = surfaceLow,
            ["ConsoleBackgroundBrush"] = surfaceLowest,
            ["SurfaceBrush"] = surfaceContainer,
            ["SurfaceAltBrush"] = surfaceHigh,
            ["SurfaceRaisedBrush"] = surfaceHighest,

            ["SurfaceHoverBrush"] = dark
                ? Tone(palette.Neutral, 24)
                : Tone(palette.Neutral, 88),
            ["SurfacePressedBrush"] = dark
                ? Tone(palette.Neutral, 27)
                : Tone(palette.Neutral, 86),
            ["SurfaceSunkenBrush"] = surfaceLow,
            ["SurfaceInsetBrush"] = surfaceLow,
            ["HeroBackgroundStartBrush"] = surfaceHigh,
            ["HeroBackgroundMidBrush"] = surfaceContainer,
            ["HeroBackgroundEndBrush"] = surface,

            // Text and lines.
            ["TextPrimaryBrush"] = onSurface,
            ["TextSecondaryBrush"] = onSurfaceVariant,
            ["TextTertiaryBrush"] = textTertiary,
            ["TextMutedBrush"] = textMuted,
            ["BorderBrush"] = outlineVariant,
            ["BorderStrongBrush"] = outline,
            ["BorderSubtleBrush"] = surfaceHighest,

            // Accent roles.
            ["AccentBrush"] = primary,
            // Deep end of the app-icon gradient: the mark keeps the depth of the artwork it replaced.
            ["AccentDeepBrush"] = Tone(palette.Primary, dark ? 55 : 35),
            ["AccentHoverBrush"] = primaryHover,
            ["AccentPressedBrush"] = primaryPressed,
            ["AccentSoftBrush"] = WithAlpha(primary, dark ? 0x2E : 0x1F),
            ["AccentSubtleBrush"] = primaryContainer,
            ["AccentRingBrush"] = WithAlpha(primary, dark ? 0x38 : 0x2A),
            ["TextOnAccentBrush"] = onPrimary,
            ["NavActiveBrush"] = secondaryContainer,
            ["NavActiveBorderBrush"] = secondaryContainer,
            ["NavActiveTextBrush"] = onSecondaryContainer,
            ["NavAccentBarBrush"] = primary,
            ["HeroBorderBrush"] = outlineVariant,
            ["BadgeAccentBorderBrush"] = WithAlpha(primary, 0x59),

            // Accent art on the launch hero.

            // States.
            ["ErrorBrush"] = error,
            ["ErrorSoftBrush"] = WithAlpha(errorContainer, dark ? 0x4D : 0x33),
            ["WarningBrush"] = warning,
            ["WarningSoftBrush"] = WithAlpha(warning, dark ? 0x33 : 0x26),
            ["SuccessBrush"] = success,
            ["InfoBrush"] = info,
            ["InfoSoftBrush"] = WithAlpha(info, dark ? 0x33 : 0x26),
            ["DisabledBrush"] = outline,
            ["FocusRingBrush"] = primary,
            ["OverlayBrush"] = dark ? "#B3000000" : "#66000000",

            // Fluent controls read plain Colors for their system accent.
            ["SystemAccentColor"] = primary,
            ["SystemAccentColorLight1"] = primaryHover,
            ["SystemAccentColorLight2"] = Tone(palette.Primary, dark ? 90 : 50),
            ["SystemAccentColorLight3"] = Tone(palette.Primary, dark ? 95 : 60),
            ["SystemAccentColorDark1"] = primaryPressed,
            ["SystemAccentColorDark2"] = Tone(palette.Primary, dark ? 70 : 30),
            ["SystemAccentColorDark3"] = Tone(palette.Primary, dark ? 60 : 25),

            ["ShadowAccent"] = $"0 8 24 0 {WithAlpha(primary, dark ? 0x2E : 0x1F)}",
            ["ShadowCard"] = dark ? "0 1 2 0 #26000000" : "0 1 3 0 #1A000000",
            ["ShadowCardHover"] = dark ? "0 12 32 0 #38000000" : "0 12 32 0 #26000000",
            ["ShadowModal"] = dark ? "0 28 80 0 #99000000" : "0 28 80 0 #66000000",
            ["ShadowDialog"] = dark ? "0 24 64 0 #59000000" : "0 24 64 0 #38000000"
        };
    }

    private static uint ToArgb(RgbColor color)
        => 0xFF000000u | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

    // The port exposes integer tones only; Material 3 roles are defined on whole tones anyway.
    private static string Tone(TonalPalette palette, int tone) => Hex(palette.Tone((uint)tone));

    private static string HctTone(double hue, double chroma, int tone)
        => Hex(TonalPalette.FromHueAndChroma(hue, chroma).Tone((uint)tone));

    private static string Hex(uint argb) => $"#{argb & 0xFFFFFF:X6}";

    private static string WithAlpha(string hex, int alpha)
        => $"#{alpha:X2}{hex.TrimStart('#')}";
}
