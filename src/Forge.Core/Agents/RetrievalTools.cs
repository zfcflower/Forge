using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Storage;

namespace Forge.Core.Agents;

/// <summary>
/// Reads a line range of an artifact that the loop spilled out of the context, in the same idiom as <c>read</c>: a
/// 1-based line offset (negative counts from the end), line numbers in the answer, and where to continue. Byte offsets
/// looked equivalent but are not - a model that knows a log has 12,431 lines can ask for the last 400 of them in one call,
/// while a byte offset forces it to page forward through a 500 KB file to reach the errors at the end.
/// </summary>
public sealed class ReadArtifactTool : ITool
{
    public const string Name = "read_artifact";

    private const int DefaultLines = 2_000;

    /// <summary>Lines one call may ask for; the byte window below still caps what it returns.</summary>
    private const int MaxLines = 4_000;

    /// <summary>
    /// The most text one call returns, in <b>characters</b>: the session's <see cref="OutputBudget.ReadWindowChars"/>. The same
    /// number the loop spills at, so one read-back fills the answer space it was moved out of - a fixed byte window was a
    /// second, unrelated budget that answered a third of a Chinese artifact at a time.
    /// </summary>
    private readonly int windowChars;

    /// <summary>
    /// The byte span one call may read to find its window: four bytes per character (UTF-8's worst case) plus slack, bounded
    /// so a single call never reads a huge artifact into memory.
    /// </summary>
    private readonly int windowBytes;

    /// <summary>How much of the file one pass of the line scan reads; the scan never materializes the whole artifact.</summary>
    private const int ScanWindowBytes = 1 << 20;

    private const int MaxWindowBytes = 4 << 20;

    private const string SchemaJson =
        """{"type":"object","properties":{"artifact_id":{"type":"string","description":"Artifact id from a truncated tool result's note, or from a session receipt's \"完整报告:\" line."},"offset":{"type":"integer","description":"First line to return, 1-based; negative counts from the end (-400 = the last 400 lines). Default 1."},"limit":{"type":"integer","description":"Lines to return; default 2000, at most 4000 (a larger value is capped, and the answer says so). The window is one answer budget in characters and stops at a line boundary; a single line longer than that is cut inside the line - continue it with `column`.","minimum":1},"column":{"type":"integer","description":"Character (code point) inside the first line to start at, 0-based; only needed to continue a line the answer reported as cut. Default 0."}},"required":["artifact_id"],"additionalProperties":false}""";

    private readonly IArtifactStore artifacts;

    public ReadArtifactTool(IArtifactStore artifacts, int windowChars = OutputBudget.DefaultInlineChars)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        this.artifacts = artifacts;
        this.windowChars = Math.Max(1, windowChars);
        windowBytes = (int)Math.Clamp((long)this.windowChars * 4 + 512, 4096, MaxWindowBytes);
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read part or all of a stored artifact by line range: the whole text a truncated tool result points at, or the " +
        "full report a session receipt's 完整报告 line names. `offset` is " +
        "a 1-based line; a negative offset counts from the end (-400 = the last 400 lines). `limit` is lines, default 2000. " +
        "The answer names the lines it shows and where to continue them; a single line longer than the window is continued " +
        "with `offset` (that line) plus `column`, in characters; a negative `offset` cannot be combined with `column`.",
        SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        string id;
        long offset = 1;
        long limit = DefaultLines;
        long column = 0;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("artifact_id", out var idElement) || idElement.ValueKind != JsonValueKind.String)
            {
                return new ToolResult("read_artifact requires an 'artifact_id' string.", IsError: true);
            }

            id = idElement.GetString()!;
            offset = JsonArguments.Integer(root, "offset", 1);
            limit = JsonArguments.Integer(root, "limit", DefaultLines);
            column = JsonArguments.Integer(root, "column", 0);
        }
        catch (Exception exception) when (exception is JsonException or OverflowException or InvalidOperationException)
        {
            return new ToolResult($"read_artifact arguments are invalid: {exception.Message}", IsError: true);
        }

        if (offset == 0)
        {
            return new ToolResult(
                "read_artifact counts lines from 1; use a negative offset to count from the end (-400 = the last 400 lines).",
                IsError: true);
        }

        if (column < 0)
        {
            return new ToolResult("read_artifact requires a non-negative 'column'.", IsError: true);
        }

        // A negative offset names a line counted from the end; a column inside "the last 400 lines" has no meaning, so the
        // combination is refused instead of silently reading a different place than the caller asked for.
        if (column > 0 && offset < 0)
        {
            return new ToolResult(
                "read_artifact reads a column only after a positive offset: `offset` names the line, `column` the position inside it.",
                IsError: true);
        }

        if (limit < 1)
        {
            return new ToolResult("read_artifact needs a positive 'limit'.", IsError: true);
        }

        var lines = ToolNumber.Capped("limit", (int)Math.Min(limit, int.MaxValue), MaxLines);

        try
        {
            var info = await artifacts.GetInfoAsync(id, ct).ConfigureAwait(false);
            // An artifact belongs to the session that spilled it, and the id is not a capability: another session's id
            // answers exactly as a missing one does, because "exists, but not yours" still confirms the id and its size.
            if (info is null || !string.Equals(info.SessionId, context.SessionId, StringComparison.Ordinal))
            {
                return new ToolResult($"No artifact '{id}' exists.", IsError: true);
            }

            if (info.SizeBytes == 0)
            {
                return new ToolResult($"Artifact '{id}' is empty.");
            }

            var starts = await LineStartsAsync(id, info.SizeBytes, ct).ConfigureAwait(false);
            var total = starts.Count;
            var first = offset > 0
                ? offset
                : Math.Max(1, (long)total + offset + 1);
            if (first > total)
            {
                // A byte offset written before this tool counted lines lands here: name the count instead of answering
                // with an empty window, which would read as "the artifact is empty".
                return new ToolResult(
                    $"Artifact '{id}' has {total.ToString("N0", CultureInfo.InvariantCulture)} lines; offset {offset.ToString(CultureInfo.InvariantCulture)} is past the end. "
                    + "Offsets are lines (negative counts from the end), not bytes.",
                    IsError: true);
            }

            var lastLimit = (int)Math.Min(total, first + lines.Value - 1);
            var lineStart = starts[(int)first - 1];
            long End(int line) => line < total ? starts[line] : info.SizeBytes;
            var firstByte = lineStart;
            if (column > 0)
            {
                // A column only exists to finish a line the previous answer cut. Each code point is at least one byte, so a
                // column at or past the line's byte count is past its end, and a column below it needs at most four bytes per
                // code point plus one to see what follows.
                var lineBytes = End((int)first) - lineStart;
                var probe = (int)(column >= lineBytes ? lineBytes : (column * 4) + 4);
                var slice = await artifacts.ReadAsync(id, lineStart, probe, ct).ConfigureAwait(false);
                long index = 0;
                long runes = 0;
                var probeSpan = slice.Span;
                while (index < probeSpan.Length && runes < column)
                {
                    var status = Rune.DecodeFromUtf8(probeSpan[(int)index..], out var rune, out var consumed);
                    if (status != OperationStatus.Done)
                    {
                        break;
                    }

                    // Only a real line ending stops the count: a bare carriage return inside a line (a progress bar) is
                    // content, and a column that counted it must be able to start there - the same rule the scan uses to
                    // find line starts, where only a line feed begins a line.
                    if (rune.Value == '\n'
                        || (rune.Value == '\r'
                            && (int)index + consumed < probeSpan.Length
                            && probeSpan[(int)index + consumed] == (byte)'\n'))
                    {
                        break;
                    }

                    index += consumed;
                    runes++;
                }

                // The column must end inside the line's own text: one that lands on the terminator (or on the end of the
                // line, which is where the probe ends when it read the whole line) addresses nothing, and accepting it would
                // answer an empty line - a continuation pointer that cannot continue.
                var atLineEnd = runes == column && (index >= probeSpan.Length
                    || (Rune.DecodeFromUtf8(probeSpan[(int)index..], out var following, out var followingBytes) == OperationStatus.Done
                        && (following.Value == '\n'
                            || (following.Value == '\r'
                                && (int)index + followingBytes < probeSpan.Length
                                && probeSpan[(int)index + followingBytes] == (byte)'\n'))));
                if (runes < column || atLineEnd)
                {
                    return new ToolResult(
                        $"Column {Number(column)} is past the end of line {Number(first)}, which has {Number(runes)} characters.",
                        IsError: true);
                }

                firstByte = lineStart + index;
            }

            // The byte window can be tighter than the line window (one long line, many short ones).
            int lo = (int)first, hi = lastLimit, last = 0;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) / 2);
                if (End(mid) - firstByte <= windowBytes)
                {
                    last = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            var lineCut = last == 0;
            if (lineCut)
            {
                last = (int)first;
            }

            var span = (int)Math.Min(windowBytes, End(last) - firstByte);
            var bytes = await artifacts.ReadAsync(id, firstByte, span, ct).ConfigureAwait(false);
            var builder = new StringBuilder(bytes.Length + 160);
            builder.Append("artifact '").Append(id).Append("' · ")
                .Append(total.ToString("N0", CultureInfo.InvariantCulture)).Append(" lines · ")
                .Append(info.SizeBytes.ToString("N0", CultureInfo.InvariantCulture)).Append(" bytes\n\n");
            // The window is counted in characters, so which lines fit is decided on the decoded text: one answer budget, the
            // same number the loop spills at, whatever the script of the artifact (32,000 bytes was a third of a Chinese
            // artifact per call).
            var printed = AppendLines(builder, bytes.Span, (int)first, suffix: column > 0, windowChars);
            last = (int)first + printed.Lines - 1;

            // The last line continues inside itself when either the byte span ended in the middle of one long line or the line
            // alone is wider than the character window. Then its remainder is addressed by column, because "the next line"
            // would be past the end of a line that has none.
            var lineEndsAtWindow = lineCut
                ? await EndsAtWindowAsync(id, firstByte + span, End((int)first), ct).ConfigureAwait(false)
                : true;
            if (printed.Cut || !lineEndsAtWindow)
            {
                var nextColumn = (column > 0 && printed.Lines == 1 ? column : 0) + printed.RunesOnLast;
                var next = Continuation.Next(ReadArtifactTool.Name, Continuation.Arguments(
                    Continuation.Json("artifact_id", id),
                    Continuation.Json("offset", last),
                    Continuation.Json("column", nextColumn)));
                builder.Append("\n… (truncated) Line ").Append(Number(last)).Append(" continues at character ")
                    .Append(nextColumn.ToString(CultureInfo.InvariantCulture)).Append("; ").Append(next).Append('.');
            }
            else if (last < total)
            {
                // The call printed here is copy-pasteable as JSON: a thousands separator would make `{"offset":2,001}`
                // unparseable. Human-facing counts in the same line keep their grouping.
                var next = Continuation.Next(ReadArtifactTool.Name, Continuation.Arguments(
                    Continuation.Json("artifact_id", id),
                    Continuation.Json("offset", last + 1)));
                builder.Append("\n… (truncated) Shown lines ").Append(Number(first)).Append('–').Append(Number(last))
                    .Append(" of ").Append(total.ToString("N0", CultureInfo.InvariantCulture))
                    .Append(". ").Append(next).Append('.');
            }
            else if (first > 1)
            {
                builder.Append("\n… (truncated) Shown lines ").Append(Number(first)).Append('–').Append(Number(last))
                    .Append(" of ").Append(total.ToString("N0", CultureInfo.InvariantCulture))
                    .Append("; the artifact ends here.");
            }

            if (lines.Note is { } capNote)
            {
                builder.Append("\n… ").Append(capNote);
            }

            return new ToolResult(builder.ToString());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"read_artifact failed: {exception.Message}", IsError: true);
        }
    }

    /// <summary>
    /// Every line start, in bytes, by one streaming pass: a scan rather than a full read, so a 24 MB artifact costs the line
    /// list and not a second copy of its text. A trailing newline does not open a further empty line, which is the count the
    /// answer's "of N lines" states.
    /// </summary>
    private async Task<List<long>> LineStartsAsync(string id, long size, CancellationToken ct)
    {
        var starts = new List<long>(1024) { 0 };
        long position = 0;
        while (position < size)
        {
            var count = (int)Math.Min(ScanWindowBytes, size - position);
            var chunk = await artifacts.ReadAsync(id, position, count, ct).ConfigureAwait(false);
            if (chunk.Length == 0)
            {
                break;
            }

            var span = chunk.Span;
            for (var index = 0; index < span.Length; index++)
            {
                if (span[index] == (byte)'\n')
                {
                    starts.Add(position + index + 1);
                }
            }

            position += span.Length;
        }

        if (starts.Count > 1 && starts[^1] == size)
        {
            starts.RemoveAt(starts.Count - 1);
        }

        return starts;
    }

    /// <summary>
    /// Prints the window with its line numbers, stopping at <paramref name="maxChars"/> characters and never splitting a
    /// surrogate pair. Decoding stops cleanly at an incomplete trailing sequence instead of emitting a replacement character.
    /// A line that alone is wider than the window is printed as its prefix and reported as cut, so the caller points at that
    /// line's column instead of at a next line that does not exist.
    /// </summary>
    private static (int Lines, int RunesOnLast, bool Cut) AppendLines(
        StringBuilder builder,
        ReadOnlySpan<byte> bytes,
        int firstLine,
        bool suffix,
        int maxChars)
    {
        // Two fresh decoders, not one reused: the byte window can end inside a multi-byte character, and flush:false leaves
        // that incomplete tail unconsumed instead of answering U+FFFD for it.
        var chars = new char[Encoding.UTF8.GetDecoder().GetCharCount(bytes, flush: false)];
        var written = Encoding.UTF8.GetDecoder().GetChars(bytes, chars.AsSpan(), flush: false);
        var text = new string(chars, 0, written);
        if (text.EndsWith('\n'))
        {
            // Whole lines: the last line's own terminator is not an extra empty line.
            text = text[..^1];
        }

        var lines = text.Split('\n');
        var width = (firstLine + lines.Length - 1).ToString(CultureInfo.InvariantCulture).Length;
        var used = 0;
        var printed = 0;
        var runesOnLast = 0;
        for (var index = 0; index < lines.Length; index++)
        {
            var number = (firstLine + index).ToString(CultureInfo.InvariantCulture);
            var line = lines[index].TrimEnd('\r');
            var runes = line.EnumerateRunes().Count();
            if (printed > 0 && used + runes > maxChars)
            {
                // The window is full and this line is whole: stop before it, so the next call starts on a line boundary.
                break;
            }

            var cut = printed == 0 && runes > maxChars;
            var shown = cut ? TruncateRunes(line, maxChars) : line;
            runesOnLast = cut ? maxChars : runes;
            // A window that starts inside a line prints that line's suffix, and says so: the number alone would read as the
            // whole line.
            builder.Append(' ', width - number.Length).Append(number).Append('→')
                .Append(suffix && index == 0 ? "…" : string.Empty).Append(shown).Append('\n');
            used += runesOnLast;
            printed++;
            if (cut)
            {
                return (printed, runesOnLast, true);
            }
        }

        return (printed, runesOnLast, false);
    }

    /// <summary>The first <paramref name="maxChars"/> code points of <paramref name="line"/>, never half a surrogate pair.</summary>
    private static string TruncateRunes(string line, int maxChars)
    {
        var index = 0;
        var count = 0;
        while (index < line.Length && count < maxChars)
        {
            index += char.IsHighSurrogate(line[index]) && index + 1 < line.Length ? 2 : 1;
            count++;
        }

        return index >= line.Length ? line : line[..index];
    }

    /// <summary>
    /// Whether the byte window ended exactly at a line's own terminator (or at the artifact's end), where a column pointer
    /// would address nothing.
    /// </summary>
    private async ValueTask<bool> EndsAtWindowAsync(string id, long from, long lineEnd, CancellationToken ct)
    {
        var remaining = lineEnd - from;
        if (remaining <= 0)
        {
            return true;
        }

        if (remaining > 2)
        {
            return false;
        }

        var tail = await artifacts.ReadAsync(id, from, (int)remaining, ct).ConfigureAwait(false);
        return (remaining == 1 && tail.Length == 1 && tail.Span[0] == (byte)'\n')
            || (remaining == 2 && tail.Length == 2 && tail.Span[0] == (byte)'\r' && tail.Span[1] == (byte)'\n');
    }

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}

/// <summary>Full-text search over the agent's session, including messages compacted out of the context.</summary>
public sealed class SearchHistoryTool : ITool
{
    public const string Name = "search_history";
    private const int DefaultLimit = 10;
    private const int MaxLimit = 50;

    private const string SchemaJson =
        """{"type":"object","properties":{"query":{"type":"string","description":"Full-text query over the session's stored messages."},"limit":{"type":"integer","description":"Maximum hits to return; default 10, at most 50 (a larger value is capped, and the answer says so).","minimum":1}},"required":["query"],"additionalProperties":false}""";

    private readonly ISessionStore store;

    public SearchHistoryTool(ISessionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Search earlier conversation text and tool output by query; each hit gives its message seq, the match score and a " +
        "snippet. Read a hit back whole with read_history {\"from_seq\":<seq>}.",
        SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        string query;
        ToolNumber limit;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("query", out var queryElement) || queryElement.ValueKind != JsonValueKind.String)
            {
                return new ToolResult("search_history requires a 'query' string.", IsError: true);
            }

            query = queryElement.GetString()!;
            // Above the ceiling the request is clamped and reported; below 1 it is a malformed call, not a small one.
            var requested = JsonArguments.Integer(root, "limit", DefaultLimit);
            if (requested < 1)
            {
                throw new InvalidOperationException("'limit' must be at least 1.");
            }

            limit = ToolNumber.Capped("limit", (int)Math.Min(requested, int.MaxValue), MaxLimit);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return new ToolResult($"search_history arguments are invalid: {exception.Message}", IsError: true);
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return new ToolResult("search_history requires a non-empty 'query'.", IsError: true);
        }

        if (string.IsNullOrEmpty(context.SessionId))
        {
            return new ToolResult("This agent has no session to search.", IsError: true);
        }

        var hits = await store.SearchAsync(context.SessionId, query, limit.Value, ct).ConfigureAwait(false);
        if (hits.Count == 0)
        {
            return new ToolResult($"No stored message matches '{query}'.");
        }

        var builder = new StringBuilder(hits.Count * 160);
        foreach (var hit in hits)
        {
            builder.Append('#').Append(hit.Seq.ToString(CultureInfo.InvariantCulture))
                .Append(" (").Append(hit.Score.ToString("0.00", CultureInfo.InvariantCulture)).Append("): ")
                .Append(hit.Snippet).Append('\n');
        }

        if (limit.Note is { } capNote)
        {
            builder.Append(capNote).Append('\n');
        }

        return new ToolResult(builder.ToString());
    }
}

/// <summary>Reads raw stored messages back by sequence range.</summary>
public sealed class ReadHistoryTool : ITool
{
    public const string Name = "read_history";
    internal const int MaxOutputChars = 200_000;

    /// <summary>
    /// Room one page keeps for its own continuation pointer (see <see cref="ReadContextTool"/>): a message joins the page
    /// only when it, the page so far and this reserve fit the budget, so a page is never pushed over the spill threshold by
    /// the pointer that tells the model how to go on.
    /// </summary>
    private const int PointerReserve = 200;

    private const string SchemaJson =
        """{"type":"object","properties":{"from_seq":{"type":"integer","description":"First sequence number: the start of a receipt's \"seq\" range (\"9-14\"), the from_seq a note or pointer prints, a folded block's `originals:` line, or a `search_history` hit."},"to_seq":{"type":"integer","description":"Last sequence number to read; defaults to the newest message."}},"required":["from_seq"],"additionalProperties":false}""";

    private readonly ISessionStore store;

    private readonly int budgetChars;

    private readonly ITurnLedgerStore? ledger;

    public ReadHistoryTool(ISessionStore store, int budgetChars, ITurnLedgerStore? ledger = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        // The hard cap is a page's size too: a threshold the user raised past it must not lift the cap as well.
        this.budgetChars = Math.Min(budgetChars, MaxOutputChars);
        this.ledger = ledger;
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read earlier messages back by sequence range: the turns a [compacted: ...] block replaced, and whatever a note " +
        "says was moved out of the context - a result, a moved tool call's input, or an earlier stretch of a turn. " +
        "Sequence numbers come from a receipt's \"seq\" range, from a note or pointer that prints the read_history " +
        "call, or from search_history. One message larger than the page budget comes back whole; when artifact spilling is on, the " +
        "loop spills it and read_artifact continues it by line. What is still in the conversation needs no replay.",
        SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        long fromSeq;
        long? toSeq;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("from_seq", out var fromElement) || fromElement.ValueKind != JsonValueKind.Number)
            {
                return new ToolResult("read_history requires a 'from_seq' number.", IsError: true);
            }

            fromSeq = fromElement.GetInt64();
            toSeq = root.TryGetProperty("to_seq", out var toElement) && toElement.ValueKind == JsonValueKind.Number
                ? toElement.GetInt64()
                : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return new ToolResult($"read_history arguments are invalid: {exception.Message}", IsError: true);
        }

        if (fromSeq < 0)
        {
            return new ToolResult("read_history requires a non-negative 'from_seq'.", IsError: true);
        }

        // An inverted range is a typo, not an empty stretch of history: answering "no messages" hides the mistake
        // behind the same words a legitimately empty range uses.
        if (toSeq is { } end && end < fromSeq)
        {
            return new ToolResult("read_history needs a 'to_seq' at or after 'from_seq'.", IsError: true);
        }

        if (string.IsNullOrEmpty(context.SessionId))
        {
            return new ToolResult("This agent has no session to read.", IsError: true);
        }

        // The turn each sequence number belongs to, read once per call rather than per message: on its own a seq is easy to
        // mistake for a turn number, and the receipt the entry carries names the turn. A host without a ledger, or a seq in
        // no turn's range, prints the message without it.
        IReadOnlyList<TurnRange> ranges = [];
        if (ledger is { } turns)
        {
            // The same window the read below asks for: the ledger is handed an ordered range, never an inverted one.
            ranges = await turns.ListRangesAsync(context.SessionId, fromSeq, Math.Max(fromSeq, toSeq ?? long.MaxValue), ct).ConfigureAwait(false);
        }

        var builder = new StringBuilder(4096);
        var count = 0;
        var cursor = 0;
        long? next = null;
        await foreach (var stored in store.ReadAsync(context.SessionId, fromSeq, toSeq, ct).ConfigureAwait(false))
        {
            var turn = TurnOf(ranges, ref cursor, stored.Seq);
            var line = string.Concat(
                "#", stored.Seq.ToString(CultureInfo.InvariantCulture), " ",
                turn is { } number ? string.Concat("turn ", number.ToString(CultureInfo.InvariantCulture), " ") : string.Empty,
                MessageJson.RoleName(stored.Message.Role), ": ",
                MessageJson.ExtractFullText(stored.Message), "\n\n");
            // Page on message boundaries: the first message is written whatever its size - one oversized message is still
            // readable, and the loop spills it to an artifact - while a second one is not added to it. The answer therefore
            // ends with a pointer, never with silently dropped text.
            if (count > 0
                && (builder.Length + line.Length + PointerReserve > budgetChars))
            {
                next = stored.Seq;
                break;
            }

            builder.Append(line);
            count++;
        }

        if (next is { } continuation)
        {
            // An argument the model can copy as it stands, and the same bound it asked for: a pointer that dropped an explicit
            // to_seq would read past it to the newest message, turning a bounded read into a wider one.
            // One shape for every continuable tool: `next: <tool> {json}`, printed so it can be sent as it stands.
            builder.Append("\n… ").Append(Continuation.Next(Name, toSeq is { } last
                ? Continuation.Arguments(Continuation.Json("from_seq", continuation), Continuation.Json("to_seq", last))
                : Continuation.Arguments(Continuation.Json("from_seq", continuation))));
        }

        return count == 0
            ? new ToolResult($"No stored messages between #{fromSeq} and #{(toSeq?.ToString(CultureInfo.InvariantCulture) ?? "end")}.")
            : new ToolResult(builder.ToString());
    }

    /// <summary>
    /// The turn that holds <paramref name="seq"/>, from the one range list the call loaded. Ranges and sequence numbers both
    /// ascend, so one forward cursor maps every message of the page in a single pass; null when the seq lies in no turn.
    /// </summary>
    private static long? TurnOf(IReadOnlyList<TurnRange> ranges, ref int cursor, long seq)
    {
        while (cursor < ranges.Count && ranges[cursor].ToSeq < seq)
        {
            cursor++;
        }

        return cursor < ranges.Count && ranges[cursor].FromSeq <= seq ? ranges[cursor].TurnSequence : null;
    }
}

internal static class JsonArguments
{
    public static long Integer(JsonElement root, string name, long fallback) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number
            ? element.GetInt64()
            : fallback;

    public static string? OptionalString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    /// <summary>
    /// An optional string that is absent when it is blank. Every schema names a default for these ("omit to start fresh",
    /// "default appends"), and a model that fills an unused optional field with <c>""</c> instead of omitting it is asking
    /// for that default - handing the blank on made the tool answer "no sub-agent with id ''" instead.
    /// </summary>
    public static string? OptionalText(JsonElement root, string name) =>
        OptionalString(root, name) is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
}
