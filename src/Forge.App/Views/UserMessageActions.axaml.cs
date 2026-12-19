using Avalonia.Controls;
using Avalonia.Interactivity;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The icon buttons under a user bubble, shown while the bubble is hovered: Copy (clipboard, with the copy tick), Fork
/// from here and Undo / Revert to here. The model owns the action commands and labels; this control only writes the copy
/// to the clipboard and reports its tick.
/// </summary>
public partial class UserMessageActions : UserControl
{
    public UserMessageActions()
    {
        InitializeComponent();
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not UserMessageViewModel { HasText: true } message)
        {
            return;
        }

        if (await ClipboardText.CopyAsync(this, message.Text))
        {
            message.MarkCopied();
        }
    }
}
