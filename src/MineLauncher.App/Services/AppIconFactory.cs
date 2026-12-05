using System.Runtime.InteropServices;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MineLauncher.Core.Appearance;

namespace MineLauncher.App.Services;

/// <summary>
/// Repaints the shipped launcher artwork in the accent the user picked. The drawing — gradient tile, shaded
/// cube — is kept as luminance and mapped onto a two-stop ramp of the accent, so the icon looks exactly like
/// <c>app.ico</c> in any colour. Near-white faces stay light, the tile takes the accent.
/// </summary>
public static class AppIconFactory
{
    /// <summary>Brightest and darkest stops of the ramp, relative to the accent.</summary>
    private const double LightStop = 0.86;
    private const double DarkStop = 0.18;

    /// <summary>The artwork is decoded into a writable surface once: recolouring then edits it in place.</summary>
    private static readonly Lazy<WriteableBitmap> Source = new(() =>
    {
        using var stream = AssetLoader.Open(new Uri("avares://MineLauncher/Resources/icon-app.png"));
        return WriteableBitmap.Decode(stream);
    });

    /// <summary>The original artwork; a fallback when recolouring is not possible yet.</summary>
    public static Bitmap Original => Source.Value;

    /// <summary>Same drawing, painted in <paramref name="accent"/>.</summary>
    public static Bitmap Recolor(Color accent)
    {
        using var original = AssetLoader.Open(new Uri("avares://MineLauncher/Resources/icon-app.png"));
        var target = WriteableBitmap.Decode(original);

        var seed = new RgbColor(accent.R, accent.G, accent.B);
        var light = seed.WithLightness(LightStop);
        var dark = seed.WithLightness(DarkStop);

        using (var frame = target.Lock())
        {
            var stride = frame.RowBytes;
            var length = stride * frame.Size.Height;
            var buffer = new byte[length];
            Marshal.Copy(frame.Address, buffer, 0, length);

            var rgba = frame.Format == PixelFormat.Rgba8888;
            Ramp(buffer, stride, frame.Size.Width, frame.Size.Height, dark, light, rgba);

            Marshal.Copy(buffer, 0, frame.Address, length);
        }

        return target;
    }

    /// <summary>Each pixel keeps its brightness, which selects a point on the dark → light accent ramp.</summary>
    private static void Ramp(byte[] buffer, int stride, int width, int height, RgbColor dark, RgbColor light, bool rgba)
    {
        for (var y = 0; y < height; y++)
        {
            var row = y * stride;
            for (var x = 0; x < width; x++)
            {
                var i = row + x * 4;
                var alpha = buffer[i + 3];
                if (alpha == 0)
                    continue;

                var redIndex = rgba ? i : i + 2;
                var blueIndex = rgba ? i + 2 : i;

                double scale = 255.0 / alpha;
                var r = Math.Min(255, buffer[redIndex] * scale);
                var g = Math.Min(255, buffer[i + 1] * scale);
                var b = Math.Min(255, buffer[blueIndex] * scale);

                var luminance = ((0.299 * r) + (0.587 * g) + (0.114 * b)) / 255.0;
                var color = dark.Mix(light, luminance);

                buffer[redIndex] = (byte)(color.R * alpha / 255);
                buffer[i + 1] = (byte)(color.G * alpha / 255);
                buffer[blueIndex] = (byte)(color.B * alpha / 255);
            }
        }
    }
}
