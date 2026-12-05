using System;
using Avalonia.Controls;
using Avalonia.Input;
using MineLauncher.App.ViewModels;
using MineLauncher.Core.Modpacks;

namespace MineLauncher.App.Views;

public partial class CreateBuildWindow : Window
{
    private CreateBuildViewModel? _viewModel;

    public CreateBuildWindow()
    {
        InitializeComponent();
        Opened += (_, _) => WindowChrome.ApplyDarkTitleBar(this);
        DataContextChanged += OnDataContextChanged;
    }

    public CreateBuildWindow(CreateBuildViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    /// <summary>The manifest of the created build; null when the dialog was cancelled.</summary>
    public ModpackManifest? Result { get; private set; }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.Created -= OnCreated;

        _viewModel = DataContext as CreateBuildViewModel;
        if (_viewModel is not null)
            _viewModel.Created += OnCreated;
    }

    /// <summary>Closing from a view-model callback would run mid-command: marshal to the dispatcher.</summary>
    private void OnCreated(object? sender, ModpackManifest manifest)
    {
        Result = manifest;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Close(manifest));
    }

    /// <summary>
    /// The view model is a singleton: a closed window must not stay subscribed to its event, otherwise every
    /// dialog leaks the window and a late Created closes the new dialog as well.
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.Created -= OnCreated;

        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close(null);
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    private void OnCancelClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close(null);
}
