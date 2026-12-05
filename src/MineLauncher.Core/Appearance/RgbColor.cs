namespace MineLauncher.Core.Appearance;

/// <summary>
/// One 8-bit sRGB colour. The launcher stores the accent as a <c>#RRGGBB</c> string and derives every other
/// accent shade from it, so the palette code needs no UI framework and stays unit-testable.
/// </summary>
public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static RgbColor White { get; } = new(255, 255, 255);

    public static RgbColor Black { get; } = new(0, 0, 0);

    /// <summary>
    /// Reads <c>#RRGGBB</c>, <c>RRGGBB</c> or the short <c>#RGB</c> form (the leading # is optional).
    /// Anything else is rejected instead of silently falling back to black.
    /// </summary>
    public static bool TryParse(string? text, out RgbColor color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var value = text.Trim();
        if (value.StartsWith('#'))
            value = value[1..];

        // #abc is a shorthand for #aabbcc.
        if (value.Length == 3)
            value = string.Concat(value[0], value[0], value[1], value[1], value[2], value[2]);

        if (value.Length != 6)
            return false;

        if (!byte.TryParse(value[..2], System.Globalization.NumberStyles.HexNumber, null, out var r) ||
            !byte.TryParse(value[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) ||
            !byte.TryParse(value[4..], System.Globalization.NumberStyles.HexNumber, null, out var b))
            return false;

        color = new RgbColor(r, g, b);
        return true;
    }

    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";

    /// <summary>WCAG relative luminance (0 = black, 1 = white); decides black or white text on a fill.</summary>
    public double RelativeLuminance
    {
        get
        {
            static double Channel(byte value)
            {
                var channel = value / 255.0;
                return channel <= 0.03928 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
            }

            return (0.2126 * Channel(R)) + (0.7152 * Channel(G)) + (0.0722 * Channel(B));
        }
    }

    /// <summary>Linear blend: <paramref name="amount"/> 0 keeps this colour, 1 returns <paramref name="other"/>.</summary>
    public RgbColor Mix(RgbColor other, double amount)
    {
        var t = Math.Clamp(amount, 0, 1);

        static byte Blend(byte from, byte to, double weight) =>
            (byte)Math.Round(from + ((to - from) * weight), MidpointRounding.AwayFromZero);

        return new RgbColor(Blend(R, other.R, t), Blend(G, other.G, t), Blend(B, other.B, t));
    }

    public RgbColor Lighten(double amount) => Mix(White, amount);

    public RgbColor Darken(double amount) => Mix(Black, amount);

    /// <summary>
    /// Same hue and saturation, different lightness — the Material 3 tone system. A seed colour becomes the
    /// light "primary" of a dark scheme and the deep "primary" of a light one without changing its identity.
    /// </summary>
    public RgbColor WithLightness(double lightness)
    {
        var (hue, saturation, _) = ToHsl();
        return FromHsl(hue, saturation, Math.Clamp(lightness, 0, 1));
    }

    public (double Hue, double Saturation, double Lightness) ToHsl()
    {
        var r = R / 255.0;
        var g = G / 255.0;
        var b = B / 255.0;

        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var lightness = (max + min) / 2;

        if (delta < 1e-6)
            return (0, 0, lightness);

        var saturation = lightness > 0.5 ? delta / (2 - max - min) : delta / (max + min);

        double hue;
        if (max == r)
            hue = ((g - b) / delta + (g < b ? 6 : 0)) / 6;
        else if (max == g)
            hue = (((b - r) / delta) + 2) / 6;
        else
            hue = (((r - g) / delta) + 4) / 6;

        return (hue, saturation, lightness);
    }

    public static RgbColor FromHsl(double hue, double saturation, double lightness)
    {
        if (saturation <= 0)
        {
            var gray = (byte)Math.Round(lightness * 255, MidpointRounding.AwayFromZero);
            return new RgbColor(gray, gray, gray);
        }

        var q = lightness < 0.5
            ? lightness * (1 + saturation)
            : lightness + saturation - (lightness * saturation);
        var p = (2 * lightness) - q;

        static byte Channel(double p, double q, double t)
        {
            if (t < 0)
                t += 1;
            if (t > 1)
                t -= 1;

            double value;
            if (t < 1.0 / 6)
                value = p + ((q - p) * 6 * t);
            else if (t < 1.0 / 2)
                value = q;
            else if (t < 2.0 / 3)
                value = p + ((q - p) * ((2.0 / 3) - t) * 6);
            else
                value = p;

            return (byte)Math.Round(Math.Clamp(value, 0, 1) * 255, MidpointRounding.AwayFromZero);
        }

        return new RgbColor(
            Channel(p, q, hue + (1.0 / 3)),
            Channel(p, q, hue),
            Channel(p, q, hue - (1.0 / 3)));
    }
}
