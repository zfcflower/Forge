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
    /// The most text one call returns: the same size a spill threshold keeps out of the context, so reading an artifact back
    /// never re-creates the problem it was moved for.
    /// </summary>
    private const int MaxWindowBytes = 32_000;

    /// <summary>The smallest window a caller-supplied room can shrink a read to; the loop itself never offers less than 4,000.</summary>
    private const int MinWindowBytes = 1_000;

    /// <summary>How much of the file one pass of the line scan reads; the scan never materializes the whole artifact.</summary>
    private const int ScanWindowBytes = 1 << 20;

    private const string SchemaJson =
        """{"type":"object","properties":{"artifact_id":{"type":"string","description":"Artifact id reported by a truncated tool result."},"offset":{"type":"integer","description":"First line to return, 1-based; negative counts from the end (-400 = the last 400 lines). Default 1."},"limit":{"type":"integer","description":"Lines to return; default 2000, at most 4000. A window over 32000 bytes stops at a line boundary."},"column":{"type":"integer","description":"Character (code point) inside the first line to start at, 0-based; only needed to continue a line the answer reported as cut. Default 0."}},"required":["artifact_id"],"additionalProperties":false}""";

    private readonly IArtifactStore artifacts;

    public ReadArtifactTool(IArtifactStore artifacts)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        this.artifacts = artifacts;
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read part or all of a stored artifact by line range: the whole text a truncated tool result points at. `offset` is " +
        "a 1-based line; a negative offset counts from the end (-400 = the last 400 lines). `limit` is lines, default 2000. " +
        "The answer names the lines it shows and where to continue them; a single line longer than the window is continued " +
        "with `offset` (that line) plus `column`, in characters.",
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

        limit = Math.Clamp(limit, 1, MaxLines);
        // The way back obeys the same room every other answer does: a spent turn budget shrinks this window too, so reading a
        // spilled result back never costs more context than the result would have if the budget had let it stay inline.
        var window = context.InlineBudgetChars is { } room ? Math.Clamp(room, MinWindowBytes, MaxWindowBytes) : MaxWindowBytes;

        try
        {
            var info = await artifacts.GetInfoAsync(id, ct).ConfigureAwait(false);
            if (info is null)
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

            var lastLimit = (int)Math.Min(total, first + limit - 1);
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
                if (End(mid) - firstByte <= window)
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

            var span = (int)Math.Min(window, End(last) - firstByte);
            var bytes = await artifacts.ReadAsync(id, firstByte, span, ct).ConfigureAwait(false);
            var builder = new StringBuilder(bytes.Length + 160);
            builder.Append("artifact '").Append(id).Append("' · ")
                .Append(total.ToString("N0", CultureInfo.InvariantCulture)).Append(" lines · ")
                .Append(info.SizeBytes.ToString("N0", CultureInfo.InvariantCulture)).Append(" bytes\n\n");
            var shown = AppendLines(builder, bytes.Span, (int)first, suffix: column > 0);

            if (lineCut)
            {
                // The line alone fills the window. Its own remainder is addressed inside the line, because "the next line"
                // would be past the end of a one-line artifact and the text would be unreachable - unless the window ends
                // exactly at the line's own terminator, where a column pointer would be a pointer to nothing.
                var remaining = End((int)first) - (firstByte + span);
                var tail = remaining is > 0 and <= 2
                    ? await artifacts.ReadAsync(id, firstByte + span, (int)remaining, ct).ConfigureAwait(false)
                    : ReadOnlyMemory<byte>.Empty;
                var endsHere = remaining == 0
                    || (remaining == 1 && tail.Length == 1 && tail.Span[0] == (byte)'\n')
                    || (remaining == 2 && tail.Length == 2 && tail.Span[0] == (byte)'\r' && tail.Span[1] == (byte)'\n');
                if (endsHere)
                {
                    builder.Append("\n… Line ").Append(Number(first)).Append(" ends exactly at this window.");
                }
                else
                {
                    var nextColumn = (column + shown).ToString(CultureInfo.InvariantCulture);
                    builder.Append("\n… (truncated) Line ").Append(Number(first)).Append(" continues at character ")
                        .Append(nextColumn).Append("; continue with offset=")
                        .Append(first.ToString(CultureInfo.InvariantCulture)).Append(", column=")
                        .Append(nextColumn).Append('.');
                }
            }
            else if (last < total)
            {
                // The offset printed here is copy-pasteable as JSON: a thousands separator would make `{"offset":2,001}`
                // unparseable. Human-facing counts in the same line keep their grouping.
                builder.Append("\n… (truncated) Shown lines ").Append(Number(first)).Append('–').Append(Number(last))
                    .Append(" of ").Append(total.ToString("N0", CultureInfo.InvariantCulture))
                    .Append(". Continue with offset=")
                    .Append((last + 1).ToString(CultureInfo.InvariantCulture)).Append('.');
            }
            else if (first > 1)
            {
                builder.Append("\n… (truncated) Shown lines ").Append(Number(first)).Append('–').Append(Number(last))
                    .Append(" of ").Append(total.ToString("N0", CultureInfo.InvariantCulture))
                    .Append("; the artifact ends here.");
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
    /// Prints the window with its line numbers. Decoding stops cleanly at an incomplete trailing sequence instead of emitting
    /// a replacement character: the window's end can be a byte cut inside one long line, and half a Chinese character is not
    /// text the model can read.
    /// </summary>
    private static int AppendLines(StringBuilder builder, ReadOnlySpan<byte> bytes, int firstLine, bool suffix)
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
        var printedRunes = 0;
        for (var index = 0; index < lines.Length; index++)
        {
            var number = (firstLine + index).ToString(CultureInfo.InvariantCulture);
            var line = lines[index].TrimEnd('\r');
            // A window that starts inside a line prints that line's suffix, and says so: the number alone would read as the
            // whole line.
            builder.Append(' ', width - number.Length).Append(number).Append('→')
                .Append(suffix && index == 0 ? "…" : string.Empty).Append(line).Append('\n');
            // Characters as printed, so a CRLF file's carriage return never counts as a column the caller would then have to
            // ask for.
            printedRunes += line.EnumerateRunes().Count();
        }

        return printedRunes;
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
        """{"type":"object","properties":{"query":{"type":"string","description":"Full-text query over the session's stored messages."},"limit":{"type":"integer","description":"Maximum hits to return; default 10, at most 50."}},"required":["query"],"additionalProperties":false}""";

    private readonly ISessionStore store;

    public SearchHistoryTool(ISessionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
    }

    public ToolDefinition Definition { get; } = new(Name, "Search earlier conversation text and tool output by query; returns message sequence numbers.", SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        string query;
        int limit;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("query", out var queryElement) || queryElement.ValueKind != JsonValueKind.String)
            {
                return new ToolResult("search_history requires a 'query' string.", IsError: true);
            }

            query = queryElement.GetString()!;
            limit = (int)Math.Clamp(JsonArguments.Integer(root, "limit", DefaultLimit), 1, MaxLimit);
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

        var hits = await store.SearchAsync(context.SessionId, query, limit, ct).ConfigureAwait(false);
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

        return new ToolResult(builder.ToString());
    }
}

/// <summary>Reads raw stored messages back by sequence range.</summary>
public sealed class ReadHistoryTool : ITool
{
    public const string Name = "read_history";
    private const int MaxOutputChars = 200_000;

    private const string SchemaJson =
        """{"type":"object","properties":{"from_seq":{"type":"integer","description":"First sequence number to read: the first number of a receipt line's seq= range."},"to_seq":{"type":"integer","description":"Last sequence number to read; defaults to the newest message."}},"required":["from_seq"],"additionalProperties":false}""";

    private readonly ISessionStore store;

    public ReadHistoryTool(ISessionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read earlier messages back by sequence range: the ones no longer in the context, folded or cut down to a receipt. " +
        "Sequence numbers come from a receipt line's seq= or from search_history. The recent conversation is already in the " +
        "context - do not replay it.",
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

        if (string.IsNullOrEmpty(context.SessionId))
        {
            return new ToolResult("This agent has no session to read.", IsError: true);
        }

        var builder = new StringBuilder(4096);
        var count = 0;
        await foreach (var stored in store.ReadAsync(context.SessionId, fromSeq, toSeq, ct).ConfigureAwait(false))
        {
            if (builder.Length >= MaxOutputChars)
            {
                builder.Append("\n[remaining messages omitted; narrow the range]");
                break;
            }

            builder.Append('#').Append(stored.Seq.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(MessageJson.RoleName(stored.Message.Role)).Append(": ")
                .Append(MessageJson.ExtractFullText(stored.Message)).Append("\n\n");
            count++;
        }

        return count == 0
            ? new ToolResult($"No stored messages between #{fromSeq} and #{(toSeq?.ToString(CultureInfo.InvariantCulture) ?? "end")}.")
            : new ToolResult(builder.ToString());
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
