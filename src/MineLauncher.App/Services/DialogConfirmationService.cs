using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using MineLauncher.App.Views;
using MineLauncher.Core.Modpacks;

namespace MineLauncher.App.Services;

/// <summary>Modal yes/no dialog for destructive Core operations (modpack deletion).</summary>
public sealed class DialogConfirmationService : IConfirmationService
{
    public Task<bool> ConfirmAsync(string title, string message, CancellationToken cancellationToken = default)
        => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            var dialog = new ConfirmationWindow(title, message);

            // ShowDialog needs an owner window, and a destructive action must never run without an explicit
            // confirmation: without an owner (shutdown, a windowless host) the answer is "no", not an exception.
            if (owner is null)
                return false;

            return await dialog.ShowDialog<bool>(owner).ConfigureAwait(true);
        });
}
