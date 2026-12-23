using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Forge.Editor.Lsp;

namespace Forge.App.Editing;

/// <summary>Draws diagnostics only for visible lines; document segments follow edits.</summary>
internal sealed class EditorLspDiagnosticRenderer : IBackgroundRenderer, IDisposable
{
    private const int MaxSegmentsPerFrame = 400;
    private static readonly Comparison<EditorLspDiagnostic> SeverityComparison = static (a, b) => ((int)a.Severity).CompareTo((int)b.Severity);
    private readonly TextDocument document;
    private readonly TextSegmentCollection<Marker> markers;
    private readonly IPen?[] pens = new IPen?[5];
    private readonly StreamGeometry?[] batchGeometries = new StreamGeometry?[5];
    private readonly StreamGeometryContext?[] batchContexts = new StreamGeometryContext?[5];
    private Avalonia.Styling.ThemeVariant? cachedTheme;
    private ITextSourceVersion? cachedDocVersion;
    private int diagnosticsVersion;
    private int cachedDiagVersion = -1;
    private int cachedViewStart = -1;
    private int cachedViewEnd = -1;
    private int cachedVisualLineCount = -1;
    private double cachedTopY = double.NaN;
    private double cachedWidth = double.NaN;
    private Vector cachedScrollOffset;
    private bool cacheValid;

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

        diagnosticsVersion++;
        cacheValid = false;
    }

    public void Clear()
    {
        markers.Clear();
        diagnosticsVersion++;
        cacheValid = false;
        Array.Clear(batchGeometries);
    }

    public IReadOnlyList<EditorLspDiagnostic> FindAt(int offset) => ToSortedDiagnostics(markers.FindSegmentsContaining(offset));

    /// <summary>Every diagnostic whose range touches <paramref name="line"/> (1-based); used when the pointer is on the
    /// end-of-line badge rather than on the squiggled text.</summary>
    public IReadOnlyList<EditorLspDiagnostic> FindOnLine(int line)
    {
        if (markers.Count == 0 || line < 1 || line > document.LineCount)
        {
            return [];
        }

        var docLine = document.GetLineByNumber(line);
        var start = docLine.Offset;
        var end = docLine.EndOffset;
        return ToSortedDiagnostics(markers.FindOverlappingSegments(start, Math.Max(end - start, 0)));
    }

    private static EditorLspDiagnostic[] ToSortedDiagnostics(System.Collections.ObjectModel.ReadOnlyCollection<Marker> found)
    {
        var count = found.Count;
        if (count == 0)
        {
            return [];
        }

        var result = new EditorLspDiagnostic[count];
        for (var i = 0; i < count; i++)
        {
            var marker = found[i];
            result[i] = marker.Diagnostic with { Start = marker.StartOffset, End = marker.EndOffset };
        }

        if (count > 1)
        {
            Array.Sort(result, SeverityComparison);
        }

        return result;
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
        var topY = lines[0].VisualTop;
        var width = textView.Bounds.Width;
        var scrollOffset = textView.ScrollOffset;
        var theme = textView.ActualThemeVariant;
        if (!Equals(cachedTheme, theme))
        {
            cachedTheme = theme;
            Array.Clear(pens);
            cacheValid = false;
        }

        var docVersion = document.Version;
        if (!cacheValid
            || cachedDiagVersion != diagnosticsVersion
            || cachedViewStart != viewStart
            || cachedViewEnd != viewEnd
            || cachedVisualLineCount != lines.Count
            || cachedTopY != topY
            || cachedWidth != width
            || cachedScrollOffset != scrollOffset
            || cachedDocVersion is null
            || docVersion.CompareAge(cachedDocVersion) != 0)
        {
            Array.Clear(batchGeometries);
            Array.Clear(batchContexts);
            var drawn = 0;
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
                        AppendSquiggle(context, Math.Max(rect.Left, 0), Math.Min(rect.Right, width), rect.Bottom - 2);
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
                    batchContexts[slot]?.Dispose();
                    batchContexts[slot] = null;
                }

                cachedDocVersion = docVersion;
                cachedDiagVersion = diagnosticsVersion;
                cachedViewStart = viewStart;
                cachedViewEnd = viewEnd;
                cachedVisualLineCount = lines.Count;
                cachedTopY = topY;
                cachedWidth = width;
                cachedScrollOffset = scrollOffset;
                cacheValid = true;
            }
            catch
            {
                for (var slot = 0; slot < batchContexts.Length; slot++)
                {
                    batchContexts[slot]?.Dispose();
                    batchContexts[slot] = null;
                    batchGeometries[slot] = null;
                }

                cacheValid = false;
                throw;
            }
        }

        for (var slot = 0; slot < batchGeometries.Length; slot++)
        {
            if (batchGeometries[slot] is { } geometry && pens[slot] is { } pen)
            {
                drawingContext.DrawGeometry(null, pen, geometry);
            }
        }
    }

    public void Dispose()
    {
        markers.Clear();
        markers.Disconnect(document);
        Array.Clear(batchGeometries);
        cacheValid = false;
    }

    private IPen? PenFor(TextView textView, Avalonia.Styling.ThemeVariant? theme, int slot, DiagnosticSeverity severity)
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
            _ => "TextSecondaryBrush",
        };
        var thickness = severity switch
        {
            DiagnosticSeverity.Error => 2d,
            DiagnosticSeverity.Warning => 1.5d,
            _ => 1d,
        };
        if (!textView.TryFindResource(key, theme, out var resource) || resource is not IBrush brush)
        {
            return null;
        }

        return pens[slot] = brush switch
        {
            IImmutableBrush immutable => new ImmutablePen(immutable, thickness),
            ISolidColorBrush solid => new ImmutablePen(new ImmutableSolidColorBrush(solid.Color, solid.Opacity), thickness),
            _ => new Pen(brush, thickness),
        };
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
