using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using AvaloniaEdit;
using Forge.Editor.Lsp;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using EditorDocument = AvaloniaEdit.Document.TextDocument;

namespace Forge.App.Editing;

internal readonly record struct InlayHintHoverKey(int Offset, int PartIndex, string Text);

internal readonly record struct InlayHintHit(
    int Offset,
    int PartIndex,
    string Text,
    string? Tooltip,
    EditorLspDefinitionTarget? Target,
    InlayHintKind? Kind,
    string HintLabel,
    Rect VisualRect)
{
    public InlayHintHoverKey Key => new(Offset, PartIndex, Text);
}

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
    private readonly List<CachedLineSpan> cachedLines = [];
    private readonly List<CachedPartRect> cachedRects = [];
    private InlayHintLineIndex index = InlayHintLineIndex.Empty;
    private LiveHint[] liveHints = [];
    private int liveCount;
    private double cachedMinY = double.PositiveInfinity;
    private double cachedMaxY = double.NegativeInfinity;
    private bool hitCacheValid;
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
        this.editor.TextArea.TextView.VisualLinesChanged += OnVisualLinesChanged;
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
        hitCacheValid = false;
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
        hitCacheValid = false;
        Redraw();
    }

    /// <summary>Drops the hints, e.g. when the language server goes away or the document is rebound.</summary>
    public void Clear() => SetIndex(InlayHintLineIndex.Empty);

    public bool HitTest(Point documentPoint, out InlayHintHit hit)
    {
        hit = default;
        if (disposed || !enabled || liveCount == 0)
        {
            return false;
        }

        EnsureHitCache();
        if (!hitCacheValid || cachedLines.Count == 0 || documentPoint.Y < cachedMinY || documentPoint.Y > cachedMaxY)
        {
            return false;
        }

        var lo = 0;
        var hi = cachedLines.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var line = cachedLines[mid];
            if (documentPoint.Y < line.Top)
            {
                hi = mid - 1;
            }
            else if (documentPoint.Y > line.Bottom)
            {
                lo = mid + 1;
            }
            else
            {
                var end = line.StartIndex + line.Count;
                for (var i = line.StartIndex; i < end; i++)
                {
                    var r = cachedRects[i];
                    if (documentPoint.X >= r.Left && documentPoint.X < r.Right &&
                        documentPoint.Y >= r.Top && documentPoint.Y <= r.Bottom)
                    {
                        hit = new InlayHintHit(
                            r.Offset,
                            r.PartIndex,
                            r.Text,
                            r.Tooltip,
                            r.Target,
                            r.Kind,
                            r.HintLabel,
                            new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
                        return true;
                    }
                }

                return false;
            }
        }

        return false;
    }

    internal bool TryGetHintRect(int offset, int partIndex, out Rect visualRect)
    {
        visualRect = default;
        if (disposed || !enabled || liveCount == 0)
        {
            return false;
        }

        EnsureHitCache();
        if (!hitCacheValid)
        {
            return false;
        }

        for (var i = 0; i < cachedRects.Count; i++)
        {
            var r = cachedRects[i];
            if (r.Offset == offset && r.PartIndex == partIndex)
            {
                visualRect = new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                return true;
            }
        }

        return false;
    }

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
            var entry = liveHints[pos];
            return new InlayHintElement(entry.DisplayText, entry.IsType ? typeBrush : brush, entry.Source);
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
        editor.TextArea.TextView.VisualLinesChanged -= OnVisualLinesChanged;
        index = InlayHintLineIndex.Empty;
        liveHints = [];
        liveCount = 0;
        cachedLines.Clear();
        cachedRects.Clear();
        hitCacheValid = false;
    }

    private void OnVisualLinesChanged(object? sender, EventArgs e) => hitCacheValid = false;

    private void EnsureHitCache()
    {
        if (hitCacheValid)
        {
            return;
        }

        RebuildHitCache();
    }

    private void RebuildHitCache()
    {
        cachedLines.Clear();
        cachedRects.Clear();
        cachedMinY = double.PositiveInfinity;
        cachedMaxY = double.NegativeInfinity;

        var textView = editor.TextArea.TextView;
        if (disposed || !enabled || liveCount == 0 || !textView.VisualLinesValid)
        {
            return;
        }

        var visualLines = textView.VisualLines;
        for (var l = 0; l < visualLines.Count; l++)
        {
            var visualLine = visualLines[l];
            var elements = visualLine.Elements;
            var lineStartIndex = cachedRects.Count;
            for (var e = 0; e < elements.Count; e++)
            {
                if (elements[e] is not InlayHintElement element)
                {
                    continue;
                }

                var source = element.Source;
                var offset = visualLine.StartOffset + element.RelativeTextOffset;
                var col = element.VisualColumn + (source.PaddingLeft ? 1 : 0);
                var maxCol = element.VisualColumn + element.VisualLength - (source.PaddingRight ? 1 : 0);
                if (maxCol <= col)
                {
                    continue;
                }

                if (source.Parts is { Count: > 0 } parts)
                {
                    for (var p = 0; p < parts.Count; p++)
                    {
                        var part = parts[p];
                        var partStart = col;
                        var partEnd = Math.Min(col + part.Text.Length, maxCol);
                        col = partEnd;
                        AppendPartRects(visualLine, partStart, partEnd, offset, p, part.Text, part.Tooltip, part.Target, source.Kind, source.Label);
                        if (col >= maxCol)
                        {
                            break;
                        }
                    }
                }
                else
                {
                    var partEnd = Math.Min(col + source.Label.Length, maxCol);
                    AppendPartRects(visualLine, col, partEnd, offset, 0, source.Label, source.Tooltip, null, source.Kind, source.Label);
                }
            }

            var lineRectCount = cachedRects.Count - lineStartIndex;
            if (lineRectCount > 0)
            {
                var top = visualLine.VisualTop;
                var bottom = top + visualLine.Height;
                cachedLines.Add(new CachedLineSpan(top, bottom, lineStartIndex, lineRectCount));
                if (top < cachedMinY)
                {
                    cachedMinY = top;
                }

                if (bottom > cachedMaxY)
                {
                    cachedMaxY = bottom;
                }
            }
        }

        hitCacheValid = true;
    }

    private void AppendPartRects(
        VisualLine visualLine,
        int startCol,
        int endCol,
        int offset,
        int partIndex,
        string text,
        string? tooltip,
        EditorLspDefinitionTarget? target,
        InlayHintKind? kind,
        string hintLabel)
    {
        if (endCol <= startCol)
        {
            return;
        }

        var textLines = visualLine.TextLines;
        for (var i = 0; i < textLines.Count; i++)
        {
            var textLine = textLines[i];
            var lineStart = visualLine.GetTextLineVisualStartColumn(textLine);
            var lineEnd = lineStart + textLine.Length;
            var segStart = Math.Max(startCol, lineStart);
            var segEnd = Math.Min(endCol, lineEnd);
            if (segEnd <= segStart)
            {
                continue;
            }

            var x1 = visualLine.GetTextLineVisualXPosition(textLine, segStart);
            var x2 = visualLine.GetTextLineVisualXPosition(textLine, segEnd);
            var top = visualLine.GetTextLineVisualYPosition(textLine, VisualYPosition.LineTop);
            var bottom = visualLine.GetTextLineVisualYPosition(textLine, VisualYPosition.LineBottom);
            var left = Math.Min(x1, x2);
            var right = Math.Max(x1, x2);
            if (right > left && bottom > top)
            {
                cachedRects.Add(new CachedPartRect(left, top, right, bottom, offset, partIndex, text, tooltip, target, kind, hintLabel));
            }
        }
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

            liveHints[kept++] = entry with { Offset = offset };
        }

        if (kept < liveCount)
        {
            Array.Clear(liveHints, kept, liveCount - kept);
        }

        liveCount = kept;
        constructedOffset = -1;
        constructedVisualLine = null;
        hitCacheValid = false;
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
                result[index++] = new LiveHint(hint.Offset, Format(hint), hint.Kind == InlayHintKind.Type, hint);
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

    private readonly record struct LiveHint(int Offset, string DisplayText, bool IsType, EditorInlayHint Source);

    private readonly record struct CachedLineSpan(double Top, double Bottom, int StartIndex, int Count);

    private readonly record struct CachedPartRect(
        double Left,
        double Top,
        double Right,
        double Bottom,
        int Offset,
        int PartIndex,
        string Text,
        string? Tooltip,
        EditorLspDefinitionTarget? Target,
        InlayHintKind? Kind,
        string HintLabel);

    /// <summary>One hint's text, in the muted colour so it reads as an annotation and not as code.</summary>
    private sealed class InlayHintElement(string text, IBrush brush, EditorInlayHint source) : VisualLineElement(text.Length, 0)
    {
        public EditorInlayHint Source => source;

        public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context)
        {
            TextRunProperties?.SetForegroundBrush(brush);
            return new TextCharacters(text.AsMemory(), TextRunProperties!);
        }
    }
}
