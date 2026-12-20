using System.Buffers;
using System.Globalization;
using System.Text;
using Forge.Abstractions.Logging;

namespace Forge.Abstractions;

/// <summary>
/// OpenCode's shared oversized-output shape: save the complete text to a retained file and keep a head and tail whose
/// combined UTF-8 bytes and lines fit the inline budget, separated by one bracket fact naming the cut and the saved path.
/// The layout, line/byte split, cut note and failure wording follow <c>packages/core/src/tool-output.ts</c>, so the loop's
/// generic spill and tools that own their output formatting produce the same receipt. As in OpenCode, the byte and line
/// budgets bound the retained head and tail; the cut note and its blank-line separators are added around them.
/// </summary>
public static class OutputSpill
{
    public const string SavedMarker = "full output saved to ";
    public const string SaveFailedMarker = "full output could not be saved: ";

    /// <summary>
    /// Saves <paramref name="text"/> when it exceeds <paramref name="budget"/> in UTF-8 bytes or lines and returns the
    /// bounded head+tail view with the cut note; a text within the budget is returned unchanged. The byte and line limits
    /// bound the kept head and tail; the cut note and its separators are additional. A missing or failing store still
    /// returns the bounded view, naming the failure in the cut note.
    /// </summary>
    public static async Task<string> SaveAndPreviewAsync(
        string text,
        OutputBudget budget,
        IToolOutputStore? outputs,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!budget.Spills || !OutputText.Exceeds(text, budget.InlineBytes, budget.MaxLines))
        {
            return text;
        }

        var totalBytes = OutputText.ByteCount(text);
        var totalLines = OutputText.LineCount(text);
        var buffer = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            var written = Encoding.UTF8.GetBytes(text.AsSpan(), buffer);
            var saved = await SaveAsync(outputs, buffer.AsMemory(0, written), ct).ConfigureAwait(false);
            return BuildPreview(buffer.AsSpan(0, written), budget.InlineBytes, budget.MaxLines, totalLines, saved);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The same head+tail view used for a spilled result, for a tool that already saved its complete output elsewhere (for
    /// example a shell stream whose file was streamed to disk while the command ran). The text within the byte and line
    /// limits is returned unchanged; a longer text keeps both ends around the cut note naming <paramref name="saved"/>, with
    /// the note and separators added beyond those limits as in <see cref="SaveAndPreviewAsync"/>. When
    /// <paramref name="countLines"/> is false the note reports the cut size only, because the text is already a bounded
    /// capture rather than the complete stream.
    /// </summary>
    public static string Preview(string text, int maxBytes, int maxLines, string saved, bool countLines = true)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(saved);
        if (maxBytes <= 0 || !OutputText.Exceeds(text, maxBytes, maxLines))
        {
            return text;
        }

        var totalBytes = OutputText.ByteCount(text);
        var totalLines = countLines ? OutputText.LineCount(text) : -1;
        var buffer = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            var written = Encoding.UTF8.GetBytes(text.AsSpan(), buffer);
            return BuildPreview(buffer.AsSpan(0, written), maxBytes, maxLines, totalLines, saved);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<string> SaveAsync(IToolOutputStore? outputs, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (outputs is null)
        {
            return SaveFailedMarker + "no output store is configured";
        }

        try
        {
            var path = await outputs.SaveAsync(bytes, ct).ConfigureAwait(false);
            return SavedMarker + path;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
            && !(exception is OperationCanceledException && ct.IsCancellationRequested))
        {
            ForgeLog.Warn("tool-output", $"the full output could not be saved: {exception.Message}", exception);
            return SaveFailedMarker + Describe(exception);
        }
    }

    private static string Describe(Exception exception)
    {
        var message = exception.Message;
        var newline = message.IndexOfAny(['\r', '\n']);
        return newline < 0 ? message : message[..newline];
    }

    private static string BuildPreview(ReadOnlySpan<byte> bytes, int maxBytes, int maxLines, int totalLines, string saved)
    {
        var ends = KeepEnds(bytes, maxBytes, maxLines);
        var head = TrimOneTrailingNewline(Encoding.UTF8.GetString(bytes[..ends.Start]));
        var tail = TrimOneTrailingNewline(Encoding.UTF8.GetString(bytes[ends.End..]));
        var builder = new StringBuilder(head.Length + tail.Length + 128);
        if (head.Length > 0)
        {
            builder.Append(head).Append("\n\n");
        }

        builder.Append(CutNote(bytes, ends, totalLines, saved));
        if (tail.Length > 0)
        {
            builder.Append("\n\n").Append(tail);
        }

        return builder.ToString();
    }

    private static string TrimOneTrailingNewline(string text)
    {
        if (text.EndsWith('\n'))
        {
            return text.Length >= 2 && text[^2] == '\r' ? text[..^2] : text[..^1];
        }

        return text;
    }

    private readonly record struct Ends(int Start, int End, bool EndCutsLine, int Cut);

    private static Ends KeepEnds(ReadOnlySpan<byte> bytes, int maxBytes, int maxLines)
    {
        var size = bytes.Length;
        var headBudget = (maxBytes + 1) / 2;
        var tailBudget = maxBytes / 2;
        var headSize = Math.Min(size, headBudget);
        if (size > maxBytes && tailBudget > 0 && headSize < size)
        {
            // When the head budget lands exactly before a line break, keep that break with the head so the preview names
            // whole lines; the tail gives up the same bytes, keeping head+tail within maxBytes.
            var lineBreak = bytes[headSize] == (byte)'\n'
                ? 1
                : bytes[headSize] == (byte)'\r' && headSize + 1 < size && bytes[headSize + 1] == (byte)'\n' ? 2 : 0;
            if (lineBreak > 0 && tailBudget >= lineBreak)
            {
                headSize += lineBreak;
                tailBudget -= lineBreak;
            }
        }

        var tailStart = Math.Max(0, size - tailBudget);
        var start = StartEnd(bytes, headSize, (maxLines + 1) / 2, whole: headSize == size);
        var from = EndStart(bytes, tailStart, maxLines / 2);
        var endCutsLine = from < size && from > 0 && bytes[from - 1] != (byte)'\n';
        var cut = Math.Max(0, from - start);
        return new Ends(start, from, endCutsLine, cut);
    }

    /// <summary>
    /// Where the kept start of an output ends: after its first <paramref name="count"/> lines, within
    /// <paramref name="limit"/> bytes. A longer start ends after a line break, or before a whole character when that would
    /// drop more than half of it.
    /// </summary>
    private static int StartEnd(ReadOnlySpan<byte> bytes, int limit, int count, bool whole)
    {
        var bound = Math.Min(limit, bytes.Length);
        if (bound <= 0)
        {
            return 0;
        }

        var end = 0;
        for (var line = 0; line < count; line++)
        {
            var next = bytes[end..].IndexOf((byte)'\n');
            next = next < 0 ? -1 : end + next;
            if (next < 0 || next >= bound)
            {
                if (whole)
                {
                    return bound;
                }

                var lineEnd = bound > 0 ? bytes[..bound].LastIndexOf((byte)'\n') + 1 : 0;
                if (lineEnd > bound / 2)
                {
                    return lineEnd;
                }

                if (bound > 0 && bound < bytes.Length && bytes[bound - 1] == (byte)'\r' && bytes[bound] == (byte)'\n')
                {
                    return bound - 1;
                }

                return SplitCharacter(bytes, bound)?.Start ?? bound;
            }

            end = next + 1;
        }

        return end;
    }

    /// <summary>
    /// Where the kept end of an output starts, at <paramref name="from"/> or later: before its last
    /// <paramref name="count"/> lines. A longer end starts after a line break, or after a whole character when that would
    /// drop more than half of it.
    /// </summary>
    private static int EndStart(ReadOnlySpan<byte> bytes, int from, int count)
    {
        var minFrom = Math.Min(Math.Max(0, from), bytes.Length);
        if (count == 0 || minFrom >= bytes.Length)
        {
            return bytes.Length;
        }

        var start = bytes.Length - (bytes[^1] == (byte)'\n' ? 1 : 0);
        for (var line = 0; line < count; line++)
        {
            var previous = start > 0 ? bytes[..start].LastIndexOf((byte)'\n') : -1;
            if (previous < minFrom - 1)
            {
                if (minFrom == 0 || bytes[minFrom - 1] == (byte)'\n')
                {
                    return minFrom;
                }

                var next = bytes[minFrom..].IndexOf((byte)'\n');
                var lineStart = next < 0 ? 0 : minFrom + next + 1;
                if (lineStart > 0 && lineStart < bytes.Length && lineStart - minFrom < (bytes.Length - minFrom) / 2)
                {
                    return lineStart;
                }

                return SplitCharacter(bytes, minFrom)?.End ?? minFrom;
            }

            start = previous;
        }

        return start + 1;
    }

    private readonly record struct Split(int Start, int End);

    /// <summary>The UTF-8 character crossing <paramref name="cut"/>, or null when the offset is already a scalar boundary.</summary>
    private static Split? SplitCharacter(ReadOnlySpan<byte> bytes, int cut)
    {
        var first = Math.Max(0, cut - 3);
        for (var start = cut - 1; start >= first; start--)
        {
            var lead = bytes[start];
            if ((lead & 0xC0) == 0x80)
            {
                continue;
            }

            if (lead < 0xC2 || lead > 0xF4)
            {
                return null;
            }

            var length = lead < 0xE0 ? 2 : lead < 0xF0 ? 3 : 4;
            var end = start + length;
            if (end <= cut)
            {
                return null;
            }

            return end <= bytes.Length ? new Split(start, end) : null;
        }

        return null;
    }

    private static string CutNote(ReadOnlySpan<byte> bytes, Ends ends, int totalLines, string saved)
    {
        var size = FormatSize(ends.Cut);
        if (totalLines < 0)
        {
            return "[" + size + " cut; " + saved + "]";
        }

        var start = bytes[..ends.Start];
        var end = bytes[ends.End..];
        var first = NewlinesIn(start) + 1;
        var endLines = NewlinesIn(end) + (end.Length > 0 && end[^1] != (byte)'\n' ? 1 : 0);
        var last = totalLines - endLines + (ends.EndCutsLine ? 1 : 0);
        var partly = (start.Length > 0 && start[^1] != (byte)'\n') || ends.EndCutsLine;
        var range = first == last
            ? "line " + first.ToString(CultureInfo.InvariantCulture)
            : "lines " + first.ToString(CultureInfo.InvariantCulture) + "-" + last.ToString(CultureInfo.InvariantCulture);
        return "[" + (partly ? "part of " : string.Empty) + range + " of "
            + totalLines.ToString(CultureInfo.InvariantCulture) + " cut (" + size + "); " + saved + "]";
    }

    private static int NewlinesIn(ReadOnlySpan<byte> bytes)
    {
        var count = 0;
        for (var index = bytes.IndexOf((byte)'\n'); index >= 0; index = bytes[(index + 1)..].IndexOf((byte)'\n') is var next and >= 0 ? index + 1 + next : -1)
        {
            count++;
        }

        return count;
    }

    private static string FormatSize(int bytes)
    {
        var kb = bytes / 1024.0;
        if (kb < 1)
        {
            return bytes == 1 ? "1 byte" : bytes.ToString(CultureInfo.InvariantCulture) + " bytes";
        }

        return kb > 1024
            ? (kb / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
            : Math.Floor(kb + 0.5).ToString("0", CultureInfo.InvariantCulture) + " KB";
    }
}
