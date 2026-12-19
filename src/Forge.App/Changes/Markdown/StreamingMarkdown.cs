using System.Text;

namespace Forge.App.Changes.Markdown;

/// <summary>
/// The Markdown of one streaming reply as it grows: a committed block prefix, published once and never re-parsed, plus the
/// live region after the last block boundary, re-parsed on every append.
/// <para>The block boundary is the last blank line outside a fenced code block. A block that can still absorb following lines
/// (<see cref="MdBlockKind.List"/>, indented code, an HTML block) is not committed at that boundary: the prefix then ends on
/// that block's first line and the next append re-parses it, so a loose list is never rendered as two lists while it streams.
/// </para>
/// <para><see cref="Complete"/> commits the trailing line and ensures the completed AST matches a single final
/// <see cref="MarkdownBlockParser.Parse"/> of every line (re-parsing the full text whenever a fragment, indented code, HTML
/// block, or open fence was encountered), so a completed document renders identically while keeping zero dead build buffers
/// once finalized.</para>
/// </summary>
internal sealed class StreamingMarkdown
{
    /// <summary>
    /// A live region that is a single paragraph longer than this is committed in line-aligned fragments. Without it every
    /// frame would re-parse and re-shape the whole paragraph, which is quadratic in the length of the reply; the fragments are
    /// ordinary paragraph lines, and <see cref="Complete"/> merges them back into one paragraph if the reply ends there.
    /// </summary>
    private const int ParagraphFragmentLimit = 4096;

    private readonly List<MdBlock> stable = [];
    private StreamState? streaming;
    private int completeLines;
    private bool hasContent;
    private bool completed;
    private string? text;

    /// <summary>Every character appended so far, exactly as it arrived: what the copy button puts on the clipboard.</summary>
    public string Source => text ??= streaming?.Source.ToString() ?? string.Empty;

    /// <summary>Total character count appended so far without materializing <see cref="Source"/>.</summary>
    public int SourceLength => text?.Length ?? streaming?.Source.Length ?? 0;

    /// <summary>
    /// Estimates wrapped line count without materializing <see cref="Source"/> while streaming.
    /// </summary>
    public int EstimateLineCount(int charsPerLine)
    {
        var width = Math.Max(1, charsPerLine);
        if (text is { } materialized)
        {
            return EstimateSpanLines(materialized.AsSpan(), width);
        }

        if (streaming is not { } state || state.Source.Length == 0)
        {
            return 1;
        }

        var lines = 1;
        var column = 0;
        foreach (var chunk in state.Source.GetChunks())
        {
            var span = chunk.Span;
            for (var i = 0; i < span.Length; i++)
            {
                if (span[i] == '\n')
                {
                    lines++;
                    column = 0;
                }
                else
                {
                    column++;
                    if (column >= width)
                    {
                        lines++;
                        column = 0;
                    }
                }
            }
        }

        return lines;
    }

    private static int EstimateSpanLines(ReadOnlySpan<char> span, int width)
    {
        var lines = 1;
        var column = 0;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] == '\n')
            {
                lines++;
                column = 0;
            }
            else
            {
                column++;
                if (column >= width)
                {
                    lines++;
                    column = 0;
                }
            }
        }

        return lines;
    }

    /// <summary>
    /// The parsed blocks of the lines before the live boundary. Append-only: an index published here keeps its meaning
    /// and its rendered control for the rest of the reply.
    /// </summary>
    public IReadOnlyList<MdBlock> Stable => stable;

    /// <summary>The parsed blocks of everything after the last committed boundary, including the line still being written.</summary>
    public IReadOnlyList<MdBlock> Live => streaming?.Live ?? (IReadOnlyList<MdBlock>)[];

    /// <summary>Nothing has been appended yet.</summary>
    public bool IsEmpty => !hasContent;

    /// <summary>
    /// How many lines have ended (with a newline, or by <see cref="Complete"/>). A line numbered at most this never changes
    /// again, so a renderer may keep what it built from such lines - a table row, or a list item another item follows.
    /// </summary>
    public int CompleteLines => completeLines;

    /// <summary>
    /// Bumped whenever <see cref="Stable"/> stops being an extension of what it was - the one time that happens is a
    /// <see cref="Complete"/> that replaced the incremental parse - so a renderer compares one number instead of every block.
    /// </summary>
    public int Revision { get; private set; }

    /// <summary>Whether two blocks from this source are the same block, so a renderer may keep the control it already built.</summary>
    internal static bool SameBlock(MdBlock left, MdBlock right) =>
        left.Kind == right.Kind && left.StartLine == right.StartLine && left.EndLine == right.EndLine &&
        left.FenceClosed == right.FenceClosed;

    /// <summary>Appends one streamed chunk and re-parses only what is not committed yet.</summary>
    public void Append(string chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        if (chunk.Length == 0 || completed)
        {
            return;
        }

        hasContent = true;
        text = null;
        var state = streaming ??= new StreamState();
        state.Source.Append(chunk);
        var rest = chunk.AsSpan();
        while (true)
        {
            var end = rest.IndexOf('\n');
            AppendLineText(state.Line, end < 0 ? rest : rest[..end]);
            if (end < 0)
            {
                break;
            }

            state.Lines.Add(state.Line.ToString());
            completeLines = state.Lines.Count;
            state.Line.Clear();
            rest = rest[(end + 1)..];
        }

        Scan(state);
        Commit(state);
        ParseLive(state);
    }

    /// <summary>
    /// Closes the reply: the unfinished line becomes a line, and the final AST is produced with <c>final: true</c> (closing any
    /// trailing open fence). Releases all incremental build buffers. Idempotent.
    /// </summary>
    public void Complete()
    {
        if (completed)
        {
            return;
        }

        completed = true;
        var state = streaming;
        if (state is null)
        {
            text ??= string.Empty;
            return;
        }

        if (state.Line.Length > 0)
        {
            state.Lines.Add(state.Line.ToString());
            completeLines = state.Lines.Count;
            state.Line.Clear();
            Scan(state);
        }

        if (state.NeedsFinalReparse || state.FenceLength > 0)
        {
            var whole = MarkdownBlockParser.Parse(state.Lines, final: true);
            if (!SameSequence(state.Live, whole))
            {
                stable.Clear();
                stable.AddRange(whole);
                Revision++;
            }
            else
            {
                stable.AddRange(state.Live);
            }
        }
        else if (state.StableLine < state.Lines.Count)
        {
            state.Slice.Clear();
            for (var index = state.StableLine; index < state.Lines.Count; index++)
            {
                state.Slice.Add(state.Lines[index]);
            }

            MarkdownBlockParser.ParseInto(state.Slice, stable, state.StableLine + 1, top: state.StableLine == 0, final: true);
        }
        else if (state.Live.Count > 0)
        {
            stable.AddRange(state.Live);
        }

        // Release all incremental build buffers now that the reply is immutable.
        text ??= state.Source.ToString();
        streaming = null;
    }

    /// <summary>Adds one stretch of a line (no newline in it) to the line being written, dropping carriage returns.</summary>
    private static void AppendLineText(StringBuilder line, ReadOnlySpan<char> part)
    {
        while (true)
        {
            var cr = part.IndexOf('\r');
            if (cr < 0)
            {
                line.Append(part);
                return;
            }

            line.Append(part[..cr]);
            part = part[(cr + 1)..];
        }
    }

    /// <summary>Scans the lines that ended since the last call for fences and for the latest block boundary.</summary>
    private static void Scan(StreamState state)
    {
        var lines = state.Lines;
        for (; state.Scanned < lines.Count; state.Scanned++)
        {
            var current = lines[state.Scanned];
            if (state.FenceLength > 0)
            {
                if (ClosesFence(state, current))
                {
                    state.FenceLength = 0;
                }

                continue;
            }

            if (TryOpenFence(current, out var ch, out var length))
            {
                state.FenceChar = ch;
                state.FenceLength = length;
                continue;
            }

            if (state.Scanned == 0 && current.AsSpan().TrimEnd().SequenceEqual("---"))
            {
                state.NeedsFinalReparse = true;
            }

            if (IsBlank(current))
            {
                state.Boundary = state.Scanned + 1;
            }
        }
    }

    /// <summary>Moves the block boundary into the committed prefix, keeping a block that can still grow in the live region.</summary>
    private void Commit(StreamState state)
    {
        if (state.Boundary <= state.StableLine)
        {
            return;
        }

        var parsed = ParseRange(state, state.StableLine, state.Boundary);
        var count = parsed.Count;
        if (count > 0 && Extends(state, parsed[^1], state.Boundary))
        {
            // The block can still absorb what follows, so it stays live until one line decides it.
            count--;
        }

        for (var index = 0; index < count; index++)
        {
            var block = parsed[index];
            if (block.Kind == MdBlockKind.Html ||
                (block.Kind == MdBlockKind.Code && Indent(state.Lines[block.StartLine - 1]) >= 4))
            {
                state.NeedsFinalReparse = true;
            }

            stable.Add(block);
        }

        if (count == parsed.Count)
        {
            state.StableLine = state.Boundary;
        }
        else if (count > 0)
        {
            state.StableLine = parsed[count - 1].EndLine;
        }
    }

    /// <summary>Re-parses the live region, committing it in fragments while it is one over-long paragraph.</summary>
    private void ParseLive(StreamState state)
    {
        while (true)
        {
            ParseLiveOnce(state);
            if (!CommitFragment(state))
            {
                return;
            }
        }
    }

    private static void ParseLiveOnce(StreamState state)
    {
        state.Live.Clear();
        state.Slice.Clear();
        var lines = state.Lines;
        for (var index = state.StableLine; index < lines.Count; index++)
        {
            state.Slice.Add(lines[index]);
        }

        // A high surrogate at the very end is half a character whose other half is still in the next chunk: leave it out until
        // it is whole, so the live tail never renders a broken glyph.
        var line = state.Line;
        var pending = line.Length > 0 && char.IsHighSurrogate(line[^1]) ? line.Length - 1 : line.Length;
        if (pending > 0)
        {
            state.Slice.Add(line.ToString(0, pending));
        }

        if (state.Slice.Count > 0)
        {
            MarkdownBlockParser.ParseInto(state.Slice, state.Live, state.StableLine + 1, top: state.StableLine == 0);
        }
    }

    /// <summary>
    /// Commits the complete lines of an over-long single-paragraph live region as paragraph blocks, leaving only the line still
    /// being written live. Returns whether it committed anything, in which case the live region must be parsed again.
    /// </summary>
    private bool CommitFragment(StreamState state)
    {
        if (state.Live.Count != 1 || state.Live[0].Kind != MdBlockKind.Paragraph ||
            MarkdownBlockParser.PlainTextLength(state.Live[0].Inlines) <= ParagraphFragmentLimit ||
            state.Lines.Count <= state.StableLine)
        {
            return false;
        }

        var parsed = ParseRange(state, state.StableLine, state.Lines.Count);
        for (var i = 0; i < parsed.Count; i++)
        {
            if (parsed[i].Kind != MdBlockKind.Paragraph)
            {
                return false;
            }
        }

        stable.AddRange(parsed);
        state.StableLine = state.Lines.Count;
        state.NeedsFinalReparse = true;
        return true;
    }

    /// <summary>Parses <paramref name="from" /> up to but excluding <paramref name="to" />, numbered like the whole document.</summary>
    private static List<MdBlock> ParseRange(StreamState state, int from, int to)
    {
        state.Slice.Clear();
        var lines = state.Lines;
        for (var index = from; index < to; index++)
        {
            state.Slice.Add(lines[index]);
        }

        return state.Slice.Count == 0 ? [] : MarkdownBlockParser.Parse(state.Slice, from + 1, top: from == 0);
    }

    private bool SameSequence(List<MdBlock> live, List<MdBlock> whole)
    {
        if (stable.Count + live.Count != whole.Count)
        {
            return false;
        }

        for (var index = 0; index < stable.Count; index++)
        {
            if (!SameBlock(stable[index], whole[index]))
            {
                return false;
            }
        }

        for (var index = 0; index < live.Count; index++)
        {
            if (!SameBlock(live[index], whole[stable.Count + index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether the block that ends at the boundary can still absorb the lines after it: a list continues while the next content
    /// line is a list item, indented code while it is indented, and an HTML comment until it is closed. A line that is still
    /// being written only counts when it could still become a continuation, so a half-written marker does not close a list early.
    /// </summary>
    private static bool Extends(StreamState state, MdBlock block, int from)
    {
        if (block.Kind == MdBlockKind.Html)
        {
            return block.Text.AsSpan().TrimStart().StartsWith("<!--", StringComparison.Ordinal) &&
                !block.Text.Contains("-->", StringComparison.Ordinal);
        }

        var lines = state.Lines;
        if (block.Kind is not (MdBlockKind.List or MdBlockKind.Code) ||
            (block.Kind == MdBlockKind.Code && Indent(lines[block.StartLine - 1]) < 4))
        {
            return false;
        }

        for (var index = from; index < lines.Count; index++)
        {
            if (!IsBlank(lines[index]))
            {
                return Extends(block, lines[index], growing: false);
            }
        }

        if (state.Line.Length == 0)
        {
            return true;
        }

        var pending = state.Line.ToString();
        return IsBlank(pending) || Extends(block, pending, growing: true);
    }

    private static bool Extends(MdBlock block, ReadOnlySpan<char> next, bool growing) => block.Kind switch
    {
        MdBlockKind.Code => Indent(next) >= 4 || (growing && Indent(next) >= next.Length),
        MdBlockKind.List => ContinuesList(block, next, growing),
        _ => false,
    };

    private static bool ContinuesList(MdBlock block, ReadOnlySpan<char> next, bool growing)
    {
        var indent = Indent(next);
        if (indent > 3)
        {
            return false;
        }

        if (indent >= next.Length)
        {
            return growing;
        }

        var ch = next[indent];
        if (ch is not ('-' or '+' or '*' or >= '0' and <= '9'))
        {
            return false;
        }

        return growing || MarkdownBlockParser.StartsListItem(next, block.Ordered);
    }

    private static bool ClosesFence(StreamState state, string current)
    {
        if (Indent(current) > 3)
        {
            return false;
        }

        var span = current.AsSpan().Trim();
        if (span.Length < state.FenceLength)
        {
            return false;
        }

        foreach (var c in span)
        {
            if (c != state.FenceChar)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryOpenFence(string current, out char ch, out int length)
    {
        ch = default;
        length = 0;
        var indent = Indent(current);
        if (indent > 3)
        {
            return false;
        }

        var rest = current.AsSpan(indent);
        if (rest.Length < 3 || (rest[0] != '`' && rest[0] != '~'))
        {
            return false;
        }

        ch = rest[0];
        while (length < rest.Length && rest[length] == ch)
        {
            length++;
        }

        if (length < 3)
        {
            return false;
        }

        var tail = rest[length..];
        return ch != '`' || tail.IndexOf('`') < 0;
    }

    private static int Indent(ReadOnlySpan<char> current)
    {
        var indent = 0;
        while (indent < current.Length && current[indent] == ' ')
        {
            indent++;
        }

        return indent;
    }

    private static bool IsBlank(string current)
    {
        foreach (var c in current)
        {
            if (c != ' ' && c != '\t' && c != '\r')
            {
                return false;
            }
        }

        return true;
    }

    private sealed class StreamState
    {
        public readonly StringBuilder Source = new();
        public readonly List<string> Lines = [];
        public readonly StringBuilder Line = new();
        public readonly List<MdBlock> Live = [];
        public readonly List<string> Slice = [];
        public char FenceChar;
        public int FenceLength;
        public int Scanned;
        public int Boundary;
        public int StableLine;
        public bool NeedsFinalReparse;
    }
}
