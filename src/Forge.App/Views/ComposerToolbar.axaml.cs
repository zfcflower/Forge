using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.ViewModels;
using ZLogger;

namespace Forge.App.Views;

/// <summary>
/// The composer's model and orchestration chips. The <c>Flyout</c> elements in the XAML only hold each picker's content:
/// it is moved into a <see cref="PickerPopup"/> that lives in the overlay layer, which opens several times faster than a flyout
/// that re-attaches its content on every click.
/// </summary>
public partial class ComposerToolbar : UserControl
{
    private readonly PickerPopup model;
    private readonly PickerPopup orchestration;

    public ComposerToolbar()
    {
        InitializeComponent();
        model = Take("ModelChip");
        orchestration = Take("OrchestrationChip");
    }

    /// <summary>The picker behind a chip, for the benchmark to open without a pointer.</summary>
    internal PickerPopup Picker(string chipName) => chipName switch
    {
        "ModelChip" => model,
        _ => orchestration,
    };

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        model.SetDataContext(DataContext);
        orchestration.SetDataContext(DataContext);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Build the pickers once the window has drawn its first frame, not in the middle of creating the session.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (TopLevel.GetTopLevel(this) is not null)
                {
                    model.Warm();
                    orchestration.Warm();
                }
            },
            DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        model.Detach();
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

    private void OnModelPicked(object? sender, RoutedEventArgs e) => model.Close(restoreFocus: true);

    private void OnOrchestrationPicked(object? sender, RoutedEventArgs e) => orchestration.Close(restoreFocus: true);

    /// <summary>
    /// The pointer let go of the reasoning dial. The dial reports a continuous thumb position while it is dragged, so the thumb
    /// is pulled onto the step it landed on here instead of jumping there mid-drag.
    /// </summary>
    private void OnEffortReleased(object? sender, RoutedEventArgs e) =>
        (DataContext as ComposerViewModel)?.SnapEffort();

    /// <summary>
    /// Copies the provider id and the model id as two labelled lines, which is what the tools want separately: the provider goes
    /// to the models tool's filter, the model id is passed on exactly as listed. A failed copy is a log line: the picker stays
    /// open and the user can retry.
    /// </summary>
    private void OnModelCopyClick(object? sender, RoutedEventArgs e)
    {
        var row = sender as StyledElement;
        var id = (row?.DataContext as ComposerModelOption)?.ClipboardText;
        if (id is not { Length: > 0 } || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        _ = CopyAsync(clipboard, id);
    }

    private static async Task CopyAsync(IClipboard clipboard, string text)
    {
        try
        {
            await clipboard.SetTextAsync(text).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            AppLogs.Composer.ZLogWarning($"copying the model id failed: {exception.Message}");
        }
    }
}
