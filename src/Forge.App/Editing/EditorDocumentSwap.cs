using System.Runtime.CompilerServices;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;

namespace Forge.App.Editing;

/// <summary>
/// Keeps AvaloniaEdit 12.0.0's mouse selection state from going stale across the two events that leave it armed.
/// <para>Its <c>SelectionMouseHandler</c> re-runs the drag selection on every <c>ScrollOffsetChanged</c> while a drag is
/// pending, and <c>TextView.OnDocumentChanged</c> raises that event (<c>ClearScrollData</c>) while the old document's
/// visual lines are still live and the height tree is already gone. Swapping the document with the pointer down therefore
/// recurses ExtendSelectionToMouse → Caret.BringCaretToView → TextView.MakeVisible → TextView.SetScrollOffset until the
/// stack overflows (the 2026-12-26 crash) or the layout throws inside the half-swapped view.</para>
/// <para>It also resets its drag mode only on <c>PointerReleased</c> or <c>Detach</c>, so losing the pointer capture with
/// no release (focus taken elsewhere, a text drag-and-drop, the release landing outside) leaves it armed and every later
/// scroll drags the caret back to the stale mouse point.</para>
/// </summary>
internal static class EditorDocumentSwap
{
    private static readonly ConditionalWeakTable<TextArea, CaptureWatcher> Watchers = [];

    /// <summary>
    /// Replaces <paramref name="editor"/>'s document with an armed mouse selection detached for the swap: the nested
    /// input-handler collection calls <c>Detach</c> (which clears the drag mode and drops the ScrollOffsetChanged
    /// subscription) on removal and <c>Attach</c> on re-insertion, so no handler sees the half-swapped view and the
    /// re-entrancy guard of the parent handler keeps a nested swap from double-subscribing. MouseSelection is the last
    /// nested handler the default handler adds, so re-adding it after the assignment keeps the original order.
    /// </summary>
    public static void Assign(TextEditor editor, TextDocument? document)
    {
        ArgumentNullException.ThrowIfNull(editor);
        Watchers.GetValue(editor.TextArea, static area => new CaptureWatcher(area));
        var input = editor.TextArea.DefaultInputHandler;
        var handlers = input.NestedInputHandlers;
        if (!handlers.Remove(input.MouseSelection))
        {
            editor.Document = document;
            return;
        }

        try
        {
            editor.Document = document;
        }
        finally
        {
            handlers.Add(input.MouseSelection);
        }
    }

    /// <summary>Puts the selection handler back into its freshly attached state (drag mode cleared, event subscriptions fresh).</summary>
    private static void Reset(TextArea area)
    {
        var input = area.DefaultInputHandler;
        var handlers = input.NestedInputHandlers;
        if (handlers.Remove(input.MouseSelection))
        {
            handlers.Add(input.MouseSelection);
        }
    }

    /// <summary>
    /// Tracks the left button on the tunnel route so an ordinary release (which AvaloniaEdit follows with
    /// <c>ReleasePointerCapture</c>) is recorded before the capture-lost event arrives and never re-attaches the handler on
    /// a click; only a capture lost while the button is still down resets it.
    /// </summary>
    private sealed class CaptureWatcher
    {
        private readonly TextArea area;
        private bool pressed;

        public CaptureWatcher(TextArea area)
        {
            this.area = area;
            area.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            area.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            area.AddHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost, handledEventsToo: true);
        }

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e) =>
            pressed = e.GetCurrentPoint(area).Properties.IsLeftButtonPressed;

        private void OnPointerReleased(object? sender, PointerReleasedEventArgs e) => pressed = false;

        private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            if (!pressed)
            {
                return;
            }

            pressed = false;
            Reset(area);
        }
    }
}
