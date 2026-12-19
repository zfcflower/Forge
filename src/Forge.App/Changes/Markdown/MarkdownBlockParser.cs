using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace Forge.App.Changes.Markdown;

internal enum MdBlockKind { Paragraph, Heading, List, Quote, Code, Table, Rule, Html }

internal enum MdAlign { None, Left, Center, Right }

internal enum MdInlineKind { Text, Code, Bold, Italic, Strike, Link, SoftBreak, LineBreak, Image, Math, Footnote }

/// <summary>Small inline AST node. <see cref="Text"/> is set for Text/Code (and holds the TeX of a Math node, whose <see cref="Url"/> is "display" for a <c>$$</c> formula, and the label of a Footnote reference), <see cref="Url"/> for Link and Image (the children are the alt text), <see cref="Children"/> for the wrappers.</summary>
internal readonly struct MdInline(MdInlineKind kind, string text = "", string? url = null, MdInline[]? children = null)
{
    public MdInlineKind Kind { get; } = kind;

    public string Text { get; } = text;

    public string? Url { get; } = url;

    public MdInline[]? Children { get; } = children;
}

internal sealed class MdListItem
{
    /// <summary>Ordered number of the item, or null for a bullet.</summary>
    public int? Number { get; init; }

    /// <summary>Task list state: null = not a task item.</summary>
    public bool? Checked { get; init; }

    public List<MdBlock> Blocks { get; } = [];

    public int StartLine { get; init; }

    public int EndLine { get; set; }
}

/// <summary>One block with its source line range (inclusive) in the numbering given to the parser.</summary>
internal sealed class MdBlock
{
    private List<MdListItem>? items;
    private List<MdBlock>? children;
    private List<IReadOnlyList<MdInline>>? header;
    private List<IReadOnlyList<MdInline>[]>? rows;

    public MdBlock(MdBlockKind kind, int startLine, int endLine)
    {
        Kind = kind;
        StartLine = startLine;
        EndLine = endLine;
    }

    public MdBlockKind Kind { get; }

    public int StartLine { get; }

    public int EndLine { get; set; }

    /// <summary>Heading level 1..6.</summary>
    public int Level { get; init; }

    /// <summary>Paragraph/heading content.</summary>
    public IReadOnlyList<MdInline> Inlines { get; init; } = [];

    /// <summary>Code/Html raw text (lines joined with \n).</summary>
    public string Text { get; init; } = "";

    /// <summary>Fence info string; "yaml" for front matter.</summary>
    public string Info { get; init; } = "";

    /// <summary>
    /// A fenced code block whose closing fence was seen. An open fence is the block a streaming reply is still writing, so a
    /// renderer waits for it (wave W11): parsing half a diagram would report errors the finished text does not have. A final
    /// parse closes a trailing open fence (<see cref="MarkdownBlockParser.Parse"/>) - a completed document is what it says.
    /// </summary>
    public bool FenceClosed { get; init; }

    public bool Ordered { get; init; }

    public IReadOnlyList<MdListItem> Items => items ?? (IReadOnlyList<MdListItem>)[];

    /// <summary>Quote content.</summary>
    public IReadOnlyList<MdBlock> Children => children ?? (IReadOnlyList<MdBlock>)[];

    public MdAlign[] Aligns { get; init; } = [];

    public IReadOnlyList<IReadOnlyList<MdInline>> Header => header ?? (IReadOnlyList<IReadOnlyList<MdInline>>)[];

    public IReadOnlyList<IReadOnlyList<MdInline>[]> Rows => rows ?? (IReadOnlyList<IReadOnlyList<MdInline>[]>)[];

    internal List<MdListItem> EnsureItems() => items ??= [];

    internal List<MdBlock> EnsureChildren() => children ??= [];

    internal List<IReadOnlyList<MdInline>> EnsureHeader(int capacity) => header ??= new(capacity);

    internal List<IReadOnlyList<MdInline>[]> EnsureRows() => rows ??= [];

    /// <summary>Plain text of a heading/paragraph.</summary>
    public string PlainText => MarkdownBlockParser.PlainText(Inlines);

    public bool Intersects(int firstLine, int lastLine) => StartLine <= lastLine && EndLine >= firstLine;
}

/// <summary>
/// Pure, allocation-conscious Markdown block + inline parser (CommonMark/GFM subset: ATX/setext headings, paragraphs,
/// nested lists and task items, blockquotes, fenced/indented code, pipe tables, rules, YAML front matter, HTML blocks as text).
/// </summary>
internal static class MarkdownBlockParser
{
    private const int MaxPooledBuilderCapacity = 4096;

    [ThreadStatic]
    private static StringBuilder? scratchBuilder;

    [ThreadStatic]
    private static List<MdInline>[]? inlineScratch;

    [ThreadStatic]
    private static StringBuilder[]? inlineBuilderScratch;

    private static StringBuilder RentInlineBuilder(int depth)
    {
        var stack = inlineBuilderScratch ??= new StringBuilder[MaxNesting + 2];
        var sb = stack[depth];
        if (sb is null)
        {
            sb = new StringBuilder(64);
            stack[depth] = sb;
        }
        else
        {
            sb.Clear();
        }

        return sb;
    }

    private static void ReleaseInlineBuilder(StringBuilder sb)
    {
        sb.Clear();
        if (sb.Capacity > MaxPooledBuilderCapacity)
        {
            sb.Capacity = MaxPooledBuilderCapacity;
        }
    }

    [ThreadStatic]
    private static (List<string> Lines, List<int> Srcs)[]? nestedScratch;

    private static StringBuilder RentBuilder(int minCapacity = 64)
    {
        var sb = scratchBuilder;
        if (sb is null)
        {
            return scratchBuilder = new StringBuilder(Math.Max(64, minCapacity));
        }

        sb.Clear();
        if (sb.Capacity < minCapacity)
        {
            sb.Capacity = minCapacity;
        }

        return sb;
    }

    private static void TrimBuilder(StringBuilder sb)
    {
        sb.Clear();
        if (sb.Capacity > MaxPooledBuilderCapacity)
        {
            sb.Capacity = MaxPooledBuilderCapacity;
        }
    }

    private static List<MdInline> RentInlineList(int depth)
    {
        var stack = inlineScratch ??= new List<MdInline>[MaxNesting + 2];
        var list = stack[depth];
        if (list is null)
        {
            list = new List<MdInline>(8);
            stack[depth] = list;
        }
        else
        {
            list.Clear();
        }

        return list;
    }

    private static (List<string> Lines, List<int> Srcs) RentNestedLists(int depth)
    {
        var stack = nestedScratch ??= new (List<string>, List<int>)[MaxNesting + 2];
        ref var entry = ref stack[depth];
        if (entry.Lines is null)
        {
            entry = (new List<string>(8), new List<int>(8));
        }
        else
        {
            entry.Lines.Clear();
            entry.Srcs.Clear();
        }

        return entry;
    }

    /// <summary>
    /// Parses <paramref name="lines"/>; the first line is numbered <paramref name="firstLineNumber"/>. A fragment of a larger
    /// document (<paramref name="top"/> false) is not probed for YAML front matter, which only a document can open with.
    /// <para><paramref name="final"/> marks a completed document: the text is what it is, so a fence it ends without closing
    /// is finalized as the block it holds and reported with <see cref="MdBlock.FenceClosed"/> set - only the last block can
    /// be one, because everything after an opening fence is inside the fence. The default keeps the streaming reading: an
    /// open fence is still being written, so it waits.</para>
    /// </summary>
    public static List<MdBlock> Parse(IReadOnlyList<string> lines, int firstLineNumber = 1, bool top = true, bool final = false)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var result = new List<MdBlock>();
        ParseInto(lines, result, firstLineNumber, top, final);
        return result;
    }

    /// <summary>Parses <paramref name="lines"/> directly into <paramref name="output"/> without allocating an intermediate list.</summary>
    internal static void ParseInto(IReadOnlyList<string> lines, List<MdBlock> output, int firstLineNumber = 1, bool top = true, bool final = false)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var count = lines.Count;
        if (count == 0)
        {
            return;
        }

        string[]? rentedText = null;
        var rentedSrc = ArrayPool<int>.Shared.Rent(count);
        try
        {
            ReadOnlySpan<string> textSpan;
            var hasTabs = false;
            if (lines is List<string> list)
            {
                textSpan = CollectionsMarshal.AsSpan(list);
                for (var i = 0; i < count; i++)
                {
                    if (textSpan[i].Contains('\t'))
                    {
                        hasTabs = true;
                        break;
                    }
                }
            }
            else if (lines is string[] array)
            {
                textSpan = array;
                for (var i = 0; i < count; i++)
                {
                    if (textSpan[i].Contains('\t'))
                    {
                        hasTabs = true;
                        break;
                    }
                }
            }
            else
            {
                hasTabs = true;
                textSpan = default;
            }

            if (hasTabs)
            {
                rentedText = ArrayPool<string>.Shared.Rent(count);
                for (var i = 0; i < count; i++)
                {
                    rentedText[i] = ExpandTabs(lines[i]);
                    rentedSrc[i] = firstLineNumber + i;
                }

                textSpan = rentedText.AsSpan(0, count);
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    rentedSrc[i] = firstLineNumber + i;
                }
            }

            ParseCore(textSpan, rentedSrc.AsSpan(0, count), 0, count, output, top);
            if (final)
            {
                FinalizeOpenFence(output, textSpan, firstLineNumber);
            }
        }
        finally
        {
            if (rentedText is not null)
            {
                Array.Clear(rentedText, 0, count);
                ArrayPool<string>.Shared.Return(rentedText);
            }

            ArrayPool<int>.Shared.Return(rentedSrc);
        }
    }

    /// <summary>
    /// Reports the last block as fence-closed when it is a Code block that opened with a fence and never saw it close: a
    /// completed document is what it says, so the half-written diagram it ends on gets its one render instead of sitting as
    /// source forever. Only a fence-opening block is finalized - an indented code block or YAML front matter reports
    /// <see cref="MdBlock.FenceClosed"/> false by shape (they have no fence to close), and flipping them would only break
    /// the completion comparison and rebuild the whole view for nothing. Any other last block is left exactly as parsed.
    /// </summary>
    private static void FinalizeOpenFence(List<MdBlock> blocks, ReadOnlySpan<string> text, int firstLineNumber)
    {
        if (blocks.Count == 0)
        {
            return;
        }

        var open = blocks[^1];
        if (open.Kind != MdBlockKind.Code || open.FenceClosed)
        {
            return;
        }

        // The same dispatch ParseCore used when it created the block: a fence opener is a line indented at most three
        // whose remainder reads as a fence. A block whose first line is anything else was never fenced.
        var first = text[open.StartLine - firstLineNumber];
        var ind = Indent(first);
        if (ind > 3 || !TryFence(first.AsSpan(ind), out _, out _, out _))
        {
            return;
        }

        blocks[^1] = new MdBlock(MdBlockKind.Code, open.StartLine, open.EndLine)
        {
            Text = open.Text,
            Info = open.Info,
            FenceClosed = true,
        };
    }

    /// <summary>Whether <paramref name="line"/> starts a list item that a list of the given orderedness continues with.</summary>
    internal static bool StartsListItem(ReadOnlySpan<char> line, bool ordered) =>
        TryListMarker(line, out var marker) && marker.Ordered == ordered;

    public static string PlainText(IReadOnlyList<MdInline> inlines)
    {
        if (inlines.Count == 0)
        {
            return string.Empty;
        }

        if (inlines.Count == 1 && inlines[0].Kind is MdInlineKind.Text or MdInlineKind.Code)
        {
            return inlines[0].Text;
        }

        var sb = RentBuilder(64);
        AppendPlain(sb, inlines);
        var result = sb.ToString();
        TrimBuilder(sb);
        return result;
    }

    public static int PlainTextLength(IReadOnlyList<MdInline> inlines)
    {
        var length = 0;
        for (var i = 0; i < inlines.Count; i++)
        {
            var inline = inlines[i];
            switch (inline.Kind)
            {
                case MdInlineKind.Text:
                case MdInlineKind.Code:
                    length += inline.Text.Length;
                    break;
                case MdInlineKind.SoftBreak:
                case MdInlineKind.LineBreak:
                    length++;
                    break;
                default:
                    if (inline.Children is not null)
                    {
                        length += PlainTextLength(inline.Children);
                    }

                    break;
            }
        }

        return length;
    }

    private static void AppendPlain(StringBuilder sb, IReadOnlyList<MdInline> inlines)
    {
        for (var i = 0; i < inlines.Count; i++)
        {
            var inline = inlines[i];
            switch (inline.Kind)
            {
                case MdInlineKind.Text:
                case MdInlineKind.Code:
                    sb.Append(inline.Text);
                    break;
                case MdInlineKind.SoftBreak:
                case MdInlineKind.LineBreak:
                    sb.Append(' ');
                    break;
                default:
                    if (inline.Children is not null)
                    {
                        AppendPlain(sb, inline.Children);
                    }

                    break;
            }
        }
    }

    private static string ExpandTabs(string line)
    {
        if (line.IndexOf('\t') < 0)
        {
            return line;
        }

        var sb = RentBuilder(line.Length + 8);
        var col = 0;
        var leading = true;
        foreach (var c in line)
        {
            if (c == '\t' && leading)
            {
                var n = 4 - (col % 4);
                sb.Append(' ', n);
                col += n;
                continue;
            }

            if (c != ' ')
            {
                leading = false;
            }

            sb.Append(c);
            col++;
        }

        var expanded = sb.ToString();
        TrimBuilder(sb);
        return expanded;
    }

    private static int Indent(ReadOnlySpan<char> s)
    {
        var n = 0;
        while (n < s.Length && s[n] == ' ')
        {
            n++;
        }

        return n;
    }

    private static bool IsBlank(ReadOnlySpan<char> s)
    {
        foreach (var c in s)
        {
            if (c != ' ' && c != '\t' && c != '\r')
            {
                return false;
            }
        }

        return true;
    }

    private static void ParseCore(ReadOnlySpan<string> t, ReadOnlySpan<int> s, int from, int to, List<MdBlock> output, bool top)
    {
        var i = from;
        if (top && i < to && t[i].AsSpan().TrimEnd().SequenceEqual("---"))
        {
            for (var j = i + 1; j < to; j++)
            {
                var closing = t[j].AsSpan().TrimEnd();
                if (closing.SequenceEqual("---") || closing.SequenceEqual("..."))
                {
                    output.Add(new MdBlock(MdBlockKind.Code, s[i], s[j]) { Text = Join(t, i + 1, j), Info = "yaml" });
                    i = j + 1;
                    break;
                }
            }
        }

        while (i < to)
        {
            var line = t[i];
            if (IsBlank(line))
            {
                i++;
                continue;
            }

            var ind = Indent(line);
            if (ind >= 4)
            {
                i = IndentedCode(t, s, i, to, output);
                continue;
            }

            var rest = line.AsSpan(ind);
            if (TryFence(rest, out var fenceChar, out var fenceLen, out var info))
            {
                i = Fence(t, s, i, to, ind, fenceChar, fenceLen, info.Length == 0 ? "" : info.ToString(), output);
                continue;
            }

            if (TryAtx(rest, out var level, out var headingText))
            {
                var heading = headingText.Length == 0
                    ? string.Empty
                    : headingText.Length == line.Length ? line : headingText.ToString();
                output.Add(new MdBlock(MdBlockKind.Heading, s[i], s[i]) { Level = level, Inlines = ParseInlines(heading) });
                i++;
                continue;
            }

            if (IsRule(rest))
            {
                output.Add(new MdBlock(MdBlockKind.Rule, s[i], s[i]));
                i++;
                continue;
            }

            if (rest[0] == '>')
            {
                i = Quote(t, s, i, to, output);
                continue;
            }

            if (TryListMarker(line, out _))
            {
                i = List(t, s, i, to, output);
                continue;
            }

            if (IsHtmlStart(rest))
            {
                i = Html(t, s, i, to, output);
                continue;
            }

            if (i + 1 < to && line.Contains('|') && TryTable(t, s, i, to, output, out var next))
            {
                i = next;
                continue;
            }

            i = Paragraph(t, s, i, to, output);
        }
    }

    private static string Join(ReadOnlySpan<string> t, int from, int to)
    {
        if (to <= from)
        {
            return "";
        }

        if (to - from == 1)
        {
            return t[from];
        }

        var total = to - from - 1;
        for (var k = from; k < to; k++)
        {
            total += t[k].Length;
        }

        var sb = RentBuilder(total);
        for (var k = from; k < to; k++)
        {
            if (k > from)
            {
                sb.Append('\n');
            }

            sb.Append(t[k]);
        }

        var joined = sb.ToString();
        TrimBuilder(sb);
        return joined;
    }

    // ---- code ----

    private static int IndentedCode(ReadOnlySpan<string> t, ReadOnlySpan<int> s, int i, int to, List<MdBlock> output)
    {
        var j = i;
        var last = i;
        while (j < to && (IsBlank(t[j]) || Indent(t[j]) >= 4))
        {
            if (!IsBlank(t[j]))
            {
                last = j;
            }

            j++;
        }

        var sb = RentBuilder(64);
        for (var k = i; k <= last; k++)
        {
            if (k > i)
            {
                sb.Append('\n');
            }

            var l = t[k];
            if (l.Length >= 4)
            {
                sb.Append(l.AsSpan(4));
            }
        }

        var text = sb.ToString();
        TrimBuilder(sb);
        output.Add(new MdBlock(MdBlockKind.Code, s[i], s[last]) { Text = text });
        return last + 1;
    }

    private static bool TryFence(ReadOnlySpan<char> rest, out char ch, out int len, out ReadOnlySpan<char> info)
    {
        ch = default;
        len = 0;
        info = default;
        if (rest.Length < 3 || (rest[0] != '`' && rest[0] != '~'))
        {
            return false;
        }

        ch = rest[0];
        while (len < rest.Length && rest[len] == ch)
        {
            len++;
        }

        if (len < 3)
        {
            return false;
        }

        var tail = rest[len..];
        if (ch == '`' && tail.Contains('`'))
        {
            return false;
        }

        info = tail.Trim();
        return true;
    }

    private static int Fence(ReadOnlySpan<string> t, ReadOnlySpan<int> s, int i, int to, int ind, char ch, int len, string info, List<MdBlock> output)
    {
        var closeAt = -1;
        for (var j = i + 1; j < to; j++)
        {
            var l = t[j];
            if (Indent(l) > 3)
            {
                continue;
            }

            var span = l.AsSpan().Trim();
            if (span.Length >= len && IsAll(span, ch))
            {
                closeAt = j;
                break;
            }
        }

        var end = closeAt >= 0 ? closeAt : to;
        string codeText;
        if (end <= i + 1)
        {
            codeText = "";
        }
        else if (end == i + 2)
        {
            var only = t[i + 1];
            var strip = Math.Min(ind, Indent(only));
            codeText = strip == 0 ? only : only[strip..];
        }
        else
        {
            var sb = RentBuilder(64);
            for (var k = i + 1; k < end; k++)
            {
                if (k > i + 1)
                {
                    sb.Append('\n');
                }

                var l = t[k];
                sb.Append(l.AsSpan(Math.Min(ind, Indent(l))));
            }

            codeText = sb.ToString();
            TrimBuilder(sb);
        }

        output.Add(new MdBlock(MdBlockKind.Code, s[i], s[closeAt >= 0 ? closeAt : to - 1])
        {
            Text = codeText,
            Info = info,
            FenceClosed = closeAt >= 0,
        });
        return closeAt >= 0 ? closeAt + 1 : to;
    }

    private static bool IsAll(ReadOnlySpan<char> span, char ch)
    {
        foreach (var c in span)
        {
            if (c != ch)
            {
                return false;
            }
        }

        return span.Length > 0;
    }

    // ---- headings / rules ----

    private static bool TryAtx(ReadOnlySpan<char> rest, out int level, out ReadOnlySpan<char> text)
    {
        level = 0;
        text = default;
        while (level < rest.Length && rest[level] == '#')
        {
            level++;
        }

        if (level is < 1 or > 6 || (level < rest.Length && rest[level] != ' '))
        {
            return false;
        }

        var body = rest[level..].Trim();
        var end = body.Length;
        while (end > 0 && body[end - 1] == '#')
        {
            end--;
        }

        if (end == 0)
        {
            body = [];
        }
        else if (end < body.Length && body[end - 1] == ' ')
        {
            body = body[..end].TrimEnd();
        }

        text = body;
        return true;
    }

    private static bool IsRule(ReadOnlySpan<char> rest)
    {
        if (rest.Length < 3 || (rest[0] != '-' && rest[0] != '*' && rest[0] != '_'))
        {
            return false;
        }

        var ch = rest[0];
        var count = 0;
        foreach (var c in rest)
        {
            if (c == ch)
            {
                count++;
            }
            else if (c != ' ')
            {
                return false;
            }
        }

        return count >= 3;
    }

    // ---- quote ----

    private static int Quote(ReadOnlySpan<string> t, ReadOnlySpan<int> s, int i, int to, List<MdBlock> output)
    {
        var (lines, srcs) = RentNestedLists(nesting);
        var j = i;
        var inFence = false;
        for (; j < to; j++)
        {
            var l = t[j];
            if (IsBlank(l))
            {
                break;
            }

            var ind = Indent(l);
            if (ind < 4 && ind < l.Length && l[ind] == '>')
            {
                var start = ind + 1;
                if (start < l.Length && l[start] == ' ')
                {
                    start++;
                }

                var content = start == 0 ? l : l[start..];
                if (TryFence(content.AsSpan().TrimStart(), out _, out _, out _))
                {
                    inFence = !inFence;
                }

                lines.Add(content);
                srcs.Add(s[j]);
                continue;
            }

            // Lazy continuation: only of a paragraph, never of a fence, and not when the line starts another block.
            if (inFence || lines.Count == 0 || StartsBlock(l))
            {
                break;
            }

            lines.Add(l);
            srcs.Add(s[j]);
        }

        var block = new MdBlock(MdBlockKind.Quote, s[i], s[j - 1]);
        ParseNested(lines, srcs, block.EnsureChildren());
        lines.Clear();
        srcs.Clear();
        output.Add(block);
        return j;
    }

    /// <summary>
    /// How deep quotes, list items and inline emphasis / link labels may nest before the rest is kept as plain text. The parser,
    /// and the renderer that walks its tree, recurse once per level, so an unbounded input (<c>&gt; &gt; &gt; ...</c> or a
    /// thousand nested <c>*</c> pairs, which a model can emit and a user can paste) would overflow the stack - which cannot be
    /// caught and ends the process. Real replies nest a handful of levels.
    /// </summary>
    private const int MaxNesting = 32;

    [ThreadStatic]
    private static int nesting;

    private static void ParseNested(List<string> lines, List<int> srcs, List<MdBlock> into)
    {
        if (nesting >= MaxNesting)
        {
            into.Add(new MdBlock(MdBlockKind.Paragraph, srcs[0], srcs[^1])
            {
                Inlines = [new MdInline(MdInlineKind.Text, Join(CollectionsMarshal.AsSpan(lines), 0, lines.Count))],
            });
            return;
        }

        nesting++;
        try
        {
            ParseCore(CollectionsMarshal.AsSpan(lines), CollectionsMarshal.AsSpan(srcs), 0, lines.Count, into, top: false);
        }
        finally
        {
            nesting--;
        }
    }

    private static MdInline[] ParseInner(string s, int start, int end)
    {
        if (end <= start)
        {
            return [];
        }

        if (nesting >= MaxNesting)
        {
            return [new MdInline(MdInlineKind.Text, start == 0 && end == s.Length ? s : s.Substring(start, end - start))];
        }

        nesting++;
        try
        {
            var inner = RentInlineList(nesting);
            ParseInlineRange(s, start, end, inner);
            var result = inner.Count == 0 ? [] : inner.ToArray();
            inner.Clear();
            return result;
        }
        finally
        {
            nesting--;
        }
    }

    private static bool StartsBlock(ReadOnlySpan<char> line)
    {
        var ind = Indent(line);
        if (ind >= 4 || ind >= line.Length)
        {
            return false;
        }

        var rest = line[ind..];
        return TryFence(rest, out _, out _, out _) || TryAtx(rest, out _, out _) || IsRule(rest) || rest[0] == '>' ||
            (TryListMarker(line, out var m) && !m.Empty && (!m.Ordered || m.Number == 1));
    }

    // ---- lists ----

    private readonly record struct ListMarker(int Indent, int ContentColumn, bool Ordered, int Number, char Delimiter, bool Empty);

    private static bool TryListMarker(ReadOnlySpan<char> line, out ListMarker marker)
    {
        marker = default;
        var ind = Indent(line);
        if (ind >= 4 || ind >= line.Length)
        {
            return false;
        }

        var c = line[ind];
        var pos = ind;
        var ordered = false;
        var number = 0;
        char delimiter;
        if (c is '-' or '+' or '*')
        {
            delimiter = c;
            pos++;
        }
        else if (char.IsAsciiDigit(c))
        {
            var digits = 0;
            while (pos < line.Length && char.IsAsciiDigit(line[pos]) && digits < 10)
            {
                number = unchecked(number * 10 + (line[pos] - '0'));
                pos++;
                digits++;
            }

            if (digits > 9 || pos >= line.Length || (line[pos] != '.' && line[pos] != ')'))
            {
                return false;
            }

            ordered = true;
            delimiter = line[pos];
            pos++;
        }
        else
        {
            return false;
        }

        if (pos == line.Length)
        {
            marker = new ListMarker(ind, pos + 1, ordered, number, delimiter, true);
            return true;
        }

        if (line[pos] != ' ')
        {
            return false;
        }

        var spaces = 0;
        while (pos + spaces < line.Length && line[pos + spaces] == ' ')
        {
            spaces++;
        }

        var empty = pos + spaces == line.Length;
        // 5+ spaces after the marker means the content is an indented code block: content starts after one space.
        var width = spaces >= 5 || empty ? 1 : spaces;
        marker = new ListMarker(ind, pos + width, ordered, number, delimiter, empty);
        return true;
    }

    private static int List(ReadOnlySpan<string> t, ReadOnlySpan<int> s, int i, int to, List<MdBlock> output)
    {
        TryListMarker(t[i], out var first);
        var list = new MdBlock(MdBlockKind.List, s[i], s[i]) { Ordered = first.Ordered };
        var items = list.EnsureItems();
        var j = i;
        while (true)
        {
            TryListMarker(t[j], out var marker);
            j = ListItem(t, s, j, to, marker, list, items);

            var k = j;
            while (k < to && IsBlank(t[k]))
            {
                k++;
            }

            if (k < to && TryListMarker(t[k], out var next) && next.Ordered == first.Ordered && next.Delimiter == first.Delimiter &&
                next.Indent < marker.ContentColumn)
            {
                j = k;
                continue;
            }

            break;
        }

        list.EndLine = items[^1].EndLine;
        output.Add(list);
        return j;
    }

    private static int ListItem(ReadOnlySpan<string> t, ReadOnlySpan<int> s, int i, int to, ListMarker marker, MdBlock list, List<MdListItem> items)
    {
        var content = marker.ContentColumn;
        var (lines, srcs) = RentNestedLists(nesting);
        var firstText = marker.Empty ? "" : t[i][Math.Min(content, t[i].Length)..];

        bool? isChecked = null;
        if (firstText.Length >= 3 && firstText[0] == '[' && firstText[2] == ']' && (firstText.Length == 3 || firstText[3] == ' ') &&
            firstText[1] is ' ' or 'x' or 'X')
        {
            isChecked = firstText[1] != ' ';
            firstText = firstText.Length > 4 ? firstText[4..] : "";
        }

        lines.Add(firstText);
        srcs.Add(s[i]);
        var j = i + 1;
        var lastNonBlank = i;
        var inFence = TryFence(firstText.AsSpan().TrimStart(), out _, out _, out _);
        for (; j < to; j++)
        {
            var l = t[j];
            if (IsBlank(l))
            {
                // A blank line stays in the item only when the next non-blank line is indented into it.
                var k = j + 1;
                while (k < to && IsBlank(t[k]))
                {
                    k++;
                }

                if (k < to && Indent(t[k]) >= content)
                {
                    for (; j < k; j++)
                    {
                        lines.Add("");
                        srcs.Add(s[j]);
                    }

                    j--;
                    continue;
                }

                break;
            }

            var ind = Indent(l);
            if (ind >= content)
            {
                var stripped = l[content..];
                if (TryFence(stripped.AsSpan().TrimStart(), out _, out _, out _))
                {
                    inFence = !inFence;
                }

                lines.Add(stripped);
                srcs.Add(s[j]);
                lastNonBlank = j;
                continue;
            }

            // Lazy continuation of the item's paragraph.
            if (!inFence && !IsBlank(lines[^1]) && !StartsBlock(l) && !TryListMarker(l, out _))
            {
                var trimStart = l.AsSpan().TrimStart();
                lines.Add(trimStart.Length == l.Length ? l : trimStart.ToString());
                srcs.Add(s[j]);
                lastNonBlank = j;
                continue;
            }

            break;
        }

        var item = new MdListItem { Number = list.Ordered ? marker.Number : null, Checked = isChecked, StartLine = s[i] };
        ParseNested(lines, srcs, item.Blocks);
        lines.Clear();
        srcs.Clear();
        item.EndLine = s[lastNonBlank];
        items.Add(item);
        return j;
    }

    // ---- html ----

    private static readonly HashSet<string> HtmlBlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "div", "p", "details", "summary", "table", "thead", "tbody", "tr", "td", "th", "ul", "ol", "li", "pre", "h1", "h2", "h3",
        "h4", "h5", "h6", "br", "hr", "img", "center", "section", "article", "blockquote", "script", "style", "picture", "figure",
        "figcaption", "nav", "header", "footer", "aside", "dl", "dt", "dd", "form", "iframe", "video", "audio",
    };

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> HtmlBlockTagLookup =
        HtmlBlockTags.GetAlternateLookup<ReadOnlySpan<char>>();

    private static bool IsHtmlStart(ReadOnlySpan<char> rest)
    {
        if (rest.Length < 2 || rest[0] != '<')
        {
            return false;
        }

        if (rest.StartsWith("<!--") || rest[1] == '?' || rest[1] == '!')
        {
            return true;
        }

        var p = rest[1] == '/' ? 2 : 1;
        var q = p;
        while (q < rest.Length && char.IsAsciiLetterOrDigit(rest[q]))
        {
            q++;
        }

        if (q == p || (q < rest.Length && rest[q] is not (' ' or '>' or '/')))
        {
            return false;
        }

        return HtmlBlockTagLookup.Contains(rest[p..q]);
    }

    private static int Html(ReadOnlySpan<string> t, ReadOnlySpan<int> s, int i, int to, List<MdBlock> output)
    {
        var comment = t[i].AsSpan().TrimStart().StartsWith("<!--");
        var j = i;
        if (comment)
        {
            while (j < to && !t[j].Contains("-->", StringComparison.Ordinal))
            {
                j++;
            }

            j = Math.Min(j, to - 1);
        }
        else
        {
            while (j + 1 < to && !IsBlank(t[j + 1]))
            {
                j++;
            }
        }

        output.Add(new MdBlock(MdBlockKind.Html, s[i], s[j]) { Text = Join(t, i, j + 1) });
        return j + 1;
    }

    // ---- paragraph ----

    private static int Paragraph(ReadOnlySpan<string> t, ReadOnlySpan<int> s, int i, int to, List<MdBlock> output)
    {
        var j = i + 1;
        var level = 0;
        for (; j < to; j++)
        {
            var l = t[j];
            if (IsBlank(l))
            {
                break;
            }

            var ind = Indent(l);
            if (ind < 4)
            {
                var rest = l.AsSpan(ind).TrimEnd();
                if (rest.Length > 0 && (IsAll(rest, '=') || IsAll(rest, '-')))
                {
                    level = rest[0] == '=' ? 1 : 2;
                    break;
                }

                if (StartsBlock(l))
                {
                    break;
                }
            }
        }

        string text;
        if (j == i + 1)
        {
            var first = t[i];
            var ind = Indent(first);
            var trimmed = first.AsSpan(ind).TrimEnd();
            text = trimmed.Length == first.Length ? first : trimmed.ToString();
        }
        else
        {
            var sb = RentBuilder(128);
            for (var k = i; k < j; k++)
            {
                if (k > i)
                {
                    sb.Append('\n');
                }

                sb.Append(t[k].AsSpan(Indent(t[k])));
            }

            var len = sb.Length;
            while (len > 0 && char.IsWhiteSpace(sb[len - 1]))
            {
                len--;
            }

            text = sb.ToString(0, len);
            TrimBuilder(sb);
        }

        if (level > 0)
        {
            output.Add(new MdBlock(MdBlockKind.Heading, s[i], s[j]) { Level = level, Inlines = ParseInlines(text) });
            return j + 1;
        }

        output.Add(new MdBlock(MdBlockKind.Paragraph, s[i], s[j - 1]) { Inlines = ParseInlines(text) });
        return j;
    }

    // ---- tables ----

    private static bool TryTable(ReadOnlySpan<string> t, ReadOnlySpan<int> s, int i, int to, List<MdBlock> output, out int next)
    {
        next = i;
        if (Indent(t[i + 1]) >= 4)
        {
            return false;
        }

        var delimCells = SplitRow(t[i + 1]);
        if (delimCells.Count == 0)
        {
            return false;
        }

        var aligns = new MdAlign[delimCells.Count];
        for (var c = 0; c < delimCells.Count; c++)
        {
            var cell = delimCells[c].AsSpan().Trim();
            if (cell.Length == 0)
            {
                return false;
            }

            var left = cell[0] == ':';
            var right = cell[^1] == ':';
            var dashes = cell.Trim(':');
            if (dashes.Length == 0 || !IsAll(dashes, '-'))
            {
                return false;
            }

            aligns[c] = left && right ? MdAlign.Center : left ? MdAlign.Left : right ? MdAlign.Right : MdAlign.None;
        }

        var header = SplitRow(t[i]);
        if (header.Count != delimCells.Count)
        {
            return false;
        }

        var block = new MdBlock(MdBlockKind.Table, s[i], s[i + 1]) { Aligns = aligns };
        var headerList = block.EnsureHeader(aligns.Length);
        for (var c = 0; c < header.Count; c++)
        {
            headerList.Add(ParseInlines(header[c]));
        }

        var rows = block.EnsureRows();
        var j = i + 2;
        for (; j < to; j++)
        {
            var l = t[j];
            if (IsBlank(l) || StartsBlock(l))
            {
                break;
            }

            var cells = SplitRow(l);
            var row = new IReadOnlyList<MdInline>[aligns.Length];
            for (var c = 0; c < aligns.Length; c++)
            {
                row[c] = c < cells.Count ? ParseInlines(cells[c]) : [];
            }

            rows.Add(row);
            block.EndLine = s[j];
        }

        output.Add(block);
        next = j;
        return true;
    }

    private static List<string> SplitRow(string line)
    {
        var text = line.AsSpan().Trim();
        var cells = new List<string>(4);
        if (text.Length == 0)
        {
            return cells;
        }

        var start = text[0] == '|' ? 1 : 0;
        if (text.IndexOf("\\|") < 0)
        {
            var rest = text[start..];
            while (rest.Length > 0)
            {
                var pipe = rest.IndexOf('|');
                if (pipe < 0)
                {
                    var last = rest.Trim();
                    if (last.Length > 0)
                    {
                        cells.Add(last.ToString());
                    }

                    break;
                }

                var cell = rest[..pipe].Trim();
                cells.Add(cell.Length == 0 ? string.Empty : cell.ToString());
                rest = rest[(pipe + 1)..];
            }

            return cells;
        }

        var sb = RentBuilder(text.Length);
        for (var p = start; p < text.Length; p++)
        {
            var c = text[p];
            if (c == '\\' && p + 1 < text.Length && text[p + 1] == '|')
            {
                sb.Append('|');
                p++;
            }
            else if (c == '|')
            {
                cells.Add(TrimmedString(sb));
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }

        // A trailing pipe leaves an empty remainder that is not a cell.
        if (sb.Length > 0 && !IsBlank(sb))
        {
            cells.Add(TrimmedString(sb));
        }

        TrimBuilder(sb);
        return cells;
    }

    private static string TrimmedString(StringBuilder sb)
    {
        var start = 0;
        var end = sb.Length;
        while (start < end && char.IsWhiteSpace(sb[start]))
        {
            start++;
        }

        while (end > start && char.IsWhiteSpace(sb[end - 1]))
        {
            end--;
        }

        return start == end ? string.Empty : sb.ToString(start, end - start);
    }

    private static bool IsBlank(StringBuilder sb)
    {
        for (var i = 0; i < sb.Length; i++)
        {
            if (!char.IsWhiteSpace(sb[i]))
            {
                return false;
            }
        }

        return true;
    }

    // ---- inlines ----

    public static IReadOnlyList<MdInline> ParseInlines(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var span = text.AsSpan();
        var hasHttp = span.Contains("http", StringComparison.Ordinal);
        var specials = hasHttp ? InlineSpecialWithUrl : InlineSpecialNoUrl;
        if (span.IndexOfAny(specials) < 0)
        {
            return [new MdInline(MdInlineKind.Text, text)];
        }

        var list = RentInlineList(nesting);
        ParseInlineRange(text, 0, text.Length, list);
        var result = list.Count == 0 ? [] : list.ToArray();
        list.Clear();
        return result;
    }

    private static bool IsAsciiPunct(char c) => c is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~';

    private static readonly MdInline SoftBreakInline = new(MdInlineKind.SoftBreak);
    private static readonly MdInline LineBreakInline = new(MdInlineKind.LineBreak);

    private static void Flush(StringBuilder sb, List<MdInline> o)
    {
        if (sb.Length > 0)
        {
            o.Add(new MdInline(MdInlineKind.Text, sb.ToString()));
            sb.Clear();
        }
    }

    private static readonly SearchValues<char> InlineSpecialNoUrl = SearchValues.Create("\\&`*_~!$[<\n");
    private static readonly SearchValues<char> InlineSpecialWithUrl = SearchValues.Create("\\&`*_~!$[<\nh");

    private static void ParseInlineRange(string s, int start, int end, List<MdInline> o)
    {
        if (end <= start)
        {
            return;
        }

        var span = s.AsSpan(start, end - start);
        var hasHttp = span.Contains("http", StringComparison.Ordinal);
        var specials = hasHttp ? InlineSpecialWithUrl : InlineSpecialNoUrl;
        var firstSpecial = span.IndexOfAny(specials);
        if (firstSpecial < 0)
        {
            o.Add(new MdInline(MdInlineKind.Text, start == 0 && end == s.Length ? s : s.Substring(start, end - start)));
            return;
        }

        var sb = RentInlineBuilder(nesting);
        try
        {
        if (firstSpecial > 0)
        {
            sb.Append(s, start, firstSpecial);
        }

        var i = start + firstSpecial;
        while (i < end)
        {
            var c = s[i];
            switch (c)
            {
                case '\\':
                    if (i + 1 < end && s[i + 1] == '\n')
                    {
                        Flush(sb, o);
                        o.Add(LineBreakInline);
                        i += 2;
                        while (i < end && s[i] == ' ')
                        {
                            i++;
                        }

                        continue;
                    }

                    if (i + 1 < end && IsAsciiPunct(s[i + 1]))
                    {
                        sb.Append(s[i + 1]);
                        i += 2;
                        continue;
                    }

                    sb.Append(c);
                    i++;
                    break;
                case '&':
                    // A character reference is one character to the reader, not five (see MarkdownEntities).
                    if (MarkdownEntities.TryDecode(s.AsSpan(), i, end, out var reference, out var referenceLength))
                    {
                        sb.Append(reference);
                        i += referenceLength;
                        continue;
                    }

                    sb.Append(c);
                    i++;
                    break;
                case '`':
                    i = CodeSpan(s, i, end, sb, o);
                    break;
                case '*':
                case '_':
                case '~':
                    i = Emphasis(s, start, i, end, c, sb, o);
                    break;
                case '!':
                    if (i + 1 < end && s[i + 1] == '[' && TryLink(s, i + 1, end, o, sb, out var imageEnd, image: true))
                    {
                        i = imageEnd;
                    }
                    else
                    {
                        sb.Append(c);
                        i++;
                    }

                    break;
                case '$':
                    if (TryMath(s, i, end, o, sb, out var mathEnd))
                    {
                        i = mathEnd;
                    }
                    else
                    {
                        sb.Append(c);
                        i++;
                    }

                    break;
                case '[':
                    if (TryFootnote(s, i, end, o, sb, out var noteEnd))
                    {
                        i = noteEnd;
                    }
                    else if (TryLink(s, i, end, o, sb, out var linkEnd))
                    {
                        i = linkEnd;
                    }
                    else
                    {
                        sb.Append(c);
                        i++;
                    }

                    break;
                case '<':
                    if (TryAutolink(s, i, end, o, sb, out var autoEnd))
                    {
                        i = autoEnd;
                    }
                    else
                    {
                        sb.Append(c);
                        i++;
                    }

                    break;
                case '\n':
                {
                    var trailing = 0;
                    while (sb.Length - trailing > 0 && sb[sb.Length - 1 - trailing] == ' ')
                    {
                        trailing++;
                    }

                    sb.Length -= trailing;
                    Flush(sb, o);
                    o.Add(trailing >= 2 ? LineBreakInline : SoftBreakInline);
                    i++;
                    while (i < end && s[i] == ' ')
                    {
                        i++;
                    }

                    break;
                }

                case 'h':
                    if (hasHttp && (i == start || !char.IsLetterOrDigit(s[i - 1])) && TryBareUrl(s, i, end, o, sb, out var urlEnd))
                    {
                        i = urlEnd;
                    }
                    else
                    {
                        sb.Append(c);
                        i++;
                    }

                    break;
                default:
                {
                    var nextSpecial = s.AsSpan(i, end - i).IndexOfAny(specials);
                    if (nextSpecial < 0)
                    {
                        sb.Append(s, i, end - i);
                        i = end;
                    }
                    else if (nextSpecial == 0)
                    {
                        sb.Append(c);
                        i++;
                    }
                    else
                    {
                        sb.Append(s, i, nextSpecial);
                        i += nextSpecial;
                    }

                    break;
                }
            }
        }

        Flush(sb, o);
        }
        finally
        {
            ReleaseInlineBuilder(sb);
        }
    }

    /// <summary>
    /// <c>$…$</c> (inline) or <c>$$…$$</c> (display, may span lines). An inline formula needs a non-blank character right after the
    /// opening and before the closing dollar, and no digit right after the closing one, so prices ("$5 and $10") stay text.
    /// </summary>
    private static bool TryMath(string s, int open, int end, List<MdInline> o, StringBuilder sb, out int next)
    {
        next = open;
        var display = open + 1 < end && s[open + 1] == '$';
        var start = open + (display ? 2 : 1);
        if (start >= end)
        {
            return false;
        }

        int close;
        if (display)
        {
            close = s.IndexOf("$$", start, end - start, StringComparison.Ordinal);
            if (close <= start)
            {
                return false;
            }
        }
        else
        {
            if (char.IsWhiteSpace(s[start]))
            {
                return false;
            }

            close = -1;
            for (var i = start; i < end; i++)
            {
                if (s[i] == '\\')
                {
                    i++;
                    continue;
                }

                if (s[i] == '\n')
                {
                    return false;
                }

                if (s[i] == '$')
                {
                    close = i;
                    break;
                }
            }

            if (close <= start || char.IsWhiteSpace(s[close - 1]) || (close + 1 < end && char.IsLetterOrDigit(s[close + 1])))
            {
                return false;
            }
        }

        Flush(sb, o);
        o.Add(new MdInline(MdInlineKind.Math, s.Substring(start, close - start).Replace('\n', ' '), display ? "display" : null));
        next = close + (display ? 2 : 1);
        return true;
    }

    /// <summary>A footnote reference <c>[^label]</c>; the definition (<c>[^label]: text</c>) is recognized by the renderer.</summary>
    private static bool TryFootnote(string s, int open, int end, List<MdInline> o, StringBuilder sb, out int next)
    {
        next = open;
        if (open + 3 >= end || s[open + 1] != '^')
        {
            return false;
        }

        var close = open + 2;
        while (close < end && s[close] != ']' && s[close] != '[' && !char.IsWhiteSpace(s[close]) && close - open < 40)
        {
            close++;
        }

        if (close >= end || s[close] != ']' || close == open + 2)
        {
            return false;
        }

        Flush(sb, o);
        o.Add(new MdInline(MdInlineKind.Footnote, s.Substring(open + 2, close - open - 2)));
        next = close + 1;
        return true;
    }

    private static int CodeSpan(string s, int i, int end, StringBuilder sb, List<MdInline> o)
    {
        var n = 1;
        while (i + n < end && s[i + n] == '`')
        {
            n++;
        }

        var k = i + n;
        while (k < end)
        {
            if (s[k] != '`')
            {
                k++;
                continue;
            }

            var r = 1;
            while (k + r < end && s[k + r] == '`')
            {
                r++;
            }

            if (r == n)
            {
                var contentStart = i + n;
                var contentLen = k - contentStart;
                var contentSpan = s.AsSpan(contentStart, contentLen);
                string content;
                if (!contentSpan.Contains('\n'))
                {
                    if (contentSpan.Length >= 2 && contentSpan[0] == ' ' && contentSpan[^1] == ' ' && contentSpan.Trim().Length > 0)
                    {
                        content = s.Substring(contentStart + 1, contentLen - 2);
                    }
                    else
                    {
                        content = contentStart == 0 && contentLen == s.Length ? s : s.Substring(contentStart, contentLen);
                    }
                }
                else
                {
                    content = s.Substring(contentStart, contentLen).Replace('\n', ' ');
                    if (content.Length >= 2 && content[0] == ' ' && content[^1] == ' ' && content.AsSpan().Trim().Length > 0)
                    {
                        content = content[1..^1];
                    }
                }

                Flush(sb, o);
                o.Add(new MdInline(MdInlineKind.Code, content));
                return k + r;
            }

            k += r;
        }

        sb.Append('`', n);
        return i + n;
    }

    private static int Emphasis(string s, int start, int i, int end, char c, StringBuilder sb, List<MdInline> o)
    {
        var run = 1;
        while (i + run < end && s[i + run] == c)
        {
            run++;
        }

        var afterRun = i + run;
        if (c == '~' && run != 2)
        {
            sb.Append(c, run);
            return afterRun;
        }

        var canOpen = afterRun < end && !char.IsWhiteSpace(s[afterRun]);
        if (c == '_' && i > start && char.IsLetterOrDigit(s[i - 1]))
        {
            canOpen = false;
        }

        if (!canOpen)
        {
            sb.Append(c, run);
            return afterRun;
        }

        var max = c == '~' ? 2 : 3;
        for (var n = Math.Min(run, max); n >= 1; n--)
        {
            var close = FindClose(s, afterRun, end, c, n);
            if (close < 0)
            {
                continue;
            }

            sb.Append(c, run - n);
            Flush(sb, o);
            var inner = ParseInner(s, afterRun, close);
            MdInline node;
            if (c == '~')
            {
                node = new MdInline(MdInlineKind.Strike, children: inner);
            }
            else if (n == 1)
            {
                node = new MdInline(MdInlineKind.Italic, children: inner);
            }
            else if (n == 2)
            {
                node = new MdInline(MdInlineKind.Bold, children: inner);
            }
            else
            {
                node = new MdInline(MdInlineKind.Bold, children: [new MdInline(MdInlineKind.Italic, children: inner)]);
            }

            o.Add(node);
            return close + n;
        }

        sb.Append(c, run);
        return afterRun;
    }

    /// <summary>Index of the first char of the closing n-run (the last n chars of a longer run), or -1.</summary>
    private static int FindClose(string s, int from, int end, char c, int n)
    {
        var j = from;
        while (j < end)
        {
            var ch = s[j];
            if (ch == '\\')
            {
                j += 2;
                continue;
            }

            if (ch == '`')
            {
                var r = 1;
                while (j + r < end && s[j + r] == '`')
                {
                    r++;
                }

                var found = -1;
                var k = j + r;
                while (k < end)
                {
                    if (s[k] != '`')
                    {
                        k++;
                        continue;
                    }

                    var r2 = 1;
                    while (k + r2 < end && s[k + r2] == '`')
                    {
                        r2++;
                    }

                    if (r2 == r)
                    {
                        found = k + r2;
                        break;
                    }

                    k += r2;
                }

                j = found >= 0 ? found : j + r;
                continue;
            }

            if (ch == c)
            {
                var r = 1;
                while (j + r < end && s[j + r] == c)
                {
                    r++;
                }

                var canClose = j > from && !char.IsWhiteSpace(s[j - 1]) && r >= n;
                if (canClose && c == '_' && j + r < end && char.IsLetterOrDigit(s[j + r]))
                {
                    canClose = false;
                }

                if (canClose)
                {
                    return j + (r - n);
                }

                j += r;
                continue;
            }

            j++;
        }

        return -1;
    }

    private static bool TryLink(string s, int open, int end, List<MdInline> o, StringBuilder sb, out int next, bool image = false)
    {
        next = open;
        var depth = 0;
        var close = -1;
        Span<char> tickBuf = stackalloc char[32];
        for (var j = open; j < end; j++)
        {
            var ch = s[j];
            if (ch == '\\')
            {
                j++;
            }
            else if (ch == '`')
            {
                var r = 1;
                while (j + r < end && s[j + r] == '`')
                {
                    r++;
                }

                var ticks = r <= tickBuf.Length ? tickBuf[..r] : new char[r];
                ticks.Fill('`');
                var rel = s.AsSpan(j + r, end - j - r).IndexOf(ticks);
                j = rel >= 0 ? j + r + rel + r - 1 : j + r - 1;
            }
            else if (ch == '[')
            {
                depth++;
            }
            else if (ch == ']')
            {
                depth--;
                if (depth == 0)
                {
                    close = j;
                    break;
                }
            }
        }

        if (close < 0 || close + 1 >= end || s[close + 1] != '(')
        {
            return false;
        }

        var p = close + 2;
        while (p < end && s[p] == ' ')
        {
            p++;
        }

        string url;
        if (p < end && s[p] == '<')
        {
            var gt = s.IndexOf('>', p + 1, end - p - 1);
            if (gt < 0)
            {
                return false;
            }

            url = s.Substring(p + 1, gt - p - 1);
            p = gt + 1;
        }
        else
        {
            var urlStart = p;
            var parens = 0;
            while (p < end && s[p] != ' ' && s[p] != '\n')
            {
                if (s[p] == '\\' && p + 1 < end)
                {
                    p++;
                }
                else if (s[p] == '(')
                {
                    parens++;
                }
                else if (s[p] == ')')
                {
                    if (parens == 0)
                    {
                        break;
                    }

                    parens--;
                }

                p++;
            }

            url = s.Substring(urlStart, p - urlStart);
        }

        while (p < end && s[p] == ' ')
        {
            p++;
        }

        if (p < end && (s[p] == '"' || s[p] == '\''))
        {
            var q = s.IndexOf(s[p], p + 1, end - p - 1);
            if (q < 0)
            {
                return false;
            }

            p = q + 1;
            while (p < end && s[p] == ' ')
            {
                p++;
            }
        }

        if (p >= end || s[p] != ')')
        {
            return false;
        }

        Flush(sb, o);
        var label = ParseInner(s, open + 1, close);
        o.Add(new MdInline(image ? MdInlineKind.Image : MdInlineKind.Link, url: Unescape(url), children: label));
        next = p + 1;
        return true;
    }

    private static string Unescape(string url)
    {
        if (url.IndexOf('\\') < 0)
        {
            return url;
        }

        var sb = RentBuilder(url.Length);
        for (var i = 0; i < url.Length; i++)
        {
            if (url[i] == '\\' && i + 1 < url.Length && IsAsciiPunct(url[i + 1]))
            {
                i++;
            }

            sb.Append(url[i]);
        }

        var result = sb.ToString();
        TrimBuilder(sb);
        return result;
    }

    private static bool TryAutolink(string s, int open, int end, List<MdInline> o, StringBuilder sb, out int next)
    {
        next = open;
        var gt = s.IndexOf('>', open + 1, end - open - 1);
        if (gt < 0)
        {
            return false;
        }

        var bodySpan = s.AsSpan(open + 1, gt - open - 1);
        if (bodySpan.Length == 0 || bodySpan.IndexOfAny(" \n<") >= 0)
        {
            return false;
        }

        var colon = bodySpan.IndexOf(':');
        var at = bodySpan.IndexOf('@');
        string? body = null;
        string? url = null;
        if (colon >= 2 && char.IsAsciiLetter(bodySpan[0]) && colon < bodySpan.Length - 1)
        {
            body = bodySpan.ToString();
            url = body;
        }
        else if (at > 0 && at < bodySpan.Length - 1)
        {
            body = bodySpan.ToString();
            url = "mailto:" + body;
        }

        if (url is null || body is null)
        {
            return false;
        }

        Flush(sb, o);
        o.Add(new MdInline(MdInlineKind.Link, url: url, children: [new MdInline(MdInlineKind.Text, body)]));
        next = gt + 1;
        return true;
    }

    private static bool TryBareUrl(string s, int i, int end, List<MdInline> o, StringBuilder sb, out int next)
    {
        next = i;
        var span = s.AsSpan(i, end - i);
        var schemeLen = span.StartsWith("https://", StringComparison.Ordinal) ? 8 : span.StartsWith("http://", StringComparison.Ordinal) ? 7 : 0;
        if (schemeLen == 0)
        {
            return false;
        }

        var q = i;
        while (q < end && !char.IsWhiteSpace(s[q]) && s[q] != '<')
        {
            q++;
        }

        while (q > i)
        {
            var last = s[q - 1];
            if (last is '.' or ',' or ';' or ':' or '!' or '?' or '*' or '_' or '~' or '\'' or '"')
            {
                q--;
            }
            else if (last == ')' && s.AsSpan(i, q - i).Count('(') < s.AsSpan(i, q - i).Count(')'))
            {
                q--;
            }
            else
            {
                break;
            }
        }

        if (q - i <= schemeLen)
        {
            return false;
        }

        Flush(sb, o);
        var url = s.Substring(i, q - i);
        o.Add(new MdInline(MdInlineKind.Link, url: url, children: [new MdInline(MdInlineKind.Text, url)]));
        next = q;
        return true;
    }
}
