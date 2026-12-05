using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;

namespace MineLauncher.App.Services;

/// <summary>Clipboard access for view models without a window reference.</summary>
public sealed class ClipboardService
{
    public async Task<bool> SetTextAsync(string text)
    {
        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window?.Clipboard is null)
            return false;

        await window.Clipboard.SetTextAsync(text);
        return true;
    }
}
