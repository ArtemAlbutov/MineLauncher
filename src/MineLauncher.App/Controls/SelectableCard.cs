using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace MineLauncher.App.Controls;

/// <summary>
/// A card that behaves like a button: clicking anywhere on it runs <see cref="Command"/>.
/// <para>
/// <c>Button</c> cannot be used as the card wrapper because its template lays child content out
/// over the whole control, so nested buttons ("Играть", "Удалить") could not receive clicks. Content
/// of a <see cref="ContentControl"/> is laid out normally while the pointer handling stays here:
/// a click that lands on an interactive child is left to that child.
/// </para>
/// </summary>
public class SelectableCard : ContentControl
{
    // A ContentControl is lookless: the frame lives in a ControlTemplate under Styles/Controls.axaml.
    private const string PartBorder = "PART_Border";

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        // The template border paints the frame; the padding goes inside it so the click area fills the card.
        if (e.NameScope.Find<Border>(PartBorder) is { } border)
            border.Padding = Padding;
    }

    public static readonly StyledProperty<object?> CommandProperty =
        AvaloniaProperty.Register<SelectableCard, object?>(nameof(Command));

    public static readonly StyledProperty<object?> CommandParameterProperty =
        AvaloniaProperty.Register<SelectableCard, object?>(nameof(CommandParameter));

    public SelectableCard()
    {
        // A clickable card is focusable and activates with Enter/Space like a button.
        Focusable = true;
    }

    public object? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public object? CommandParameter
    {
        get => GetValue(CommandParameterProperty);
        set => SetValue(CommandParameterProperty, value);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (e.Handled || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        // Buttons, text boxes and list items inside the card handle their own presses.
        if (e.Source is Visual source && IsInteractive(source))
            return;

        Execute();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Key is Key.Enter or Key.Space && !e.Handled)
        {
            Execute();
            e.Handled = true;
        }
    }

    private void Execute()
    {
        switch (Command)
        {
            case CommunityToolkit.Mvvm.Input.IRelayCommand relay when relay.CanExecute(CommandParameter):
                relay.Execute(CommandParameter);
                break;
            case ICommand command when command.CanExecute(CommandParameter):
                command.Execute(CommandParameter);
                break;
            default:
                break;
        }
    }

    /// <summary>True when the visual is (inside) an interactive control nested in this card.</summary>
    private bool IsInteractive(Visual source)
    {
        foreach (var current in source.GetSelfAndVisualAncestors())
        {
            if (ReferenceEquals(current, this))
                return false;

            if (current is Button or TextBox or ComboBox or ListBoxItem or CheckBox or Slider)
                return true;
        }

        return false;
    }
}
