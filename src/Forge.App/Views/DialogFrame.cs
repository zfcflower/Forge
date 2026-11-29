using Avalonia.Controls;
using Avalonia.Layout;

namespace Forge.App.Views;

/// <summary>
/// The footer of the code-built prompts: a titled <see cref="DialogWindow"/> and the two tiers its buttons wear. Every
/// prompt the shell raises (confirm, text, choose, pick, notice, handover, fork, install confirmation) is built from here,
/// so no dialog falls back to Fluent's unclassed button — each shows one brand-filled main action (`primary`) and the
/// outlined light tier (`ghost`) for cancel and any secondary verb (see src/Forge.App/SPEC.md, 「控件形态 › 按钮」).
/// </summary>
internal static class DialogFrame
{
    /// <summary>The modal frame: fixed width, height that follows the content.</summary>
    public static Window Create(
        string title,
        double width,
        Control content,
        WindowStartupLocation location = WindowStartupLocation.CenterOwner) => new DialogWindow
        {
            Title = title,
            Width = width,
            Content = content,
            WindowStartupLocation = location,
        };

    /// <summary>The dialog's main action: the brand fill, the one filled button a prompt gets. Enter answers it.</summary>
    public static Button Action(string text) => new()
    {
        Content = text,
        Classes = { "primary" },
        IsDefault = true,
    };

    /// <summary>Cancel, and any secondary verb beside the main action: the outlined light tier. Esc answers it.</summary>
    public static Button Cancel(string text) => new()
    {
        Content = text,
        Classes = { "ghost" },
        IsCancel = true,
    };

    /// <summary>The footer row: the buttons in the order given, right-aligned (a question: cancel, then confirm).</summary>
    public static StackPanel Row(params Control[] buttons)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        row.Children.AddRange(buttons);
        return row;
    }
}
