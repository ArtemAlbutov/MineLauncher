using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ColorTextBlock.Avalonia;
using Markdown.Avalonia;
using MineLauncher.App.ViewModels;

namespace MineLauncher.App.Views;

public partial class ModDetailsView : UserControl
{
    public ModDetailsView()
    {
        InitializeComponent();

        // A link of a Modrinth description may point at another mod. Every link is a CHyperlink whose Command is a
        // plain Action<string>, and Markdown.Avalonia opens that address in the browser. Re-pointing the command
        // of each rendered link is what keeps such a link inside the launcher: "OpenDescriptionLink" shows a
        // modrinth.com/mod/{slug} page here and still sends anything else (Discord, GitHub) to the browser.
        //
        // The handler is per instance: a class handler registered here would be added again for every view the
        // content control creates, and would keep the old hyperlinks alive.
        Description.PropertyChanged += OnDescriptionPropertyChanged;
        Description.LayoutUpdated += (_, _) => RedirectLinks();
    }

    /// <summary>The links of the last pass; the text is rebuilt when the Markdown changes, so the list is thrown away then.</summary>
    private HashSet<CHyperlink>? _redirected;

    private void OnDescriptionPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != MarkdownScrollViewer.MarkdownProperty)
            return;

        // New text means new CHyperlink instances: the previous ones must not be kept referenced.
        _redirected = null;
        Dispatcher.UIThread.Post(RedirectLinks, DispatcherPriority.Background);
    }

    private void RedirectLinks()
    {
        if (DataContext is not ModDetailsViewModel model)
            return;

        _redirected ??= [];

        var pending = false;
        foreach (var hyperlink in Description.GetVisualDescendants()
                     .SelectMany(visual => visual is TextBlock text ? FindInlines(text.Inlines) : [])
                     .Distinct())
        {
            if (_redirected.Contains(hyperlink))
                continue;

            // A link without its address is still being built: one more pass after the layout settles.
            if (hyperlink.CommandParameter is not { Length: > 0 })
            {
                pending = true;
                continue;
            }

            hyperlink.Command = address => SetAddress(model, address);
            _redirected.Add(hyperlink);
        }

        if (pending)
            Dispatcher.UIThread.Post(RedirectLinks, DispatcherPriority.Background);
    }

    /// <summary>A Modrinth project link replaces the page; any other address goes to the default browser.</summary>
    private void SetAddress(ModDetailsViewModel model, string? url)
    {
        if (!model.TryOpenDescriptionLink(url))
            MainWindowViewModel.OpenWebPage(url);
    }

    private static IEnumerable<CHyperlink> FindInlines(IEnumerable<object>? items)
    {
        if (items is null)
            yield break;

        foreach (var item in items)
        {
            if (item is CHyperlink hyperlink)
                yield return hyperlink;

            if (item is CSpan span)
            {
                foreach (var inner in FindInlines(span.Content))
                    yield return inner;
            }
        }
    }
}
