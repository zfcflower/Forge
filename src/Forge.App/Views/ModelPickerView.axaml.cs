using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Forge.App.Logging;
using Forge.App.ViewModels;
using ZLogger;

namespace Forge.App.Views;

/// <summary>
/// The model-and-reasoning chip and its picker panel, mounted by the composer's toolbar and by the settings page's agent cards.
/// The <c>Flyout</c> element in the XAML only holds the picker content: it is moved into a <see cref="PickerPopup"/> that
/// lives in the overlay layer, which opens several times faster than a flyout that re-attaches its content on every click.
/// </summary>
public partial class ModelPickerView : UserControl
{
    private readonly PickerPopup picker;

    public ModelPickerView()
    {
        InitializeComponent();
        picker = Take();
    }

    /// <summary>The overlay popup behind the chip, for tests and the bench to open without a pointer.</summary>
    internal PickerPopup Picker => picker;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        picker.SetDataContext(DataContext);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Build the picker once the window has drawn its first frame, not in the middle of creating the content.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (TopLevel.GetTopLevel(this) is not null)
                {
                    picker.Warm();
                }
            },
            DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        picker.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private PickerPopup Take()
    {
        var chip = this.FindControl<Button>("Chip")!;
        var flyout = (Flyout)chip.Flyout!;
        var content = (Control)flyout.Content!;
        flyout.Content = null;
        chip.Flyout = null;
        return new PickerPopup(chip, content);
    }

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
