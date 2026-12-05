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

    /// <summary>What the list currently shows: all lines, or the filtered subset.</summary>
    private IReadOnlyList<LogLine> _visible = Array.Empty<LogLine>();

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
    /// of once per game log line. A live filter is rebuilt on the same beat; the list scrolls itself only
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

    private void OnScrollToEndClick(object? sender, RoutedEventArgs e) => ScrollToEnd();

    private void OnWrapToggled(object? sender, RoutedEventArgs e)
    {
        var wrapped = WrapToggle.IsChecked == true;
        LogList.Classes.Set("wrapped", wrapped);

        // Wrapped rows need the viewport width; unwrapped ones keep their full length scrollable.
        LogList.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty,
            wrapped ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
    }

    private void ApplyFilter()
    {
        if (_viewModel is null)
        {
            _visible = Array.Empty<LogLine>();
            ClearFilterButton.IsVisible = false;
        }
        else
        {
            var filter = FilterBox.Text?.Trim() ?? string.Empty;
            _visible = filter.Length == 0
                ? _viewModel.Lines
                : _viewModel.Lines
                    .Where(line => line.Text.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                   || line.Source.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .ToList();

            ClearFilterButton.IsVisible = filter.Length > 0;
        }

        LogList.ItemsSource = _visible;
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        var empty = _visible.Count == 0;
        EmptyLog.IsVisible = empty;
        if (!empty)
            return;

        var hasFilter = !string.IsNullOrWhiteSpace(FilterBox.Text);
        EmptyLogTitle.Text = hasFilter ? "Ничего не найдено" : "Логов пока нет";
        EmptyLogHint.Text = hasFilter
            ? "Измените фильтр или очистите его, чтобы увидеть все строки."
            : "Запустите игру — вывод появится здесь.";
    }

    private void ScrollToEnd()
    {
        if (_visible.Count > 0)
            LogList.ScrollIntoView(_visible[^1]);
    }
}
