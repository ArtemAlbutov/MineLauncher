using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MineLauncher.App.ViewModels;
using MineLauncher.Core.Services;

namespace MineLauncher.App.Views;

public partial class LogsView : UserControl
{
    private LogsViewModel? _viewModel;

    /// <summary>What each pane currently shows: its own stream, or the filtered subset of it.</summary>
    private IReadOnlyList<LogLine> _launcherVisible = Array.Empty<LogLine>();
    private IReadOnlyList<LogLine> _gameVisible = Array.Empty<LogLine>();

    public LogsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.LinesChanged -= OnLinesChanged;

        _viewModel = DataContext as LogsViewModel;
        if (_viewModel is not null)
            _viewModel.LinesChanged += OnLinesChanged;

        FilterBox.Text = string.Empty;
        ApplyFilter();
    }

    /// <summary>
    /// Lines arrive in batches (one event per flush), so this runs at most a few times per second instead
    /// of once per game log line. A live filter is rebuilt on the same beat; the lists scroll themselves only
    /// when "Следовать" is on.
    /// </summary>
    private void OnLinesChanged(object? sender, EventArgs e)
    {
        if (_viewModel is null)
            return;

        if (!string.IsNullOrWhiteSpace(FilterBox.Text))
            ApplyFilter();
        else
            UpdateEmptyState();

        if (_viewModel.Follow)
            Dispatcher.UIThread.Post(ScrollToEnd, DispatcherPriority.Background);
    }

    private void OnFilterTextChanged(object? sender, TextChangedEventArgs e)
    {
        ApplyFilter();
        if (_viewModel?.Follow == true)
            Dispatcher.UIThread.Post(ScrollToEnd, DispatcherPriority.Background);
    }

    private void OnClearFilterClick(object? sender, RoutedEventArgs e)
    {
        FilterBox.Text = string.Empty;
        FilterBox.Focus();
    }

    private void OnWrapToggled(object? sender, RoutedEventArgs e)
    {
        var wrapped = WrapToggle.IsChecked == true;
        foreach (var list in new[] { LauncherList, GameList })
        {
            list.Classes.Set("wrapped", wrapped);

            // Wrapped rows need the viewport width; unwrapped ones keep their full length scrollable.
            list.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty,
                wrapped ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        }
    }

    private void ApplyFilter()
    {
        if (_viewModel is null)
        {
            _launcherVisible = Array.Empty<LogLine>();
            _gameVisible = Array.Empty<LogLine>();
            ClearFilterButton.IsVisible = false;
        }
        else
        {
            var filter = FilterBox.Text?.Trim() ?? string.Empty;
            _launcherVisible = Select(_viewModel.LauncherLines, filter);
            _gameVisible = Select(_viewModel.GameLines, filter);
            ClearFilterButton.IsVisible = filter.Length > 0;
        }

        LauncherList.ItemsSource = _launcherVisible;
        GameList.ItemsSource = _gameVisible;
        UpdateEmptyState();
    }

    private static IReadOnlyList<LogLine> Select(IEnumerable<LogLine> source, string filter)
    {
        if (filter.Length == 0)
            return source as IReadOnlyList<LogLine> ?? source.ToList();

        return source
            .Where(line => line.Text.Contains(filter, StringComparison.OrdinalIgnoreCase)
                           || line.Source.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private void UpdateEmptyState()
    {
        var filtering = !string.IsNullOrWhiteSpace(FilterBox.Text);

        EmptyLauncher.IsVisible = _launcherVisible.Count == 0;
        EmptyGame.IsVisible = _gameVisible.Count == 0;

        // While filtering, a pane can legitimately be empty: the hint above already explains the filter.
        _ = filtering;
    }

    private void ScrollToEnd()
    {
        if (_launcherVisible.Count > 0)
            LauncherList.ScrollIntoView(_launcherVisible[^1]);

        if (_gameVisible.Count > 0)
            GameList.ScrollIntoView(_gameVisible[^1]);
    }
}
