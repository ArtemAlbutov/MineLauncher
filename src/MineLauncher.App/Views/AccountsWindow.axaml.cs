using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace MineLauncher.App.Views;

public partial class AccountsWindow : Window
{
    public AccountsWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            WindowChrome.Attach(this);
            DispatcherTimer.RunOnce(
                () =>
                {
                    if (IsVisible)
                        WindowChrome.Attach(this);
                },
                TimeSpan.FromMilliseconds(250));
        };
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
