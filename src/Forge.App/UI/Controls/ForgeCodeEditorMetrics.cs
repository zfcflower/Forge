using CushtyUI;
using CushtyUI.Text;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

public readonly record struct ForgeCodeEditorDisplayOptions(
    bool ShowSpaces,
    bool ShowTabs,
    bool ShowEndOfLine,
    bool ShowControlCharacters,
    bool HighlightCurrentLine,
    bool ScrollBelowDocument,
    bool Hyperlinks,
    int[]? ColumnRulers = null);

internal readonly record struct ForgeCodeMarker(char Glyph, float X, float Y);

internal readonly record struct ForgeCodeRangeSegment(int Line, float Left, float Right, float Top, float Height);

/// <summary>
/// Finds http/https/mailto links and email addresses in one line without regular expressions or allocations.
/// </summary>
internal static class ForgeCodeLinks
{
    public static void Collect(ReadOnlySpan<char> line, List<TextMatch> into)
    {
        into.Clear();
        var i = 0;
        while (i < line.Length)
        {
            if (TryReadLink(line, i, out var end))
            {
                into.Add(new TextMatch(i, end - i));
                i = end;
                continue;
            }

            i++;
        }
    }

   private static bool TryReadLink(ReadOnlySpan<char> line, int index, out int end)
    {
        end = 0;
        if (StartsWithIgnoreCase(line, index, "https://") || StartsWithIgnoreCase(line, index, "http://"))
        {
            var scheme = line[index + 4] == 's' || line[index + 4] == 'S' ? 8 : 7;
            var i = index + scheme;
            while (i < line.Length && IsUrlChar(line[i]))
            {
                i++;
            }

            while (i > index + scheme && IsTrailingUrlPunctuation(line[i - 1]))
            {
                i--;
            }

            if (i > index + scheme)
            {
                end = i;
                return true;
            }

            return false;
        }

        if (StartsWithIgnoreCase(line, index, "mailto:"))
        {
            var i = index + 7;
            while (i < line.Length && IsUrlChar(line[i]))
            {
                i++;
            }

            while (i > index + 7 && IsTrailingUrlPunctuation(line[i - 1]))
            {
                i--;
            }

            if (i > index + 7)
            {
                end = i;
                return true;
            }

            return false;
        }

        if (IsEmailLocalChar(line[index]) && (index == 0 || !IsEmailLocalChar(line[index - 1])))
        {
            var at = index;
            while (at < line.Length && IsEmailLocalChar(line[at]))
            {
                at++;
            }

            if (at >= line.Length || line[at] != '@' || at == index)
            {
                return false;
            }

            var domainStart = at + 1;
            var dot = false;
            var j = domainStart;
            while (j < line.Length && IsEmailDomainChar(line[j]))
            {
                if (line[j] == '.')
                {
                    dot = true;
                }

                j++;
            }

            if (!dot || j <= domainStart + 2 || line[domainStart] == '.' || line[domainStart] == '-' || line[j - 1] == '.' || line[j - 1] == '-')
            {
                return false;
            }

            if (j < line.Length && IsEmailLocalChar(line[j]))
            {
                return false;
            }

            end = j;
            return true;
        }

        return false;
    }

    private static bool StartsWithIgnoreCase(ReadOnlySpan<char> text, int index, string value)
    {
        if (index < 0 || index + value.Length > text.Length)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (char.ToLowerInvariant(text[index + i]) != value[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUrlChar(char c) => !char.IsWhiteSpace(c) && c is not ('<' or '>' or '"' or '\'' or '`');

    private static bool IsTrailingUrlPunctuation(char c) => c is '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or '>';

    private static bool IsEmailLocalChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '%' or '+' or '-';

    private static bool IsEmailDomainChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '-';
}

public sealed class ForgeCodeEditorMetrics
{
    internal const byte SegmentPreedit = 1;
    internal const byte SegmentLink = 2;
    private const int KeptLineLimit = 256;

    internal readonly record struct Segment(int Start, int Length, int Look, byte Flags, float PadStart, float PadEnd);

    internal sealed class LineMeasure
    {
        public TextLayout Layout = new();
        public Segment[] Segments = new Segment[8];
        public int SegmentCount;
        public int DisplayLength;
        public int PreeditLocal = -1;
        public int PreeditLength;
        public List<TextMatch> Links = [];
        public bool HasLayout;
        public int Frame;
        public int CachedTextVersion = -1;
        public int CachedLineStart = -1;
        public int CachedLineLength = -1;
        public int CachedPreeditLocal = -2;
        public int CachedPreeditLength = -1;
        public IReadOnlyList<StyledRun>? CachedSyntaxRuns;
        public int CachedSyntaxRunsCount = -1;
        public ForgeInlayHintIndex? CachedInlayHints;
        public bool CachedShowLinks;
        public float CachedEffectiveSize = -1f;
        public float CachedLineHeightMultiple = -1f;
        public bool CachedWordWrap;
        public float CachedWrapWidth = -1f;
        public int CachedFontVersion = -1;
    }

    private const int MaxWidthCacheEntries = 8192;
    private readonly Dictionary<int, LineMeasure> _lines = new();
    private readonly List<int> _pruneKeys = [];
    private readonly Dictionary<string, float> _widthCache = new(StringComparer.Ordinal);
    private int _widthCacheVersion = -1;
    private float _widthCacheSize = -1f;
    private char[] _display = [];
    private int[] _hintOffsets = [];
    private float[] _hintWidths = [];
    private TextRun[] _runs = [];
    private ShapedGlyph[] _shaped = new ShapedGlyph[16];
    private ForgeCodeMarker[] _markers = [];
    private ForgeCodeRangeSegment[] _rangeSegments = [];
    private int _frame;
    private ITextShaper? _shaper;

    internal ITextShaper? Shaper
    {
        get => _shaper;
        set
        {
            if (ReferenceEquals(_shaper, value))
            {
                return;
            }

            _shaper = value;
            _lines.Clear();
            _widthCache.Clear();
            _widthCacheVersion = -1;
            _widthCacheSize = -1f;
        }
    }

    internal float FallbackCellWidth { get; set; } = 8f;

    internal float LastContentWidth { get; private set; }

    internal void Clear()
    {
        _lines.Clear();
        _pruneKeys.Clear();
        _widthCache.Clear();
        _widthCacheVersion = -1;
        _widthCacheSize = -1f;
        _display = [];
        _hintOffsets = [];
        _hintWidths = [];
        _runs = [];
        _markers = [];
        _rangeSegments = [];
        _shaped = new ShapedGlyph[16];
    }

    internal void BeginFrame()
    {
        _frame++;
        if (_lines.Count <= KeptLineLimit)
        {
            return;
        }

        _pruneKeys.Clear();
        var cutoff = _frame - 2;
        foreach (var pair in _lines)
        {
            if (pair.Value.Frame < cutoff)
            {
                _pruneKeys.Add(pair.Key);
            }
        }

        for (var i = 0; i < _pruneKeys.Count; i++)
        {
            _lines.Remove(_pruneKeys[i]);
        }
    }

    internal float MeasureText(string text, float effectiveSize)
    {
        if (text.Length == 0)
        {
            return 0f;
        }

        if (_shaper is null)
        {
            return text.Length * FallbackCellWidth;
        }

        EnsureWidthCache(effectiveSize);
        if (_widthCache.TryGetValue(text, out var cached))
        {
            return cached;
        }

        var count = _shaper.Shape(text.AsSpan(), ForgeFonts.Code, effectiveSize, ref _shaped);
        var width = 0f;
        for (var i = 0; i < count; i++)
        {
            width += _shaped[i].Advance;
        }

        if (_widthCache.Count >= MaxWidthCacheEntries)
        {
            _widthCache.Clear();
        }

        _widthCache[text] = width;
        return width;
    }

    internal float HintWidth(ForgeInlayHint hint, float effectiveSize)
    {
        if (_shaper is null)
        {
            return hint.DisplayText.Length * FallbackCellWidth;
        }

        if (hint.Parts is not { Count: > 0 } parts)
        {
            return MeasureText(hint.DisplayText, effectiveSize);
        }

        var width = 0f;
        if (hint.PaddingLeft)
        {
            width += MeasureText(" ", effectiveSize);
        }

        for (var i = 0; i < parts.Count; i++)
        {
            width += MeasureText(parts[i].Text, effectiveSize);
        }

        if (hint.PaddingRight)
        {
            width += MeasureText(" ", effectiveSize);
        }

        return width;
    }

    internal LineMeasure UpdateLine(
        ForgeCodeDocument editor,
        IReadOnlyList<StyledRun> syntaxRuns,
        ForgeInlayHintIndex? inlayHints,
        int block,
        float wrapWidth,
        float effectiveSize,
        float lineHeightMultiple,
        bool wordWrap,
        bool showLinks)
    {
        if (!_lines.TryGetValue(block, out var entry))
        {
            entry = new LineMeasure();
            _lines[block] = entry;
        }

        entry.Frame = _frame;
        LastContentWidth = wrapWidth;

        var lineStart = editor.BlockStart(block);
        var lineEnd = editor.BlockEnd(block);
        var lineLength = lineEnd - lineStart;
        var preedit = editor.Preedit;
        var hasPreedit = !preedit.IsEmpty && editor.BlockOf(editor.Caret) == block;
        var preeditLocal = hasPreedit ? Math.Clamp(editor.Caret - lineStart, 0, lineLength) : -1;
        var preeditLength = hasPreedit ? preedit.Length : 0;
        var fontVersion = ForgeFonts.Version;
        if (preeditLength == 0 &&
            entry.CachedTextVersion == editor.TextVersion &&
            entry.CachedLineStart == lineStart &&
            entry.CachedLineLength == lineLength &&
            entry.CachedPreeditLocal == preeditLocal &&
            entry.CachedPreeditLength == preeditLength &&
            ReferenceEquals(entry.CachedSyntaxRuns, syntaxRuns) &&
            entry.CachedSyntaxRunsCount == syntaxRuns.Count &&
            ReferenceEquals(entry.CachedInlayHints, inlayHints) &&
            entry.CachedShowLinks == showLinks &&
            MathF.Abs(entry.CachedEffectiveSize - effectiveSize) < 0.001f &&
            MathF.Abs(entry.CachedLineHeightMultiple - lineHeightMultiple) < 0.001f &&
            entry.CachedWordWrap == wordWrap &&
            MathF.Abs(entry.CachedWrapWidth - wrapWidth) < 0.01f &&
            entry.CachedFontVersion == fontVersion &&
            entry.HasLayout == (_shaper is not null))
        {
            return entry;
        }

        var displayLength = lineLength + preeditLength;
        if (_display.Length < displayLength)
        {
            _display = new char[Math.Max(64, Math.Max(displayLength, _display.Length * 2))];
        }

        var docLine = editor.Text.Slice(lineStart, lineLength);
        if (preeditLength == 0)
        {
            docLine.CopyTo(_display.AsSpan(0, lineLength));
        }
        else
        {
            docLine[..preeditLocal].CopyTo(_display.AsSpan(0, preeditLocal));
            preedit.CopyTo(_display.AsSpan(preeditLocal, preeditLength));
            docLine[preeditLocal..].CopyTo(_display.AsSpan(preeditLocal + preeditLength));
        }

        var crLocal = lineLength - 1;
        if (crLocal >= 0 && docLine[crLocal] == '\r')
        {
            var crDisplay = crLocal + (preeditLength > 0 && preeditLocal <= crLocal ? preeditLength : 0);
            _display[crDisplay] = '\u200B';
        }

        entry.PreeditLocal = preeditLocal;
        entry.PreeditLength = preeditLength;
        entry.DisplayLength = displayLength;

        if (showLinks)
        {
            ForgeCodeLinks.Collect(docLine, entry.Links);
        }
        else if (entry.Links.Count > 0)
        {
            entry.Links.Clear();
        }

        var hints = inlayHints is null ? ReadOnlySpan<ForgeInlayHint>.Empty : inlayHints.GetLine(block);
        var hintCount = 0;
        if (!hints.IsEmpty)
        {
            if (_hintOffsets.Length < hints.Length)
            {
                _hintOffsets = new int[hints.Length];
                _hintWidths = new float[hints.Length];
            }

            for (var i = 0; i < hints.Length; i++)
            {
                var hint = hints[i];
                var local = hint.Offset - lineStart;
                if (local < 0 || local > lineLength)
                {
                    continue;
                }

                _hintOffsets[hintCount] = MapDocToDisplay(local, preeditLocal, preeditLength);
                _hintWidths[hintCount] = HintWidth(hint, effectiveSize);
                hintCount++;
            }
        }

        BuildSegments(entry, syntaxRuns, lineStart, lineLength, displayLength, preeditLocal, preeditLength, hintCount, showLinks);

        var display = _display.AsSpan(0, displayLength);
        if (_shaper is null)
        {
            entry.Layout.KeepText(display);
            entry.HasLayout = false;
            return entry;
        }

        var style = new TextStyle
        {
            Font = ForgeFonts.Code,
            Size = effectiveSize,
            LineHeight = lineHeightMultiple,
            Align = TextAlign.Start,
            Wrap = wordWrap,
            TabSize = 4,
            Direction = TextDirection.LeftToRight,
        };

        if (_runs.Length < entry.SegmentCount)
        {
            _runs = new TextRun[Math.Max(8, entry.SegmentCount)];
        }

        var runCount = entry.SegmentCount;
        for (var i = 0; i < runCount; i++)
        {
            var segment = entry.Segments[i];
            _runs[i] = new TextRun(segment.Start + segment.Length, style.Font, style.Size, segment.PadStart, segment.PadEnd);
        }

        var runs = runCount == 0 ? ReadOnlySpan<TextRun>.Empty : _runs.AsSpan(0, runCount);
        if (entry.Layout.NeedsLayout(display, style, wrapWidth, runs))
        {
            entry.Layout.Layout(_shaper, display, style, wrapWidth, runs);
        }

        entry.HasLayout = true;
        entry.CachedTextVersion = editor.TextVersion;
        entry.CachedLineStart = lineStart;
        entry.CachedLineLength = lineLength;
        entry.CachedPreeditLocal = preeditLocal;
        entry.CachedPreeditLength = preeditLength;
        entry.CachedSyntaxRuns = syntaxRuns;
        entry.CachedSyntaxRunsCount = syntaxRuns.Count;
        entry.CachedInlayHints = inlayHints;
        entry.CachedShowLinks = showLinks;
        entry.CachedEffectiveSize = effectiveSize;
        entry.CachedLineHeightMultiple = lineHeightMultiple;
        entry.CachedWordWrap = wordWrap;
        entry.CachedWrapWidth = wrapWidth;
        entry.CachedFontVersion = fontVersion;
        return entry;
    }

    private void BuildSegments(
        LineMeasure entry,
        IReadOnlyList<StyledRun> syntaxRuns,
        int lineStart,
        int lineLength,
        int displayLength,
        int preeditLocal,
        int preeditLength,
        int hintCount,
        bool showLinks)
    {
        var segmentCount = 0;
        if (displayLength > 0)
        {
            var preeditStart = preeditLength > 0 ? preeditLocal : -1;
            var preeditEnd = preeditLength > 0 ? preeditLocal + preeditLength : -1;
            var runIndex = FindRunIndex(syntaxRuns, lineStart);
            var linkIndex = 0;
            var linkCount = showLinks ? entry.Links.Count : 0;
            var hintCursor = 0;
            var pos = 0;
            while (pos < displayLength)
            {
                if (preeditLength > 0 && pos == preeditStart)
                {
                    EnsureSegmentCapacity(entry, segmentCount + 1);
                    ref var preeditSegment = ref entry.Segments[segmentCount++];
                    preeditSegment = new Segment(pos, preeditLength, 0, SegmentPreedit, 0f, 0f);
                    pos += preeditLength;
                    continue;
                }

                var docLocal = preeditLength > 0 && pos >= preeditEnd ? pos - preeditLength : pos;
                var look = LookAt(syntaxRuns, ref runIndex, lineStart + docLocal, out var runEndAbsolute);
                var runEndLocal = runEndAbsolute == int.MaxValue ? lineLength : Math.Clamp(runEndAbsolute - lineStart, 0, lineLength);
                var runEndDisplay = MapDocToDisplay(runEndLocal, preeditLocal, preeditLength);
                var next = displayLength;
                if (preeditLength > 0 && pos < preeditStart && preeditStart < next)
                {
                    next = preeditStart;
                }

                if (runEndDisplay > pos && runEndDisplay < next)
                {
                    next = runEndDisplay;
                }

                var flags = (byte)0;
                if (linkCount > 0)
                {
                    while (linkIndex < linkCount && entry.Links[linkIndex].Start + entry.Links[linkIndex].Length <= docLocal)
                    {
                        linkIndex++;
                    }

                    var inLink = linkIndex < linkCount
                        && docLocal >= entry.Links[linkIndex].Start
                        && docLocal < entry.Links[linkIndex].Start + entry.Links[linkIndex].Length;
                    if (inLink)
                    {
                        flags |= SegmentLink;
                        var linkEndLocal = entry.Links[linkIndex].Start + entry.Links[linkIndex].Length;
                        var linkEndDisplay = MapDocToDisplay(Math.Clamp(linkEndLocal, 0, lineLength), preeditLocal, preeditLength);
                        if (linkEndDisplay > pos && linkEndDisplay < next)
                        {
                            next = linkEndDisplay;
                        }
                    }
                    else if (linkIndex < linkCount)
                    {
                        var linkStartDisplay = MapDocToDisplay(entry.Links[linkIndex].Start, preeditLocal, preeditLength);
                        if (linkStartDisplay > pos && linkStartDisplay < next)
                        {
                            next = linkStartDisplay;
                        }
                    }
                }

                while (hintCursor < hintCount && _hintOffsets[hintCursor] < pos)
                {
                    hintCursor++;
                }

                if (hintCursor < hintCount)
                {
                    var hintOffset = _hintOffsets[hintCursor];
                    if (hintOffset > pos && hintOffset < next)
                    {
                        next = hintOffset;
                    }
                }

                if (next <= pos)
                {
                    next = Math.Min(displayLength, pos + 1);
                }

                var padStart = 0f;
                while (hintCursor < hintCount && _hintOffsets[hintCursor] == pos)
                {
                    padStart += _hintWidths[hintCursor++];
                }

                var padEnd = 0f;
                while (hintCursor < hintCount && _hintOffsets[hintCursor] == next)
                {
                    padEnd += _hintWidths[hintCursor++];
                }

                EnsureSegmentCapacity(entry, segmentCount + 1);
                ref var segment = ref entry.Segments[segmentCount++];
                segment = new Segment(pos, next - pos, look, flags, padStart, padEnd);
                pos = next;
            }

            while (hintCursor < hintCount)
            {
                if (_hintOffsets[hintCursor] == displayLength && segmentCount > 0)
                {
                    ref var last = ref entry.Segments[segmentCount - 1];
                    last = last with { PadEnd = last.PadEnd + _hintWidths[hintCursor] };
                }

                hintCursor++;
            }
        }

        entry.SegmentCount = segmentCount;
    }

    private static void EnsureSegmentCapacity(LineMeasure entry, int needed)
    {
        if (entry.Segments.Length >= needed)
        {
            return;
        }

        Array.Resize(ref entry.Segments, Math.Max(needed, Math.Max(8, entry.Segments.Length * 2)));
    }

    private void EnsureWidthCache(float effectiveSize)
    {
        var version = ForgeFonts.Version;
        if (_widthCacheVersion == version && MathF.Abs(_widthCacheSize - effectiveSize) < 0.001f)
        {
            return;
        }

        _widthCache.Clear();
        _widthCacheVersion = version;
        _widthCacheSize = effectiveSize;
    }

    internal static bool TryGetOffsetPoint(LineMeasure entry, int localDocOffset, out float x, out float y, out float lineHeight)
    {
        x = 0f;
        y = 0f;
        lineHeight = 0f;
        if (!entry.HasLayout || entry.Layout.LineCount == 0)
        {
            return false;
        }

        var display = MapDocToDisplay(Math.Clamp(localDocOffset, 0, entry.DisplayLength - entry.PreeditLength), entry.PreeditLocal, entry.PreeditLength);
        var visualLine = entry.Layout.LineOf(display);
        var line = entry.Layout.Lines[visualLine];
        x = entry.Layout.CaretX(display, visualLine);
        y = line.Top;
        lineHeight = line.Height;
        return true;
    }

    internal static bool TryHitTest(LineMeasure entry, float x, float y, out int localDocOffset)
    {
        localDocOffset = 0;
        if (!entry.HasLayout || entry.DisplayLength == 0 && entry.PreeditLength == 0)
        {
            return false;
        }

        var display = entry.Layout.HitTest(x, y);
        if (entry.PreeditLength > 0)
        {
            var start = entry.PreeditLocal;
            var end = entry.PreeditLocal + entry.PreeditLength;
            localDocOffset = display < start
                ? display
                : display <= end
                    ? start
                    : display - entry.PreeditLength;
        }
        else
        {
            localDocOffset = display;
        }

        var lineLength = entry.DisplayLength - entry.PreeditLength;
        localDocOffset = Math.Clamp(localDocOffset, 0, lineLength);
        return true;
    }

    internal bool TryGetHintPlacement(
        LineMeasure entry,
        ForgeInlayHint hint,
        int lineStart,
        float effectiveSize,
        out float x,
        out float y,
        out float width)
    {
        x = 0f;
        y = 0f;
        width = 0f;
        if (!entry.HasLayout)
        {
            return false;
        }

        var lineLength = entry.DisplayLength - entry.PreeditLength;
        var local = Math.Clamp(hint.Offset - lineStart, 0, lineLength);
        var display = MapDocToDisplay(local, entry.PreeditLocal, entry.PreeditLength);
        width = HintWidth(hint, effectiveSize);
        if (entry.DisplayLength == 0)
        {
            return true;
        }

        var lineIndex = display == 0
            ? 0
            : entry.Layout.LineOf(display - 1);
        lineIndex = Math.Clamp(lineIndex, 0, entry.Layout.LineCount - 1);
        var line = entry.Layout.Lines[lineIndex];
        y = line.Top;
        x = entry.Layout.CaretX(display, lineIndex) - width;
        return true;
    }

    internal int CollectRangeSegments(LineMeasure entry, int localStart, int localEnd, out ReadOnlySpan<ForgeCodeRangeSegment> segments)
    {
        segments = default;
        if (!entry.HasLayout || localEnd <= localStart)
        {
            return 0;
        }

        var lineLength = entry.DisplayLength - entry.PreeditLength;
        localStart = Math.Clamp(localStart, 0, lineLength);
        localEnd = Math.Clamp(localEnd, localStart, lineLength);
        var displayStart = MapDocToDisplay(localStart, entry.PreeditLocal, entry.PreeditLength);
        var displayEnd = MapDocToDisplay(localEnd, entry.PreeditLocal, entry.PreeditLength);
        if (displayEnd <= displayStart)
        {
            return 0;
        }

        var count = 0;
        var lines = entry.Layout.Lines;
        for (var li = 0; li < lines.Length; li++)
        {
            var line = lines[li];
            var start = Math.Max(displayStart, line.CharStart);
            var end = Math.Min(displayEnd, line.CharEnd);
            if (end <= start)
            {
                continue;
            }

            var left = entry.Layout.CaretX(start, li);
            var right = entry.Layout.CaretX(end, li);
            if (right < left)
            {
                (left, right) = (right, left);
            }

            if (right - left <= 0.01f)
            {
                continue;
            }

            EnsureRangeCapacity(count + 1);
            _rangeSegments[count++] = new ForgeCodeRangeSegment(li, left, right, line.Top, line.Height);
        }

        segments = _rangeSegments.AsSpan(0, count);
        return count;
    }

    internal int CollectMarkers(LineMeasure entry, bool showSpaces, bool showTabs, bool showControl, bool showEndOfLine, out ReadOnlySpan<ForgeCodeMarker> markers)
    {
        markers = default;
        if (!entry.HasLayout)
        {
            return 0;
        }

        var count = 0;
        var text = entry.Layout.Text;
        var lines = entry.Layout.Lines;
        var lastCluster = -1;
        for (var li = 0; li < lines.Length; li++)
        {
            var line = lines[li];
            var glyphs = entry.Layout.LineGlyphs(li, li + 1);
            lastCluster = -1;
            for (var i = 0; i < glyphs.Length; i++)
            {
                var glyph = glyphs[i];
                if (glyph.Cluster < 0 || glyph.Cluster >= text.Length || glyph.Cluster == lastCluster)
                {
                    continue;
                }

                lastCluster = glyph.Cluster;
                var c = text[glyph.Cluster];
                char marker = '\0';
                if (c == ' ' && showSpaces)
                {
                    marker = '\u00b7';
                }
                else if (c == '\t' && showTabs)
                {
                    marker = '\u2192';
                }
                else if (showControl && c != '\t' && c != '\r' && c != '\n' && char.IsControl(c))
                {
                    marker = '\u25a1';
                }

                if (marker != '\0')
                {
                    EnsureMarkerCapacity(count + 1);
                    _markers[count++] = new ForgeCodeMarker(marker, glyph.X, line.Top);
                }
            }

            if (showEndOfLine && li == lines.Length - 1)
            {
                var x = entry.DisplayLength == 0 ? 0f : entry.Layout.CaretX(entry.DisplayLength, li);
                EnsureMarkerCapacity(count + 1);
                _markers[count++] = new ForgeCodeMarker('\u00b6', x, line.Top);
            }
        }

        markers = _markers.AsSpan(0, count);
        return count;
    }

    private void EnsureRangeCapacity(int needed)
    {
        if (_rangeSegments.Length >= needed)
        {
            return;
        }

        Array.Resize(ref _rangeSegments, Math.Max(needed, Math.Max(8, _rangeSegments.Length * 2)));
    }

    private void EnsureMarkerCapacity(int needed)
    {
        if (_markers.Length >= needed)
        {
            return;
        }

        Array.Resize(ref _markers, Math.Max(needed, Math.Max(16, _markers.Length * 2)));
    }

    internal LineMeasure? GetLine(int block) => _lines.TryGetValue(block, out var entry) ? entry : null;

    private static int MapDocToDisplay(int local, int preeditLocal, int preeditLength) =>
        preeditLength == 0 || local <= preeditLocal ? local : local + preeditLength;

    private static int FindRunIndex(IReadOnlyList<StyledRun> runs, int offset)
    {
        int lo = 0, hi = runs.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var run = runs[mid];
            if (run.Start + run.Length <= offset)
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

    private static int LookAt(IReadOnlyList<StyledRun> runs, ref int runIndex, int offset, out int runEnd)
    {
        while (runIndex < runs.Count && runs[runIndex].Start + runs[runIndex].Length <= offset)
        {
            runIndex++;
        }

        if (runIndex < runs.Count)
        {
            var run = runs[runIndex];
            if (run.Start <= offset)
            {
                runEnd = run.Start + run.Length;
                return run.Look;
            }

            runEnd = run.Start;
            return 0;
        }

        runEnd = int.MaxValue;
        return 0;
    }
}
