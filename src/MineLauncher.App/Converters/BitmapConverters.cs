using System.Globalization;
using System.IO;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using MineLauncher.App.Services;

namespace MineLauncher.App.Converters;

/// <summary>
/// Image helpers for bindings. <c>FromUrl</c> is kept for the details page gallery; note that Avalonia 11
/// does not resolve <see cref="Task{TResult}"/> sources lazily, so per-card icons are loaded by their
/// view model (see <c>ModCardViewModel.Icon</c>) instead of being bound through this converter.
/// </summary>
public static class BitmapConverters
{
    public static readonly IValueConverter FromBytes = new FuncValueConverter<byte[]?, Bitmap?>(ToBitmap);

    public static readonly IValueConverter FromUrl = new FuncValueConverter<string?, Task<Bitmap?>>(LoadAsync);

    private static readonly HttpClient Http = ImageLoader.CreateClient();

    private static Bitmap? ToBitmap(byte[]? png)
    {
        if (png is null || png.Length == 0)
            return null;

        try
        {
            using var stream = new MemoryStream(png);
            return new Bitmap(stream);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static async Task<Bitmap?> LoadAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;

        if (uri.Scheme is not ("http" or "https"))
            return null;

        try
        {
            // One Bitmap per URL: repeated bindings (scrolling, re-rendered cards) reuse it instead of
            // re-downloading and re-decoding the icon.
            return await ImageLoader.GetOrLoadAsync(url, Http).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>True when the string is non-empty (used for visibility of optional captions).</summary>
    public static readonly IValueConverter IsNotEmpty = new FuncValueConverter<string?, bool>(s => !string.IsNullOrWhiteSpace(s));

    /// <summary>Formats an invokable parameter with the given format string.</summary>
    public static readonly IValueConverter Format = new FuncValueConverter<object?, string?>(value => value is IFormattable formattable
        ? formattable.ToString(null, CultureInfo.CurrentCulture)
        : value?.ToString());
}
