using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using MineLauncher.App.Services;
using MineLauncher.App.Views;

namespace MineLauncher.App;

public partial class App : Application
{
    private TrayIcon? _trayIcon;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The main window uses the UI thread; view models built off it would break bindings.
            var services = Program.Host!.Services;

            // Palette and accent before the first window paints: a stored light theme must never flash dark.
            services.GetRequiredService<ThemeService>().ApplySaved();

            Window window = Dispatcher.UIThread.Invoke<Window>(() =>
                services.GetRequiredService<MainWindow>());

            // Tab / Shift+Tab reach every control; Enter and Space activate the focused button natively.
            Avalonia.Input.KeyboardNavigation.SetTabNavigation(window, Avalonia.Input.KeyboardNavigationMode.Continue);
            desktop.MainWindow = window;

            _trayIcon = CreateTrayIcon(desktop, window);

            desktop.Exit += (_, _) =>
            {
                _trayIcon?.Dispose();
                _trayIcon = null;
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Иконка в трее: вернуть свёрнутый (в том числе во время игры) лаунчер или выйти. Без иконки
    /// приложение не теряет функциональность — трей не критичен для запуска.
    /// </summary>
    private static TrayIcon? CreateTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, Window window)
    {
        try
        {
            var icon = new TrayIcon
            {
                Icon = new WindowIcon(Path.Combine(AppContext.BaseDirectory, "app.ico")),
                ToolTipText = "MineLauncher",
                Menu = BuildTrayMenu(desktop, window),
                IsVisible = true
            };

            icon.Clicked += (_, _) => ShowWindow(window);
            return icon;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static NativeMenu BuildTrayMenu(IClassicDesktopStyleApplicationLifetime desktop, Window window)
    {
        var open = new NativeMenuItem("Открыть лаунчер");
        open.Click += (_, _) => ShowWindow(window);

        var exit = new NativeMenuItem("Выход");
        exit.Click += (_, _) => Dispatcher.UIThread.Post(() => desktop.Shutdown());

        var menu = new NativeMenu();
        menu.Items.Add(open);
        menu.Items.Add(exit);
        return menu;
    }

    private static void ShowWindow(Window window)
    {
        window.Show();

        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;

        window.Activate();
        window.Focus();
    }
}
