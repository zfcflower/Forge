using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace Forge.App.Editing;

/// <summary>
/// The light bulb next to the caret line: it appears while the language server has code actions for the caret and is the
/// clickable half of the feature (Ctrl+. is the keyboard half). The margin always holds its width — only the bulb's drawing
/// and its pointer cue come and go — because a strip that re-measured itself would move the text sideways under the caret.
/// </summary>
internal sealed class EditorCodeActionMargin : AbstractMargin
{
    private const double Strip = 18;

    /// <summary>The pointer cue over the strip: the bulb, or the plain arrow when there is nothing to offer.</summary>
    internal static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    internal static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);

    private readonly TextEditor editor;
    private IBrush brush = Brushes.SlateBlue;
    private Avalonia.Styling.ThemeVariant? brushVariant;
    private bool hasActions;
    private int caretLine = 1;

    public EditorCodeActionMargin(TextEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        this.editor = editor;
        Cursor = ArrowCursor;
    }

    /// <summary>Raised when the bulb is clicked; the view then opens the action list.</summary>
    public event EventHandler? Requested;

    public bool HasActions => hasActions;

    /// <summary>The 1-based document line whose actions the bulb stands for.</summary>
    public int CaretLine => caretLine;

    /// <summary>Shows or hides the bulb. The margin keeps its width either way: a margin that appeared and disappeared with the
    /// bulb would shift the whole text area sideways on every caret move onto a line with actions.</summary>
    public void SetActions(bool value)
    {
        if (hasActions == value)
        {
            return;
        }

        hasActions = value;
        RefreshBrush();
        // The whole strip is the click target, so it carries the pointer's cue rather than only the 7 DIP of the bulb.
        Cursor = value ? HandCursor : ArrowCursor;
        InvalidateVisual();
    }

    private void RefreshBrush()
    {
        var variant = editor.ActualThemeVariant;
        if (Equals(brushVariant, variant))
        {
            return;
        }

        brushVariant = variant;
        brush = EditorOptionsApplier.Brush(editor, variant, "BrandActionBrush") ?? Brushes.SlateBlue;
    }

    /// <summary>Moves the bulb to the caret's line; the caret line is the only line that can show one.</summary>
    public void SetCaretLine(int line)
    {
        if (caretLine == line)
        {
            return;
        }

        caretLine = line;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(Strip, 0);

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView is not null)
        {
            oldTextView.VisualLinesChanged -= OnViewChanged;
            oldTextView.ScrollOffsetChanged -= OnViewChanged;
        }

        if (newTextView is not null)
        {
            newTextView.VisualLinesChanged += OnViewChanged;
            newTextView.ScrollOffsetChanged += OnViewChanged;
        }

        base.OnTextViewChanged(oldTextView, newTextView);
    }

    public override void Render(DrawingContext context)
    {
        var textView = TextView;
        if (!hasActions || textView is null || !textView.VisualLinesValid || textView.VisualLines.Count == 0)
        {
            return;
        }

        RefreshBrush();

        var scroll = textView.ScrollOffset.Y;
        var height = textView.DefaultLineHeight;
        foreach (var line in textView.VisualLines)
        {
            if (caretLine < line.FirstDocumentLine.LineNumber || caretLine > line.LastDocumentLine.LineNumber)
            {
                continue;
            }

            var center = new Point(Strip / 2, line.VisualTop - scroll + height / 2);
            // A bulb drawn as geometry rather than a glyph: no font dependency, and it is legible at 7 DIP.
            context.DrawEllipse(brush, null, new Point(center.X, center.Y - 1.5), 3.2, 3.2);
            context.DrawRectangle(brush, null, new Rect(center.X - 2, center.Y + 2.2, 4, 1.6));
            context.DrawRectangle(brush, null, new Rect(center.X - 1.2, center.Y + 4.2, 2.4, 1.2));
            return;
        }
    }

    protected override void OnPointerPressed(Avalonia.Input.PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!hasActions || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        Requested?.Invoke(this, EventArgs.Empty);
    }

    private void OnViewChanged(object? sender, EventArgs e)
    {
        if (hasActions)
        {
            InvalidateVisual();
        }
    }
}
