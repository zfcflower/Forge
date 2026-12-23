using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using AvaloniaEdit;
using Forge.Editor.Lsp;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using EditorDocument = AvaloniaEdit.Document.TextDocument;

namespace Forge.App.Editing;

/// <summary>
/// Draws the language server's inlay hints — parameter names and inferred types — inside the text of the visible lines.
/// <para>Each hint is a zero-document-length <see cref="VisualLineElement"/>: it adds width and a text run at its offset and
/// never becomes part of the document, so the caret, a selection, undo and a copy are unaffected. Offsets track document edits
/// in place until the next server response arrives, and the brush refreshes automatically when the theme changes.</para>
/// </summary>
internal sealed class EditorInlayHints : VisualLineElementGenerator, IDisposable
{
    private readonly TextEditor editor;
    private readonly EditorDocument document;
    private InlayHintLineIndex index = InlayHintLineIndex.Empty;
    private LiveHint[] liveHints = [];
    private int liveCount;
    private IBrush brush = Brushes.Gray;
    private IBrush typeBrush = Brushes.Gray;
    private ThemeVariant? brushVariant;
    // The line builder asks again at the same offset right after a zero-length element; returning the same offset twice would
    // never advance it, so the second construction at one offset on the same visual line is refused.
    private int constructedOffset = -1;
    private VisualLine? constructedVisualLine;
    private bool enabled = true;
    private bool disposed;

    public EditorInlayHints(TextEditor editor, EditorDocument document)
    {
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(document);
        this.editor = editor;
        this.document = document;
        this.document.Changed += OnDocumentChanged;
    }

    /// <summary>The index being drawn; the view's currently kept build.</summary>
    public InlayHintLineIndex Index => index;

    public bool Enabled => enabled;

    /// <summary>Publishes a new index and redraws what is on screen; the caller posts this to the UI thread.</summary>
    public void SetIndex(InlayHintLineIndex next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (ReferenceEquals(index, next))
        {
            return;
        }

        index = next;
        liveHints = Flatten(next);
        liveCount = liveHints.Length;
        constructedOffset = -1;
        constructedVisualLine = null;
        RefreshBrush();
        Redraw();
    }

    /// <summary>Turns the hints off without forgetting the index, so switching them back on is a redraw and not a refetch.</summary>
    public void SetEnabled(bool value)
    {
        if (disposed || enabled == value)
        {
            return;
        }

        enabled = value;
        constructedOffset = -1;
        constructedVisualLine = null;
        Redraw();
    }

    /// <summary>Drops the hints, e.g. when the language server goes away or the document is rebound.</summary>
    public void Clear() => SetIndex(InlayHintLineIndex.Empty);

    public override int GetFirstInterestedOffset(int startOffset)
    {
        if (!CanDraw(startOffset))
        {
            return -1;
        }

        var currentVisualLine = CurrentContext?.VisualLine;
        if (startOffset != constructedOffset || !ReferenceEquals(constructedVisualLine, currentVisualLine))
        {
            // A new construction pass starts at a different offset or on a new visual line — forward (next line),
            // backward (scroll-up), or a partial redraw starting at column 0 of the same line.
            constructedOffset = -1;
            constructedVisualLine = currentVisualLine;
        }

        var line = document.GetLineByOffset(Math.Min(startOffset, document.TextLength));
        var lineEnd = line.EndOffset;
        var pos = LowerBound(startOffset);
        while (pos < liveCount)
        {
            var offset = liveHints[pos].Offset;
            if (offset > lineEnd)
            {
                return -1;
            }

            if (offset >= startOffset && offset != constructedOffset)
            {
                return offset;
            }

            pos++;
        }

        return -1;
    }

    public override VisualLineElement? ConstructElement(int offset)
    {
        if (!CanDraw(offset) || offset == constructedOffset)
        {
            return null;
        }

        RefreshBrush();
        var pos = LowerBound(offset);
        if (pos < liveCount && liveHints[pos].Offset == offset)
        {
            constructedOffset = offset;
            constructedVisualLine = CurrentContext?.VisualLine;
            return new InlayHintElement(liveHints[pos].DisplayText, liveHints[pos].IsType ? typeBrush : brush);
        }

        return null;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        document.Changed -= OnDocumentChanged;
        index = InlayHintLineIndex.Empty;
        liveHints = [];
        liveCount = 0;
    }

    private void OnDocumentChanged(object? sender, DocumentChangeEventArgs e)
    {
        if (disposed || liveCount == 0)
        {
            return;
        }

        var start = LowerBound(e.Offset);
        if (start == liveCount)
        {
            return;
        }

        var delta = e.InsertionLength - e.RemovalLength;
        var removedEnd = e.Offset + e.RemovalLength;
        var kept = start;
        for (var i = start; i < liveCount; i++)
        {
            var entry = liveHints[i];
            var offset = entry.Offset;
            if (offset > removedEnd)
            {
                offset += delta;
            }
            else if (offset >= e.Offset)
            {
                if (e.RemovalLength > 0)
                {
                    continue;
                }

                offset += e.InsertionLength;
            }

            if (offset < 0 || offset > document.TextLength)
            {
                continue;
            }

            // Preserve unique sorted offsets: if two hints collapsed onto the same offset, keep the first.
            if (kept > 0 && liveHints[kept - 1].Offset == offset)
            {
                continue;
            }

            liveHints[kept++] = new LiveHint(offset, entry.DisplayText, entry.IsType);
        }

        liveCount = kept;
        constructedOffset = -1;
        constructedVisualLine = null;
    }

    private static LiveHint[] Flatten(InlayHintLineIndex next)
    {
        if (next.IsEmpty)
        {
            return [];
        }

        var result = new LiveHint[next.HintCount];
        var index = 0;
        var sorted = true;
        var prevOffset = int.MinValue;
        for (var line = 0; line < next.LineCount; line++)
        {
            foreach (var hint in next.GetLine(line))
            {
                if (hint.Offset < prevOffset)
                {
                    sorted = false;
                }

                prevOffset = hint.Offset;
                result[index++] = new LiveHint(hint.Offset, Format(hint), hint.Kind == InlayHintKind.Type);
            }
        }

        if (index != result.Length)
        {
            Array.Resize(ref result, index);
        }

        if (!sorted)
        {
            Array.Sort(result, static (left, right) => left.Offset.CompareTo(right.Offset));
        }

        return result;
    }

    private int LowerBound(int target)
    {
        var lo = 0;
        var hi = liveCount;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (liveHints[mid].Offset < target)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private void RefreshBrush()
    {
        var variant = editor.ActualThemeVariant;
        if (brushVariant == variant)
        {
            return;
        }

        brushVariant = variant;
        brush = EditorOptionsApplier.Brush(editor, variant, "TextMutedBrush") ?? Brushes.Gray;
        typeBrush = EditorOptionsApplier.Brush(editor, variant, "TextSecondaryBrush") ?? brush;
    }

    private bool CanDraw(int offset) =>
        !disposed && enabled && liveCount > 0 && offset >= 0 && offset <= document.TextLength;

    private void Redraw()
    {
        if (editor.TextArea.TextView is { } view)
        {
            view.Redraw();
        }
    }

    /// <summary>The label with the padding the server asked for, as the text run that is drawn.</summary>
    private static string Format(EditorInlayHint hint) => (hint.PaddingLeft, hint.PaddingRight) switch
    {
        (false, false) => hint.Label,
        (true, false) => " " + hint.Label,
        (false, true) => hint.Label + " ",
        (true, true) => string.Concat(" ", hint.Label, " "),
    };

    private readonly record struct LiveHint(int Offset, string DisplayText, bool IsType);

    /// <summary>One hint's text, in the muted colour so it reads as an annotation and not as code.</summary>
    private sealed class InlayHintElement(string text, IBrush brush) : VisualLineElement(text.Length, 0)
    {
        public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context)
        {
            TextRunProperties?.SetForegroundBrush(brush);
            return new TextCharacters(text.AsMemory(), TextRunProperties!);
        }
    }
}
