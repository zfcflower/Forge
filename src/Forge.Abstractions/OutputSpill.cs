using System.Buffers;
using System.Globalization;
using System.Text;

namespace Forge.Abstractions;

public static class OutputSpill
{
    public const string SavedMarker = "full output saved to ";
    public const string SaveFailedMarker = "full output could not be saved: ";

    /// <summary>Threshold above which <see cref="Preview"/> encodes only head/tail windows instead of the full text.</summary>
    private const int WindowedPreviewMinBytes = 64 * 1024;

    /// <summary>Above this size a spill avoids materialising the whole text as one UTF-8 buffer.</summary>
    private const int MaxFullBufferBytes = 1024 * 1024;

    private const int SaveTextChunkChars = 16 * 1024;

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
        CancellationToken ct,
        Action<Exception>? onSaveFailure = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!budget.Spills || text.Length == 0)
        {
            return text;
        }

        var totalBytes = OutputText.ByteCount(text);
        if (totalBytes <= budget.InlineBytes && (budget.MaxLines <= 0 || !OutputText.ExceedsLines(text.AsSpan(), budget.MaxLines)))
        {
            return text;
        }

        var saved = await SaveTextAsync(outputs, text, totalBytes, onSaveFailure, ct).ConfigureAwait(false);
        var totalLines = saved.LineCount >= 0 ? saved.LineCount : OutputText.LineCount(text);
        return BuildPreviewFromText(text, totalBytes, budget.InlineBytes, budget.MaxLines, totalLines, saved.Label);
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
        if (maxBytes <= 0 || text.Length == 0)
        {
            return text;
        }

        var totalBytes = OutputText.ByteCount(text);
        if (totalBytes <= maxBytes && (maxLines <= 0 || !OutputText.ExceedsLines(text.AsSpan(), maxLines)))
        {
            return text;
        }

        var totalLines = countLines ? OutputText.LineCount(text) : -1;
        return BuildPreviewFromText(text, totalBytes, maxBytes, maxLines, totalLines, saved);
    }

    private static string BuildWindowedPreview(string text, int totalBytes, int maxBytes, int maxLines, int totalLines, string saved)
    {
        var headBudget = (maxBytes + 1) / 2;
        var tailBudget = maxBytes / 2;
        var headWindowLimit = headBudget + 8;
        var tailWindowLimit = tailBudget + 8;

        var span = text.AsSpan();
        int headChars;
        int headWindowBytes;
        int tailCharStart;
        int tailWindowBytes;
        var ascii = true;
        var headCharsLimit = Math.Min(span.Length, headWindowLimit);
        var tailCharLimit = Math.Max(0, span.Length - tailWindowLimit);
        for (var index = 0; index < headCharsLimit; index++)
        {
            if (!char.IsAscii(span[index]))
            {
                ascii = false;
                break;
            }
        }

        if (ascii)
        {
            for (var index = tailCharLimit; index < span.Length; index++)
            {
                if (!char.IsAscii(span[index]))
                {
                    ascii = false;
                    break;
                }
            }
        }

        if (ascii)
        {
            headChars = headCharsLimit;
            headWindowBytes = headChars;
            tailCharStart = tailCharLimit;
            tailWindowBytes = span.Length - tailCharStart;
        }
        else
        {
            headChars = OutputText.PrefixWithinBytes(span, headWindowLimit, out headWindowBytes);
            tailCharStart = OutputText.SuffixStartWithinBytes(span, tailWindowLimit, out tailWindowBytes);
        }

        var headBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, headWindowBytes));
        var tailBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, tailWindowBytes));
        try
        {
            var headWritten = Encoding.UTF8.GetBytes(span[..headChars], headBuffer);
            var tailWritten = Encoding.UTF8.GetBytes(span[tailCharStart..], tailBuffer);
            var headWindow = headBuffer.AsSpan(0, headWritten);
            var tailWindow = tailBuffer.AsSpan(0, tailWritten);

            var headSize = headBudget;
            if (tailBudget > 0 && headSize < headWindow.Length)
            {
                var lineBreak = headWindow[headSize] == (byte)'\n'
                    ? 1
                    : headWindow[headSize] == (byte)'\r' && headSize + 1 < headWindow.Length && headWindow[headSize + 1] == (byte)'\n' ? 2 : 0;
                if (lineBreak > 0 && tailBudget >= lineBreak)
                {
                    headSize += lineBreak;
                    tailBudget -= lineBreak;
                }
            }

            var headLines = maxLines <= 0 ? int.MaxValue : (maxLines + 1) / 2;
            var tailLines = maxLines <= 0 ? int.MaxValue : maxLines / 2;
            var start = StartEnd(headWindow, headSize, headLines, whole: headSize >= totalBytes);
            var localTailStart = Math.Max(0, tailWindow.Length - tailBudget);
            var localFrom = EndStart(tailWindow, localTailStart, tailLines);
            var endCutsLine = localFrom < tailWindow.Length && localFrom > 0 && tailWindow[localFrom - 1] != (byte)'\n';
            var keptTailBytes = tailWindow.Length - localFrom;
            var cut = Math.Max(0, totalBytes - start - keptTailBytes);

            return FormatPreview(headWindow[..start], tailWindow[localFrom..], endCutsLine, cut, totalLines, saved);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headBuffer);
            ArrayPool<byte>.Shared.Return(tailBuffer);
        }
    }

    private static string BuildPreviewFromText(
        string text,
        int totalBytes,
        int maxBytes,
        int maxLines,
        int totalLines,
        string saved)
    {
        if (maxBytes < totalBytes
            && ((long)totalBytes > Math.Max((long)maxBytes * 2, WindowedPreviewMinBytes) || totalBytes > MaxFullBufferBytes))
        {
            return BuildWindowedPreview(text, totalBytes, maxBytes, maxLines, totalLines, saved);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, totalBytes));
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

    private readonly record struct SavedText(string Label, int LineCount);

    private static async Task<SavedText> SaveTextAsync(
        IToolOutputStore? outputs,
        string text,
        int totalBytes,
        Action<Exception>? onSaveFailure,
        CancellationToken ct)
    {
        if (outputs is null)
        {
            return new SavedText(SaveFailedMarker + "no output store is configured", -1);
        }

        try
        {
            if (outputs is IToolOutputTextStore textStore)
            {
                var saved = textStore.SaveText(text, ct);
                return new SavedText(SavedMarker + saved.Path, saved.LineCount);
            }

            var (path, lines) = await SaveBytesAsync(outputs, text, totalBytes, ct).ConfigureAwait(false);
            return new SavedText(SavedMarker + path, lines);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
            && !(exception is OperationCanceledException && ct.IsCancellationRequested))
        {
            try
            {
                onSaveFailure?.Invoke(exception);
            }
            catch (Exception)
            {
                // A failing diagnostic callback must not turn a handled save failure into an unhandled exception.
            }

            return new SavedText(SaveFailedMarker + Describe(exception), -1);
        }
    }

    private static int LineBreaks(ReadOnlySpan<byte> bytes, bool lastChunk)
    {
        var counted = lastChunk && bytes.Length > 0 ? bytes[..^1] : bytes;
        return counted.Count((byte)'\n');
    }

    private static async Task<(string Path, int LineCount)> SaveBytesAsync(
        IToolOutputStore outputs,
        string text,
        int totalBytes,
        CancellationToken ct)
    {
        if (totalBytes <= MaxFullBufferBytes)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(totalBytes);
            try
            {
                var written = Encoding.UTF8.GetBytes(text.AsSpan(), buffer);
                var path = await outputs.SaveAsync(buffer.AsMemory(0, written), ct).ConfigureAwait(false);
                var lines = written == 0 ? 0 : LineBreaks(buffer.AsSpan(0, written), lastChunk: true) + 1;
                return (path, lines);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        // A store without the streaming companion still owns the path and its retention; stream into the reserved file in
        // bounded chunks so a multi-megabyte spill never needs one contiguous byte array.
        var target = outputs.CreatePath();
        var created = false;
        try
        {
            long lineBreaks = 0;
            await using var stream = new FileStream(
                target,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            created = true;
            var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(SaveTextChunkChars));
            try
            {
                for (var offset = 0; offset < text.Length;)
                {
                    var count = Math.Min(SaveTextChunkChars, text.Length - offset);
                    if (offset + count < text.Length && char.IsHighSurrogate(text[offset + count - 1]))
                    {
                        count--;
                    }

                    var written = Encoding.UTF8.GetBytes(text.AsSpan(offset, count), buffer);
                    var last = offset + count >= text.Length;
                    lineBreaks += LineBreaks(buffer.AsSpan(0, written), last);
                    await stream.WriteAsync(buffer.AsMemory(0, written), ct).ConfigureAwait(false);
                    offset += count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            await stream.FlushAsync(ct).ConfigureAwait(false);
            return (target, text.Length == 0 ? 0 : (int)Math.Min(int.MaxValue, lineBreaks + 1));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!created)
            {
                throw;
            }

            try
            {
                File.Delete(target);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    $"the spilled output '{target}' could not be written ({exception.Message}) and its partial file could not be removed ({cleanup.Message})",
                    exception);
            }

            throw;
        }
    }

    private static string Describe(Exception exception)
    {
        var message = exception.Message;
        var newline = message.AsSpan().IndexOfAny('\r', '\n');
        return newline < 0 ? message : message[..newline];
    }

    private static string BuildPreview(ReadOnlySpan<byte> bytes, int maxBytes, int maxLines, int totalLines, string saved)
    {
        var ends = KeepEnds(bytes, maxBytes, maxLines);
        return FormatPreview(bytes[..ends.Start], bytes[ends.End..], ends.EndCutsLine, ends.Cut, totalLines, saved);
    }

    private static string FormatPreview(
        ReadOnlySpan<byte> startBytes,
        ReadOnlySpan<byte> endBytes,
        bool endCutsLine,
        int cut,
        int totalLines,
        string saved)
    {
        var trimmedHead = TrimOneTrailingNewline(startBytes);
        var trimmedTail = TrimOneTrailingNewline(endBytes);
        var head = trimmedHead.IsEmpty ? string.Empty : Encoding.UTF8.GetString(trimmedHead);
        var tail = trimmedTail.IsEmpty ? string.Empty : Encoding.UTF8.GetString(trimmedTail);
        var builder = new StringBuilder(head.Length + tail.Length + saved.Length + 64);
        if (head.Length > 0)
        {
            builder.Append(head).Append("\n\n");
        }

        AppendCutNote(builder, startBytes, endBytes, endCutsLine, cut, totalLines, saved);
        if (tail.Length > 0)
        {
            builder.Append("\n\n").Append(tail);
        }

        return builder.ToString();
    }

    private static ReadOnlySpan<byte> TrimOneTrailingNewline(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.IsEmpty && bytes[^1] == (byte)'\n')
        {
            return bytes.Length >= 2 && bytes[^2] == (byte)'\r' ? bytes[..^2] : bytes[..^1];
        }

        return bytes;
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
        var headLines = maxLines <= 0 ? int.MaxValue : (maxLines + 1) / 2;
        var tailLines = maxLines <= 0 ? int.MaxValue : maxLines / 2;
        var start = StartEnd(bytes, headSize, headLines, whole: headSize == size);
        var from = EndStart(bytes, tailStart, tailLines);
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

                var lineEnd = bytes[..bound].LastIndexOf((byte)'\n') + 1;
                if (lineEnd > bound / 2)
                {
                    return lineEnd;
                }

                if (bound < bytes.Length && bytes[bound - 1] == (byte)'\r' && bytes[bound] == (byte)'\n')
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
        if (count <= 0 || minFrom >= bytes.Length)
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

    private static void AppendCutNote(
        StringBuilder builder,
        ReadOnlySpan<byte> start,
        ReadOnlySpan<byte> end,
        bool endCutsLine,
        int cut,
        int totalLines,
        string saved)
    {
        if (totalLines < 0)
        {
            builder.Append('[');
            AppendSize(builder, cut);
            builder.Append(" cut; ").Append(saved).Append(']');
            return;
        }

        var first = start.Count((byte)'\n') + 1;
        var endLines = end.Count((byte)'\n') + (end.Length > 0 && end[^1] != (byte)'\n' ? 1 : 0);
        var last = totalLines - endLines + (endCutsLine ? 1 : 0);
        var partly = (start.Length > 0 && start[^1] != (byte)'\n') || endCutsLine;

        builder.Append('[');
        if (partly)
        {
            builder.Append("part of ");
        }

        if (first == last)
        {
            builder.Append(CultureInfo.InvariantCulture, $"line {first}");
        }
        else
        {
            builder.Append(CultureInfo.InvariantCulture, $"lines {first}-{last}");
        }

        builder.Append(CultureInfo.InvariantCulture, $" of {totalLines} cut (");
        AppendSize(builder, cut);
        builder.Append("); ").Append(saved).Append(']');
    }

    private static void AppendSize(StringBuilder builder, int bytes)
    {
        var kb = bytes / 1024.0;
        if (kb < 1)
        {
            if (bytes == 1)
            {
                builder.Append("1 byte");
            }
            else
            {
                builder.Append(CultureInfo.InvariantCulture, $"{bytes} bytes");
            }

            return;
        }

        if (kb > 1024)
        {
            builder.Append(CultureInfo.InvariantCulture, $"{kb / 1024:0.0} MB");
        }
        else
        {
            builder.Append(CultureInfo.InvariantCulture, $"{Math.Floor(kb + 0.5):0} KB");
        }
    }
}
