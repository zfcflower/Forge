using System.Windows.Input;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Forge.App.Views;

/// <summary>
/// One row of a flyout menu: a hit-testable <see cref="Border"/> that runs a command when it is clicked (or Enter / Space while
/// it has focus) and raises <see cref="Click"/> like a button. It is the hand-built row of <c>Resources/MenuStyles.axaml</c>, and
/// it exists because a row is built over and over - every open of a popup attaches its rows to the visual tree afresh, and a
/// templated <c>Button</c> (the button, its presenter and its border, each matched against the whole style sheet) costs roughly an
/// order of magnitude more per row than a decorator does. The bench's <c>composer.model.open</c> row is the number that decides
/// whether that still matters.
/// </summary>
internal partial class MenuRow : Border
{

    public static readonly RoutedEvent<RoutedEventArgs> ClickEvent =
        RoutedEvent.Register<MenuRow, RoutedEventArgs>(nameof(Click), RoutingStrategies.Bubble);

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);

    private bool pressed;

    static MenuRow()
    {
        FocusableProperty.OverrideDefaultValue<MenuRow>(true);
    }

    public MenuRow()
    {
        // The row needs a background to be hit-testable, but it is set by the menu style sheet (Resources/MenuStyles): a local
        // value here would outrank that sheet's `:pointerover` fill and the hover would never paint.
        Cursor = HandCursor;
        Classes.Add("menu-row");
    }

    /// <summary>
    /// Whether the row may run. Unlike <see cref="InputElement.IsEnabled"/> this keeps the row hit-testable: a menu that
    /// explains why an entry cannot run (the git dock's actions print the reason under the label) still lights the row and
    /// shows its tooltip, but the click must not go through - a row that says "cannot" and then acts is worse than a silent
    /// one. The pseudo-class `:unavailable` is what the sheet paints the disabled ink with.
    /// </summary>
    public static readonly StyledProperty<bool> IsAvailableProperty =
        AvaloniaProperty.Register<MenuRow, bool>(nameof(IsAvailable), defaultValue: true);

    [GeneratedStyledProperty]
    public partial ICommand? Command { get; set; }

    /// <summary>The value handed to <see cref="Command"/> when the row runs; a list of shared per-instance commands passes its row here.</summary>
    [GeneratedStyledProperty]
    public partial object? CommandParameter { get; set; }

    public bool IsAvailable
    {
        get => GetValue(IsAvailableProperty);
        set => SetValue(IsAvailableProperty, value);
    }

    public event EventHandler<RoutedEventArgs>? Click
    {
        add => AddHandler(ClickEvent, value);
        remove => RemoveHandler(ClickEvent, value);
    }

    protected override Type StyleKeyOverride => typeof(Border);

    /// <summary>Runs the command, then raises <see cref="Click"/> (the handler may close the flyout the row sits in).</summary>
    internal void Activate()
    {
        if (!IsAvailable)
        {
            return;
        }

        var parameter = CommandParameter;
        if (Command is { } command && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }

        RaiseEvent(new RoutedEventArgs(ClickEvent, this));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            SetPressed(true);
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!pressed)
        {
            return;
        }

        SetPressed(false);
        if (new Rect(Bounds.Size).Contains(e.GetPosition(this)))
        {
            e.Handled = true;
            Activate();
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        SetPressed(false);
    }

    /// <summary>
    /// The press is a pseudo-class, not a private field: the style sheet owns every colour, and <c>Border</c> has no press state
    /// of its own to borrow (a <c>Button</c> did, which is part of what it cost).
    /// </summary>
    private void SetPressed(bool value)
    {
        pressed = value;
        PseudoClasses.Set(":pressed", value);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.Enter or Key.Space && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            Activate();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsAvailableProperty)
        {
            PseudoClasses.Set(":unavailable", !IsAvailable);
            // The hand is the row's own local value (a style cannot outrank it), so the state has to move it as well.
            Cursor = IsAvailable ? HandCursor : ArrowCursor;
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new MenuRowPeer(this);

    private sealed class MenuRowPeer(MenuRow owner) : ControlAutomationPeer(owner), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;

        public void Invoke() => owner.Activate();
    }
}
