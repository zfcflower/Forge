using Avalonia.Controls;
using Forge.App.Workbench.Controls;

namespace Forge.App.Views;

/// <summary>
/// The frame of the code-built prompts: a <see cref="WindowShell"/> in a modal window, plus the two button tiers its footer
/// wears. Every prompt the shell raises (confirm, text, choose, pick, notice, handover, fork, install confirmation) is built
/// from here, so no dialog falls back to Fluent's unclassed button or to a body padding of its own — each shows one
/// brand-filled main action (`primary`) and the outlined light tier (`ghost`) for cancel and any secondary verb (see
/// src/Forge.App/SPEC.md, 「控件形态 › 按钮」 and 「独立窗口与浮层」).
/// </summary>
internal static class DialogFrame
{
    /// <summary>The modal frame: fixed width, height that follows the content, no resize and no taskbar entry.</summary>
    public static Window Create(
        string title,
        double width,
        Control body,
        WindowStartupLocation location = WindowStartupLocation.CenterOwner) =>
        Create(title, width, body, footer: null, location);

    /// <summary>The same frame with its footer band filled: the actions sit outside the scroll region.</summary>
    public static Window Create(
        string title,
        double width,
        Control body,
        Control? footer,
        WindowStartupLocation location = WindowStartupLocation.CenterOwner) => new()
    {
        Title = title,
        Width = width,
        MaxHeight = WindowShell.DialogMaxHeight,
        SizeToContent = SizeToContent.Height,
        CanResize = false,
        ShowInTaskbar = false,
        WindowDecorations = WindowDecorations.BorderOnly,
        ExtendClientAreaToDecorationsHint = true,
        ExtendClientAreaTitleBarHeightHint = -1,
        WindowStartupLocation = location,
        Content = new WindowShell
        {
            HeaderTitle = title,
            Body = body,
            BodyScrolls = true,
            Footer = footer,
        },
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
        var row = new StackPanel { Classes = { "footer-actions" } };
        row.Children.AddRange(buttons);
        return row;
    }
}
