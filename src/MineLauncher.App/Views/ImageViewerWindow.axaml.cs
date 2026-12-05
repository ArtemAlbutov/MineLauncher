using Avalonia.Controls;
using Avalonia.Input;
using MineLauncher.App.ViewModels;

namespace MineLauncher.App.Views;

/// <summary>Full-window screenshot viewer; the image keeps its original resolution and scrolls.</summary>
public partial class ImageViewerWindow : Window
{
    public ImageViewerWindow()
    {
        InitializeComponent();
        Opened += (_, _) => WindowChrome.ApplyDarkTitleBar(this);
    }

    public ImageViewerWindow(GalleryImageViewModel image) : this()
    {
        DataContext = image;
        Title = string.IsNullOrWhiteSpace(image.Title) ? "Скриншот" : image.Title;

        // The screenshot arrives after the window is built (the gallery loads it in the background), so the
        // frame adapts to the picture instead of showing a thumbnail in a corner of a fixed 1200x820 window.
        FitToImage(image.Image);
        // The gallery view model is alive as long as the catalog: the handler must not outlive the window.
        void OnImageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(GalleryImageViewModel.Image))
                return;

            FitToImage(image.Image);
            image.PropertyChanged -= OnImageChanged;
        }

        image.PropertyChanged += OnImageChanged;

        // The gallery view model lives as long as the catalog: a window that is closed before the image
        // arrives must unsubscribe, or the view model keeps it alive for the rest of the session.
        Closed += (_, _) => image.PropertyChanged -= OnImageChanged;
    }

    /// <summary>A 1920x1080 shot gets the default window; a 300x200 one gets a 300x200 window (plus chrome).</summary>
    private void FitToImage(Avalonia.Media.Imaging.Bitmap? bitmap)
    {
        if (bitmap is null)
            return;

        const double chromeWidth = 48 + 2;   // 24px margin on both sides + the frame border
        const double chromeHeight = 110;     // header row + margins + the frame border

        // Never wider/taller than the screen the window opens on: a 4K screenshot is scaled by Stretch=Uniform.
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        var maxWidth = screen is null ? 1728 : screen.WorkingArea.Width / screen.Scaling * 0.9;
        var maxHeight = screen is null ? 936 : screen.WorkingArea.Height / screen.Scaling * 0.9;

        var width = Math.Clamp(bitmap.PixelSize.Width + chromeWidth, MinWidth, Math.Max(MinWidth, maxWidth));
        var height = Math.Clamp(bitmap.PixelSize.Height + chromeHeight, MinHeight, Math.Max(MinHeight, maxHeight));

        Width = width;
        Height = height;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    private void OnCloseClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close();
}
