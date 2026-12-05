using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;

namespace MineLauncher.App.Views;

/// <summary>Paints the native caption bar with the colours of the active launcher theme.</summary>
internal static class WindowChrome
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    /// <summary>Windows already wired to the theme, so a repeated attach does not stack handlers.</summary>
    private static readonly ConditionalWeakTable<Window, object> Attached = new();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// Keeps the native title bar in step with the app: applied once when the window opens and again on every
    /// theme switch (the palette is a runtime resource swap, DWM knows nothing about it). Safe to call twice.
    /// </summary>
    public static void Attach(Window window)
    {
        Apply(window);

        if (Attached.TryGetValue(window, out _) || Application.Current is not { } app)
            return;

        Attached.Add(window, new object());
        window.Opened += (_, _) => Apply(window);

        void OnThemeChanged(object? sender, EventArgs e) => Apply(window);
        app.ActualThemeVariantChanged += OnThemeChanged;

        window.Closed += (_, _) =>
        {
            app.ActualThemeVariantChanged -= OnThemeChanged;
            Attached.Remove(window);
        };
    }

    private static void Apply(Window window)
    {
        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
            return;

        var dark = Application.Current?.ActualThemeVariant != ThemeVariant.Light;

        var enabled = dark ? 1 : 0;
        if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeBefore20H1, ref enabled, sizeof(int));

        // Windows 11 still tints the caption with the user's accent colour when "show accent colour on title
        // bars" is on. An explicit caption colour keeps the whole window on the launcher palette; older
        // builds that do not know these attributes ignore the calls.
        var caption = dark ? ToColorRef(0x0C, 0x10, 0x15) : ToColorRef(0xFF, 0xFF, 0xFF);
        DwmSetWindowAttribute(handle, DwmwaCaptionColor, ref caption, sizeof(int));

        var text = dark ? ToColorRef(0xF0, 0xF4, 0xF1) : ToColorRef(0x12, 0x18, 0x22);
        DwmSetWindowAttribute(handle, DwmwaTextColor, ref text, sizeof(int));

        var border = dark ? ToColorRef(0x1E, 0x2A, 0x22) : ToColorRef(0xDD, 0xE3, 0xEC);
        DwmSetWindowAttribute(handle, DwmwaBorderColor, ref border, sizeof(int));
    }

    /// <summary>COLORREF is 0x00BBGGRR, not 0x00RRGGBB.</summary>
    private static int ToColorRef(byte r, byte g, byte b) => r | (g << 8) | (b << 16);
}
