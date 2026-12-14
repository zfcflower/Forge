using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Forge.Editor.Lsp;

namespace Forge.App.Editing;

/// <summary>Draws diagnostics only for visible lines; document segments follow edits.</summary>
internal sealed class EditorLspDiagnosticRenderer : IBackgroundRenderer, IDisposable
{
    private const int MaxSegmentsPerFrame = 400;
    private readonly TextDocument document;
    private readonly TextSegmentCollection<Marker> markers;
    private readonly Pen?[] pens = new Pen?[5];
    private readonly StreamGeometry?[] batchGeometries = new StreamGeometry?[5];
    private readonly StreamGeometryContext?[] batchContexts = new StreamGeometryContext?[5];
    private Avalonia.Styling.ThemeVariant? cachedTheme;

    public EditorLspDiagnosticRenderer(TextDocument document)
    {
        this.document = document;
        markers = new TextSegmentCollection<Marker>(document);
    }

    public KnownLayer Layer => KnownLayer.Selection;

    public void SetDiagnostics(EditorLspDiagnosticSet set)
    {
        markers.Clear();
        foreach (var item in set.Items)
        {
            if (item.Start >= 0 && item.End > item.Start && item.End <= document.TextLength)
            {
                markers.Add(new Marker(item));
            }
        }
    }

    public void Clear() => markers.Clear();

    public IReadOnlyList<EditorLspDiagnostic> FindAt(int offset)
    {
        var found = markers.FindSegmentsContaining(offset);
        if (found.Count == 0)
        {
            return [];
        }

        return [.. found
            .Select(static marker => marker.Diagnostic with { Start = marker.StartOffset, End = marker.EndOffset })
            .OrderBy(static diagnostic => (int)diagnostic.Severity)];
    }

    /// <summary>Every diagnostic whose range touches <paramref name="line"/> (1-based); used when the pointer is on the
    /// end-of-line badge rather than on the squiggled text.</summary>
    public IReadOnlyList<EditorLspDiagnostic> FindOnLine(int line)
    {
        if (markers.Count == 0 || line < 1 || line > document.LineCount)
        {
            return [];
        }

        var start = document.GetLineByNumber(line).Offset;
        var end = document.GetLineByNumber(line).EndOffset;
        var found = markers.FindOverlappingSegments(start, Math.Max(end - start, 0));
        if (found.Count == 0)
        {
            return [];
        }

        return [.. found
            .Select(static marker => marker.Diagnostic with { Start = marker.StartOffset, End = marker.EndOffset })
            .OrderBy(static diagnostic => (int)diagnostic.Severity)];
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (markers.Count == 0 || !textView.VisualLinesValid || textView.VisualLines.Count == 0)
        {
            return;
        }

        var lines = textView.VisualLines;
        var viewStart = lines[0].FirstDocumentLine.Offset;
        var viewEnd = lines[^1].LastDocumentLine.EndOffset;
        var theme = textView.ActualThemeVariant;
        if (!Equals(cachedTheme, theme))
        {
            cachedTheme = theme;
            Array.Clear(pens);
        }

        var drawn = 0;
        Array.Clear(batchContexts);
        try
        {
            foreach (var marker in markers.FindOverlappingSegments(viewStart, viewEnd - viewStart))
            {
                var slot = (int)marker.Diagnostic.Severity;
                var pen = PenFor(textView, theme, slot, marker.Diagnostic.Severity);
                if (pen is null)
                {
                    continue;
                }

                var context = batchContexts[slot];
                if (context is null)
                {
                    var geometry = new StreamGeometry();
                    batchGeometries[slot] = geometry;
                    context = geometry.Open();
                    batchContexts[slot] = context;
                }

                foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, marker, false))
                {
                    AppendSquiggle(context, Math.Max(rect.Left, 0), Math.Min(rect.Right, textView.Bounds.Width), rect.Bottom - 2);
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

            for (var slot = 0; slot < batchContexts.Length; slot++)
            {
                if (batchContexts[slot] is { } context)
                {
                    context.Dispose();
                    batchContexts[slot] = null;
                    drawingContext.DrawGeometry(null, pens[slot]!, batchGeometries[slot]!);
                    batchGeometries[slot] = null;
                }
            }
        }
        finally
        {
            for (var slot = 0; slot < batchContexts.Length; slot++)
            {
                batchContexts[slot]?.Dispose();
                batchContexts[slot] = null;
                batchGeometries[slot] = null;
            }
        }
    }

    public void Dispose()
    {
        markers.Clear();
        markers.Disconnect(document);
    }

    private Pen? PenFor(TextView textView, Avalonia.Styling.ThemeVariant? theme, int slot, DiagnosticSeverity severity)
    {
        if ((uint)slot >= (uint)pens.Length)
        {
            return null;
        }

        if (pens[slot] is { } cached)
        {
            return cached;
        }

        var key = severity switch
        {
            DiagnosticSeverity.Error => "StatusErrorBrush",
            DiagnosticSeverity.Warning => "StatusWarningBrush",
            DiagnosticSeverity.Information => "StatusInfoBrush",
            _ => "TextMutedBrush",
        };
        if (!textView.TryFindResource(key, theme, out var resource) || resource is not IBrush brush)
        {
            return null;
        }

        return pens[slot] = new Pen(brush, 1);
    }

    private static void AppendSquiggle(StreamGeometryContext figure, double left, double right, double y)
    {
        if (right <= left)
        {
            return;
        }

        figure.BeginFigure(new Point(left, y), false);
        var x = left;
        var down = true;
        while (x < right)
        {
            x = Math.Min(x + 2, right);
            figure.LineTo(new Point(x, down ? y + 1.5 : y));
            down = !down;
        }

        figure.EndFigure(false);
    }

    private sealed class Marker : TextSegment
    {
        public Marker(EditorLspDiagnostic diagnostic)
        {
            Diagnostic = diagnostic;
            StartOffset = diagnostic.Start;
            Length = diagnostic.End - diagnostic.Start;
        }

        public EditorLspDiagnostic Diagnostic { get; }
    }
}
