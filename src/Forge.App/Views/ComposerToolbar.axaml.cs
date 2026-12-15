using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The composer's model and orchestration chips. The model chip is the shared <see cref="ModelPickerView"/> (the settings
/// page's agent cards mount the same control), whose <c>Flyout</c> content its own code-behind moves into a
/// <see cref="PickerPopup"/>. The orchestration chip's <c>Flyout</c> element here only holds its picker's content: it is
/// moved into a <see cref="PickerPopup"/> that lives in the overlay layer, which opens several times faster than a flyout that
/// re-attaches its content on every click.
/// </summary>
public partial class ComposerToolbar : UserControl
{
    private readonly ModelPickerView modelChip;
    private readonly PickerPopup orchestration;

    public ComposerToolbar()
    {
        InitializeComponent();
        modelChip = this.FindControl<ModelPickerView>("ModelChip")!;
        orchestration = Take("OrchestrationChip");
    }

    /// <summary>The picker behind a chip, for the benchmark to open without a pointer.</summary>
    internal PickerPopup Picker(string chipName) => chipName switch
    {
        "ModelChip" => modelChip.Picker,
        _ => orchestration,
    };

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        orchestration.SetDataContext(DataContext);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Build the orchestration picker once the window has drawn its first frame, not in the middle of creating the session.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (TopLevel.GetTopLevel(this) is not null)
                {
                    orchestration.Warm();
                }
            },
            DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        orchestration.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private PickerPopup Take(string chipName)
    {
        var chip = this.FindControl<Button>(chipName)!;
        var flyout = (Flyout)chip.Flyout!;
        var content = (Control)flyout.Content!;
        flyout.Content = null;
        chip.Flyout = null;
        return new PickerPopup(chip, content);
    }

    /// <summary>
    /// The orchestration panel is one list of choices, so picking one is the whole errand and the panel closes. The model panel
    /// deliberately stays open (its rows carry no close click): the reasoning steps live in the same card, right under the list,
    /// and the steps a model accepts change with the model - closing on the pick would make the user reopen it to set the step.
    /// </summary>
    private void OnOrchestrationPicked(object? sender, RoutedEventArgs e) => orchestration.Close(restoreFocus: true);
}
