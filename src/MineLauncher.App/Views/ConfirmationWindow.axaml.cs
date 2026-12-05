using Avalonia.Controls;
using Avalonia.Interactivity;

namespace MineLauncher.App.Views;

public partial class ConfirmationWindow : Window
{
    public ConfirmationWindow(string title, string message) : this()
    {
        Title = title;
        MessageText.Text = message;
    }

    /// <summary>Designer/runtime-loader constructor (the dialog is normally built with a message).</summary>
    public ConfirmationWindow()
    {
        InitializeComponent();
        Opened += (_, _) => WindowChrome.ApplyDarkTitleBar(this);
    }

    /// <summary>Esc closes the dialog with "no".</summary>
    protected override void OnKeyDown(Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.Escape)
        {
            Close(false);
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
}
