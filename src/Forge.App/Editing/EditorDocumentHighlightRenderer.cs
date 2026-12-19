using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace Forge.App.Editing;

/// <summary>
/// Paints the other occurrences of the symbol under the caret. The ranges are document segments, so they follow edits until
/// the next answer replaces them.
/// </summary>
internal sealed class EditorDocumentHighlightRenderer : IBackgroundRenderer, IDisposable
{
    private const int MaxSegmentsPerFrame = 400;
    private readonly TextDocument document;
    private readonly TextSegmentCollection<TextSegment> segments;
    private readonly List<Rect> cachedRects = [];
    private IBrush? brush;
    private ThemeVariant? brushVariant;
    private ITextSourceVersion? cachedDocVersion;
    private int highlightVersion;
    private int cachedHighlightVersion = -1;
    private int cachedViewStart = -1;
    private int cachedViewEnd = -1;
    private int cachedVisualLineCount = -1;
    private double cachedTopY = double.NaN;
    private Vector cachedScrollOffset;
    private bool cacheValid;

    public EditorDocumentHighlightRenderer(TextDocument document)
    {
        this.document = document;
        segments = new TextSegmentCollection<TextSegment>(document);
    }

    public KnownLayer Layer => KnownLayer.Selection;

    public bool HasHighlights => segments.Count > 0;

    public void Set(IReadOnlyList<(int Start, int End)> ranges)
    {
        segments.Clear();
        foreach (var (start, end) in ranges)
        {
            if (start >= 0 && end > start && end <= document.TextLength)
            {
                segments.Add(new TextSegment { StartOffset = start, EndOffset = end });
            }
        }

        highlightVersion++;
        cacheValid = false;
    }

    public void Clear()
    {
        segments.Clear();
        highlightVersion++;
        cacheValid = false;
        cachedRects.Clear();
    }

    /// <summary>Whether the caret is still on one of the highlighted occurrences (then the highlights are still about its symbol).</summary>
    public bool Covers(int offset) => segments.FindSegmentsContaining(offset).Count > 0 || (offset > 0 && segments.FindSegmentsContaining(offset - 1).Count > 0);

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (segments.Count == 0 || !textView.VisualLinesValid || textView.VisualLines.Count == 0)
        {
            return;
        }

        if (brush is null || brushVariant != textView.ActualThemeVariant)
        {
            brush = CreateBrush(textView);
            brushVariant = textView.ActualThemeVariant;
        }

        if (brush is null)
        {
            return;
        }

        var lines = textView.VisualLines;
        var viewStart = lines[0].FirstDocumentLine.Offset;
        var viewEnd = lines[^1].LastDocumentLine.EndOffset;
        var topY = lines[0].VisualTop;
        var scrollOffset = textView.ScrollOffset;
        var docVersion = document.Version;
        if (!cacheValid
            || cachedHighlightVersion != highlightVersion
            || cachedViewStart != viewStart
            || cachedViewEnd != viewEnd
            || cachedVisualLineCount != lines.Count
            || cachedTopY != topY
            || cachedScrollOffset != scrollOffset
            || cachedDocVersion is null
            || docVersion.CompareAge(cachedDocVersion) != 0)
        {
            cachedRects.Clear();
            var drawn = 0;
            foreach (var segment in segments.FindOverlappingSegments(viewStart, viewEnd - viewStart))
            {
                foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
                {
                    cachedRects.Add(rect);
                    if (++drawn >= MaxSegmentsPerFrame)
                    {
                        break;
                    }
                }

                if (drawn >= MaxSegmentsPerFrame)
                {
                    break;
                }
            }

            cachedDocVersion = docVersion;
            cachedHighlightVersion = highlightVersion;
            cachedViewStart = viewStart;
            cachedViewEnd = viewEnd;
            cachedVisualLineCount = lines.Count;
            cachedTopY = topY;
            cachedScrollOffset = scrollOffset;
            cacheValid = true;
        }

        for (var i = 0; i < cachedRects.Count; i++)
        {
            drawingContext.DrawRectangle(brush, null, cachedRects[i], 2, 2);
        }
    }

    public void Dispose()
    {
        segments.Clear();
        segments.Disconnect(document);
        cachedRects.Clear();
        cacheValid = false;
    }

    /// <summary>A faint tint of the muted text colour: visible on both themes without competing with the selection.</summary>
    private static IBrush? CreateBrush(TextView textView) =>
        textView.TryFindResource("TextMutedBrush", textView.ActualThemeVariant, out var resource) && resource is ISolidColorBrush solid
            ? new ImmutableSolidColorBrush(solid.Color, 0.22)
            : null;
}
