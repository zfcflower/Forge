using System.Runtime.CompilerServices;
using Avalonia;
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
/// no release (focus taken elsewhere, the release landing outside) leaves it armed and every later scroll drags the caret
/// back to the stale mouse point.</para>
/// </summary>
internal static class EditorDocumentSwap
{
    private static readonly ConditionalWeakTable<TextArea, CaptureWatcher> Watchers = [];

    /// <summary>
    /// Replaces <paramref name="editor"/>'s document with an armed mouse selection detached for the swap: removing
    /// MouseSelection from the nested input handlers calls <c>Detach</c> (which clears the drag mode and drops the
    /// ScrollOffsetChanged subscription) and re-inserting calls <c>Attach</c>, so no handler sees the half-swapped view.
    /// A nested <see cref="Assign"/> during the assignment finds MouseSelection already removed (the removal returns
    /// false) and only assigns, so the outer call re-inserts it once; the parent handler's <c>Attach</c> would throw on a
    /// second attach. MouseSelection is the last nested handler the default handler adds, so re-adding it after the
    /// assignment keeps the original order.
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
    /// Resets the selection handler when capture is lost with the left button still down, except for a press inside the
    /// current selection: that press is AvaloniaEdit's own text drag-and-drop, which releases the pointer capture in
    /// <c>StartDrag</c> while the button is still down, and resetting there clears its Drag mode so a drop back onto the
    /// selection inserts a copy instead of doing nothing. State is kept per pointer id so another pointer's press or
    /// release cannot mask or fake the mouse's. An ordinary release reaches the tunnel handler before the capture-lost
    /// event that follows it, so a plain click never resets the handler.
    /// </summary>
    private sealed class CaptureWatcher
    {
        private readonly TextArea area;
        private readonly HashSet<int> pressed = [];
        private readonly HashSet<int> dragCandidates = [];

        public CaptureWatcher(TextArea area)
        {
            this.area = area;
            area.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            area.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            area.AddHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost, handledEventsToo: true);
        }

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            var id = e.Pointer.Id;

            // Only a fresh left press starts tracking: a second button pressed while the left one is held, or a
            // non-left press, must neither start a drag candidate nor overwrite the left press.
            if (pressed.Contains(id) || !e.GetCurrentPoint(area).Properties.IsLeftButtonPressed)
            {
                return;
            }

            pressed.Add(id);
            if (IsDragCandidate(e))
            {
                dragCandidates.Add(id);
            }
        }

        private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            // Releasing another button while the left one is still held is not the left button's release.
            if (e.GetCurrentPoint(area).Properties.IsLeftButtonPressed)
            {
                return;
            }

            pressed.Remove(e.Pointer.Id);
            dragCandidates.Remove(e.Pointer.Id);
        }

        private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            var id = e.Pointer.Id;
            var wasDown = pressed.Remove(id);
            var dragCandidate = dragCandidates.Remove(id);
            if (wasDown && !dragCandidate && pressed.Count == 0)
            {
                Reset(area);
            }
        }

        /// <summary>
        /// Whether this press is the one SelectionMouseHandler turns into a text drag-and-drop (its PossibleDragStart
        /// precondition): drag-and-drop enabled, a single click without Shift, a non-empty selection and the press landing
        /// inside it. The offset is resolved the way its own GetOffsetFromMousePosition does, from the public
        /// TextView/VisualLine API.
        /// </summary>
        private bool IsDragCandidate(PointerPressedEventArgs e)
        {
            if (!area.Options.EnableTextDragDrop || e.ClickCount != 1 || e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                || area.Selection.IsEmpty || area.TextView.DocumentHeight == 0)
            {
                return false;
            }

            var offset = OffsetAt(e.GetPosition(area.TextView));
            return offset >= 0 && area.Selection.Contains(offset);
        }

        private int OffsetAt(Point point)
        {
            var textView = area.TextView;
            point = new Point(point.X, Math.Clamp(point.Y, 0, textView.Bounds.Height));
            point += textView.ScrollOffset;
            if (point.Y >= textView.DocumentHeight)
            {
                point = new Point(point.X, textView.DocumentHeight - 0.01);
            }

            var line = textView.GetVisualLineFromVisualTop(point.Y);
            if (line is null || line.TextLines is null)
            {
                return -1;
            }

            var column = line.GetVisualColumn(point, area.Selection.EnableVirtualSpace);
            return line.GetRelativeOffset(column) + line.FirstDocumentLine.Offset;
        }
    }
}
