using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MineLauncher.App.ViewModels;

namespace MineLauncher.App.Views;

public partial class WhatsNewWindow : Window
{
    public WhatsNewWindow()
    {
        InitializeComponent();
        Opened += (_, _) => WindowChrome.ApplyDarkTitleBar(this);
    }

    public WhatsNewWindow(WhatsNewViewModel viewModel) : this()
    {
        DataContext = viewModel;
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

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
