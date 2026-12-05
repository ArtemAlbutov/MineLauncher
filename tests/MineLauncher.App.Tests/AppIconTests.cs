using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using MineLauncher.App.Services;
using Xunit;

namespace MineLauncher.App.Tests;

public sealed class AppIconTests
{
    /// <summary>
    /// The artwork must survive a palette change: decoding it and repainting used to be the part that threw
    /// (CopyPixels is not supported on a decoded Bitmap), which silently left the old icon on screen.
    /// </summary>
    [AvaloniaFact]
    public void Recolor_ReturnsTheArtworkInRequestedSize()
    {
        var original = AppIconFactory.Original.PixelSize;
        var bitmap = (WriteableBitmap)AppIconFactory.Recolor(Color.Parse("#2E7D32"));

        Assert.Equal(original, bitmap.PixelSize);
    }
}
