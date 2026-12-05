using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MineLauncher.App.Services;
using MineLauncher.App.ViewModels;
using MineLauncher.Core;
using MineLauncher.Core.Modpacks;

namespace MineLauncher.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // Window icon ships next to the exe (app.ico is also the <ApplicationIcon> of the exe).
        try
        {
            Icon = new WindowIcon(Path.Combine(AppContext.BaseDirectory, "app.ico"));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // A missing icon must not stop the launcher; the taskbar then shows the exe icon.
        }

        Opened += (_, _) =>
        {
            WindowChrome.Attach(this);
            FitToScreen();
        };
    }

    /// <summary>
    /// Keeps the window inside the work area on scaled displays: at 150% a 1200×780 DIP window needs
    /// 1800×1170 physical pixels and would hang off a 1080p screen, so the size and the minimums are clamped.
    /// </summary>
    private void FitToScreen()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
            return;

        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var availableWidth = screen.WorkingArea.Width / scaling;
        var availableHeight = screen.WorkingArea.Height / scaling;

        if (availableWidth <= 0 || availableHeight <= 0)
            return;

        MinWidth = Math.Min(MinWidth, availableWidth);
        MinHeight = Math.Min(MinHeight, availableHeight);
        Width = Math.Min(Width, availableWidth * 0.94);
        Height = Math.Min(Height, availableHeight * 0.92);
    }

    private void ApplyMark(Bitmap? mark)
    {
        if (mark is null)
            return;

        RailMark.Source = mark;
        Icon = new WindowIcon(mark);
    }

    public MainWindow(MainWindowViewModel viewModel, ThemeService theme) : this()
    {
        DataContext = viewModel;

        // The mark follows the accent, in the rail, the title bar and on the taskbar.
        ApplyMark(theme.Mark);
        theme.Changed += (_, _) => ApplyMark(theme.Mark);

        viewModel.GameStarted += (_, _) => AfterGameStarted();
        viewModel.GameExited += (_, _) => AfterGameExited();

        // A .mrpack dropped anywhere on the window is imported, whichever tab is open.
        AddHandler(DragDrop.DropEvent, OnFileDropped);
        AddHandler(DragDrop.DragOverEvent, OnFileDragOver);

        // Ctrl+1..5 jumps between the sections: faster than the mouse for the screens people keep open.
        AddHandler(KeyDownEvent, OnSectionHotKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // The view model never touches windows: the "create build" dialog is opened from here.
        viewModel.Modpacks.ShowCreateBuildDialog = ShowCreateBuildDialogAsync;
        viewModel.ModDetails.OpenImageRequested = ShowImageViewer;

        // «Что нового» из сайдбара: вся история изменений.
        viewModel.ShowChangelogRequested = () =>
            ShowWhatsNewAsync(new WhatsNewViewModel(Changelog.All, LauncherVersion.Short));
        viewModel.Modpacks.BuildCreated += (_, _) =>
        {
            // A new build is ready to play: bring the user back to the launch screen list.
            viewModel.NavigateCommand.Execute("launch");
        };
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        // «Что нового» — отдельное окно поверх лаунчера; оно не должно задерживать старт.
        _ = ShowWhatsNewIfNeededAsync();
    }

    private async Task ShowWhatsNewAsync(WhatsNewViewModel viewModel)
    {
        ShellRoot.Effect = new BlurEffect { Radius = 10 };
        try
        {
            await new WhatsNewWindow(viewModel).ShowDialog(this);
        }
        finally
        {
            ShellRoot.Effect = null;
        }
    }

    private async Task ShowWhatsNewIfNeededAsync()
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return;

        var entry = viewModel.TakeWhatsNewEntry();
        if (entry is not null)
        {
            await ShowWhatsNewAsync(new WhatsNewViewModel(new[] { entry }, LauncherVersion.Short));
        }

        try
        {
            await viewModel.RememberCurrentVersionAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Не смогли записать версию — окно появится ещё раз, это не повод падать.
        }
    }

    /// <summary>Ctrl+1 Запуск, +2 Модпаки, +3 Каталог, +4 Логи, +5 Настройки.</summary>
    private void OnSectionHotKey(object? sender, KeyEventArgs e)
    {
        // AltGr on a Russian layout reports Ctrl+Alt: only a plain Ctrl chord is a shortcut here.
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            return;

        var section = e.Key switch
        {
            Key.D1 or Key.NumPad1 => "launch",
            Key.D2 or Key.NumPad2 => "modpacks",
            Key.D3 or Key.NumPad3 => "mods",
            Key.D4 or Key.NumPad4 => "logs",
            Key.D5 or Key.NumPad5 => "settings",
            _ => null
        };

        if (section is null || DataContext is not MainWindowViewModel viewModel)
            return;

        viewModel.NavigateCommand.Execute(section);
        e.Handled = true;
    }

    private void OnAccountsScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
            viewModel.CloseAccountsCommand.Execute(null);
    }

    /// <summary>The app bar search opens the catalog on Enter with whatever is typed.</summary>
    private void OnLauncherSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MainWindowViewModel viewModel)
            return;

        viewModel.SearchCatalog(viewModel.LauncherSearch);
        e.Handled = true;
    }

    private void OnFileDragOver(object? sender, DragEventArgs e)
    {
        // Only file drags get the copy cursor; anything else is refused by the OS.
        var isFileDrag = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = isFileDrag ? DragDropEffects.Copy : DragDropEffects.None;

        if (DataContext is MainWindowViewModel viewModel)
            viewModel.IsDraggingModpack = isFileDrag;

        e.Handled = true;
    }

    private void OnFileDropped(object? sender, DragEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return;

        viewModel.IsDraggingModpack = false;

        var files = e.DataTransfer.TryGetFiles();
        if (files is null)
        {
            viewModel.Status = "Перетащите файл модпака Modrinth (.mrpack)";
            return;
        }

        var path = files
            .Select(file => file.TryGetLocalPath())
            .FirstOrDefault(p => p is not null && IsModpackArchive(p));

        if (path is null)
        {
            viewModel.Status = "Перетащите файл модпака Modrinth (.mrpack)";
            return;
        }

        e.Handled = true;
        viewModel.ImportMrpack(path);
    }

    private static bool IsModpackArchive(string path)
        => path.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    private async Task<ModpackManifest?> ShowCreateBuildDialogAsync(CreateBuildViewModel buildViewModel)
    {
        // The version list is a network request: start it as the dialog opens instead of at launcher startup.
        _ = buildViewModel.EnsureLoadedAsync();

        var dialog = new CreateBuildWindow(buildViewModel);
        return await dialog.ShowDialog<ModpackManifest?>(this);
    }

    private void ShowImageViewer(GalleryImageViewModel image)
    {
        var viewer = new ImageViewerWindow(image);
        _ = viewer.ShowDialog(this);
    }

    /// <summary>
    /// The game takes over the screen: the launcher hides itself and keeps running in the background.
    /// A hidden window has no taskbar entry, so the desktop lifetime would treat it as the last window
    /// closed and exit the process; explicit shutdown keeps it alive until the game is over.
    /// </summary>
    private void HideForGame()
    {
        SetShutdownMode(ShutdownMode.OnExplicitShutdown);

        WindowState = WindowState.Minimized;
        Hide();
    }

    /// <summary>The launcher steps aside once the game process has started (the only reason to hide it).</summary>
    private void AfterGameStarted() => HideForGame();

    /// <summary>
    /// The game is closed: the launcher comes back to the screen and the lifetime returns to the normal
    /// "close the window = quit" mode, so the close button works again.
    /// </summary>
    private void AfterGameExited()
    {
        Dispatcher.UIThread.Post(() =>
        {
            // Back to the default mode first: from now on closing the window really quits the launcher.
            SetShutdownMode(ShutdownMode.OnLastWindowClose);

            if (!IsVisible)
                Show();

            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;

            Activate();
            Focus();
        }, DispatcherPriority.Background);
    }

    private static void SetShutdownMode(ShutdownMode mode)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.ShutdownMode = mode;
    }
}
