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
        """{"type":"object","properties":{"artifactId":{"type":"string","description":"Artifact id from a truncated tool result's note, or from the `full report: artifact '…'` fact of a session receipt."},"offset":{"type":"integer","description":"First line to return, 1-based; negative counts from the end (-400 = the last 400 lines). Default 1."},"limit":{"type":"integer","description":"Lines to return; default 2000, at most 4000 (a larger value is capped, and the answer says so). The window is one answer budget in characters and stops at a line boundary; a single line longer than that is cut inside the line - continue it with `column`.","minimum":1},"column":{"type":"integer","description":"Character (code point) inside the first line to start at, 0-based; only needed to continue a line the answer reported as cut. Default 0."}},"required":["artifactId"],"additionalProperties":false}""";

    private readonly IArtifactStore artifacts;

    public ReadArtifactTool(IArtifactStore artifacts, int windowChars)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        this.artifacts = artifacts;
        this.windowChars = Math.Max(1, windowChars);
        windowBytes = (int)Math.Clamp((long)this.windowChars * 4 + 512, 4096, MaxWindowBytes);
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read part or all of a stored artifact by line range: the whole text a truncated tool result points at, or the " +
        "full report a session receipt's `[--- full report: artifact '…' ---]` fact names. `offset` is " +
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
            if (!root.TryGetProperty("artifactId", out var idElement) || idElement.ValueKind != JsonValueKind.String)
            {
                return new ToolResult("read_artifact requires an 'artifactId' string.", IsError: true);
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
            // The window's own description is harness metadata, so it is one fact line like every other: the artifact's
            // text then starts on the line after it, and nothing of the harness is mixed into a line of the artifact.
            builder.Append(HarnessMarkers.FactJoin(
                    "artifact '" + id + "'",
                    total.ToString("N0", CultureInfo.InvariantCulture) + " lines",
                    info.SizeBytes.ToString("N0", CultureInfo.InvariantCulture) + " bytes",
                    column > 0
                        ? "window starts at character " + column.ToString("N0", CultureInfo.InvariantCulture)
                            + " of line " + first.ToString("N0", CultureInfo.InvariantCulture)
                        : string.Empty))
                .Append("\n\n");
            // The window is counted in characters, so which lines fit is decided on the decoded text: one answer budget, the
            // same number the loop spills at, whatever the script of the artifact (32,000 bytes was a third of a Chinese
            // artifact per call).
            var printed = AppendLines(builder, bytes.Span, (int)first, windowChars);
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
                    Continuation.Json("artifactId", id),
                    Continuation.Json("offset", last),
                    Continuation.Json("column", nextColumn)));
                builder.Append('\n').Append(HarnessMarkers.FactJoin(
                    "truncated",
                    "line " + Number(last) + " continues at character " + nextColumn.ToString(CultureInfo.InvariantCulture),
                    next));
            }
            else if (last < total)
            {
                // The call printed here is copy-pasteable as JSON: a thousands separator would make `{"offset":2,001}`
                // unparseable. Human-facing counts in the same line keep their grouping.
                var next = Continuation.Next(ReadArtifactTool.Name, Continuation.Arguments(
                    Continuation.Json("artifactId", id),
                    Continuation.Json("offset", last + 1)));
                builder.Append('\n').Append(HarnessMarkers.FactJoin(
                    "truncated",
                    "shown lines " + Number(first) + "–" + Number(last) + " of " + total.ToString("N0", CultureInfo.InvariantCulture),
                    next,
                    Previous(id, first, last)));
            }
            else if (first > 1)
            {
                builder.Append('\n').Append(HarnessMarkers.FactJoin(
                    "truncated",
                    "shown lines " + Number(first) + "–" + Number(last) + " of " + total.ToString("N0", CultureInfo.InvariantCulture),
                    "the artifact ends here",
                    Previous(id, first, last)));
            }

            if (lines.Note is { } capNote)
            {
                builder.Append('\n').Append(HarnessMarkers.Fact(capNote));
            }

            return new ToolResult(builder.ToString());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"read_artifact failed: {exception.Message}", IsError: true);
        }
    }

    /// <summary>
    /// The call that steps one page back from lines <paramref name="first"/>–<paramref name="last"/>, addressed positively so the
    /// model never does the relative arithmetic itself. It steps by the lines this answer actually showed, not by the requested
    /// limit: the character window usually stops short of it, and stepping by the request would skip a page.
    /// </summary>
    private static string Previous(string id, long first, long last) => string.Concat(
        "previous: ", ReadArtifactTool.Name, " ",
        Continuation.Arguments(
            Continuation.Json("artifactId", id),
            Continuation.Json("offset", Math.Max(1, first - (last - first + 1)))));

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
            // A window that starts inside a line prints that line's suffix; the header fact above says so, so no ellipsis is
            // glued in front of the artifact's own text (forge-io R19). The line number slot stays: it is this tool's
            // documented format, not metadata about the window.
            builder.Append(' ', width - number.Length).Append(number).Append('→').Append(shown).Append('\n');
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
