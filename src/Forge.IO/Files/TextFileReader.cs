using System.Buffers;
using System.IO.Hashing;
using System.Text;

namespace Forge.IO;

/// <summary>Whole lines taken from a text file, with the 1-based number of the first one.</summary>
/// <param name="Lines">The lines the window holds, each with the bytes the file has.</param>
/// <param name="FirstLine">The 1-based number of the first line returned.</param>
/// <param name="Truncated">Whether the window stopped before the end of the file.</param>
/// <param name="ContentHash">
/// XxHash64 of every byte of the file this read went through, which is the whole file's hash whenever
/// <paramref name="Truncated"/> is false (the reader always starts at byte 0 and only stops early when it is cut), and 0 when
/// the window stopped short: a partial hash would say nothing about the bytes this read never saw. No extra I/O: the bytes are
/// hashed as they are decoded.
/// </param>
public readonly record struct TextFileWindow(string[] Lines, int FirstLine, bool Truncated, ulong ContentHash)
{
    /// <summary>How many lines the window holds.</summary>
    public int LineCount => Lines.Length;
}

/// <summary>
/// A whole text file read for read-modify-write: the text, the encoding it was read in (which the write back must keep),
/// and whether its leading bytes carried a UTF-8 BOM.
/// </summary>
public readonly record struct TextFileContent(string Text, TextFileEncoding Encoding, bool HasUtf8Bom);

/// <summary>The byte encoding detected on an existing file for read and write-back continuity.</summary>
public enum TextFileEncoding
{
    Utf8,
    Utf16Le,
    Utf16Be,
    Gbk,
    Cp1252,
}

/// <summary>UTF-8 BOM presence, dominant line ending and encoding probed from an existing file.</summary>
public readonly record struct TextFileFormatInfo(
    bool HasUtf8Bom,
    TextLineEnding LineEnding,
    TextFileEncoding Encoding = TextFileEncoding.Utf8);

/// <summary>The bytes are not text: they hold a NUL or a C0 control byte, or no supported encoding decodes them strictly.</summary>
public sealed class NotTextFileException(long byteLength)
    : Exception($"The file looks binary or is not text in UTF-8, UTF-16, GBK or Windows-1252 ({byteLength} bytes).")
{
    /// <summary>The size of the whole file in bytes, for messages that name the file.</summary>
    public long ByteLength { get; } = byteLength;
}

/// <summary>
/// Text reads bounded by a byte budget. The encoding comes from a leading BOM (UTF-8, UTF-16LE, UTF-16BE); without one
/// the bytes decide among strict UTF-8, GBK and Windows-1252, the first that decodes them strictly. Every byte handed
/// out must be valid in that encoding: a decode failure is a <see cref="NotTextFileException"/>, never U+FFFD. A window
/// streams the file in pooled chunks, so reading a hundred lines of a hundred-megabyte file touches one chunk and
/// allocates the size of the answer.
/// </summary>
public static class TextFileReader
{
    /// <summary>How many leading bytes decide the encoding and the binary check.</summary>
    public const int ProbeBytes = 8 * 1024;

    private const int ChunkBytes = 64 * 1024;
    private const int Utf8BomLength = 3;
    private const int Utf16BomLength = 2;

    /// <summary>
    /// Reads the lines from <paramref name="firstLine"/> up to <paramref name="maxLines"/> lines or
    /// <paramref name="maxBytes"/> bytes, whichever comes first. Nothing beyond the limit that fires is kept, so a
    /// window of an arbitrarily large file allocates the size of the window.
    /// </summary>
    /// <exception cref="NotTextFileException">The bytes are binary or not text in a supported encoding.</exception>
    public static async ValueTask<TextFileWindow> ReadWindowAsync(
        string path,
        int firstLine,
        int maxLines,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(firstLine, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLines, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);

        var chunk = ArrayPool<byte>.Shared.Rent(Math.Max(ChunkBytes, ProbeBytes));
        var window = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            using var stream = OpenRead(path);
            var probed = await FillAsync(stream, chunk, ProbeBytes, cancellationToken).ConfigureAwait(false);
            var hash = new XxHash64();
            hash.Append(chunk.AsSpan(0, probed));
            var sniffed = Sniff(chunk.AsSpan(0, probed), stream.Length);
            var breaks = sniffed.Breaks;
            var header = sniffed.Header;

            // The probe is the first slice of the scan; dropping the BOM keeps every later slice aligned.
            var available = probed - header;
            chunk.AsSpan(header, available).CopyTo(chunk);

            var lineNumber = 1;
            var windowLength = 0;
            var windowScan = 0;
            var capturedLines = 0;
            var truncated = false;
            var eof = false;
            var finished = false;

            while (true)
            {
                var usable = breaks.Wide ? available & ~1 : available;
                var slice = chunk.AsSpan(0, usable);
                var position = 0;

                while (position < usable)
                {
                    if (lineNumber < firstLine)
                    {
                        var newline = breaks.IndexOfNewline(slice, position);
                        if (newline < 0)
                        {
                            position = usable;
                            break;
                        }

                        position = newline + breaks.Length;
                        lineNumber++;
                        continue;
                    }

                    var room = maxBytes - windowLength;
                    if (room == 0)
                    {
                        truncated = true;
                        finished = true;
                        break;
                    }

                    var take = Math.Min(usable - position, room);
                    var appended = windowLength + take;
                    slice.Slice(position, take).CopyTo(window.AsSpan(windowLength));
                    position += take;

                    var scan = windowScan;
                    var newlines = 0;
                    var cut = -1;
                    while (true)
                    {
                        var newline = breaks.IndexOfNewline(window.AsSpan(0, appended), scan);
                        if (newline < 0)
                        {
                            scan = appended;
                            break;
                        }

                        newlines++;
                        scan = newline + breaks.Length;
                        if (capturedLines + newlines == maxLines)
                        {
                            cut = scan;
                            break;
                        }
                    }

                    if (cut >= 0)
                    {
                        truncated = cut < appended;
                        windowLength = cut;
                        windowScan = cut;
                        capturedLines = maxLines;
                        finished = true;
                        break;
                    }

                    capturedLines += newlines;
                    windowScan = scan;
                    windowLength = appended;
                }

                if (finished)
                {
                    break;
                }

                var carry = available - usable;
                if (carry > 0)
                {
                    chunk[0] = chunk[usable];
                }

                if (eof)
                {
                    break;
                }

                var want = lineNumber >= firstLine
                    ? Math.Max(1, Math.Min(chunk.Length - carry, maxBytes - windowLength))
                    : chunk.Length - carry;
                var read = await stream.ReadAsync(chunk.AsMemory(carry, want), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    eof = true;
                    available = 0;
                    continue;
                }

                // The bytes are hashed as they arrive: every byte of the file passes through here exactly once, in order, so
                // reaching the end of the file is the whole-file hash without a second read of it.
                hash.Append(chunk.AsSpan(carry, read));
                available = carry + read;
                if (lineNumber >= firstLine && windowLength >= maxBytes)
                {
                    truncated = true;
                    break;
                }
            }

            // A window that ended on its last line still has to ask whether the file has more, or the answer overstates
            // itself as complete.
            if (finished && !truncated && !eof)
            {
                truncated = await stream.ReadAsync(chunk.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) > 0;
            }

            return new TextFileWindow(
                DecodeWindow(window, windowLength, capturedLines + 1, sniffed, truncated, stream.Length),
                firstLine,
                truncated,
                truncated ? 0 : hash.GetCurrentHashAsUInt64());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
            ArrayPool<byte>.Shared.Return(window);
        }
    }

    /// <summary>
    /// Reads a whole text file for a read-modify-write, reporting the encoding it was read in and whether its leading
    /// bytes carried a UTF-8 BOM. The whole buffer is the detection sample, so a file whose first 8 KiB are plain ASCII
    /// and whose GBK bytes come later is still read as GBK.
    /// </summary>
    /// <exception cref="InvalidOperationException">The file is larger than <paramref name="maxBytes"/>.</exception>
    /// <exception cref="NotTextFileException">The bytes are binary or not text in a supported encoding.</exception>
    public static async ValueTask<TextFileContent> ReadAllTextWithBomAsync(string path, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);

        using var stream = OpenRead(path);
        var length = stream.Length;
        if (length > maxBytes)
        {
            throw new InvalidOperationException(
                $"'{path}' is {length} bytes, over the {maxBytes}-byte read limit.");
        }

        var buffer = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            var read = await FillAsync(stream, buffer, (int)length, cancellationToken).ConfigureAwait(false);
            var sniffed = Sniff(buffer.AsSpan(0, read), length);
            string text;
            try
            {
                text = sniffed.Codec.GetString(buffer, sniffed.Header, read - sniffed.Header);
            }
            catch (DecoderFallbackException)
            {
                // The detector tolerates a sequence its sample ends inside; the file itself does not end there.
                throw new NotTextFileException(length);
            }

            return new TextFileContent(text, sniffed.Encoding, HasUtf8Bom: sniffed.Header == Utf8BomLength);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Probes the leading <see cref="ProbeBytes"/> of an existing file for a UTF-8 BOM and dominant line ending; returns
    /// <c>(false, Lf)</c> when the file is absent or empty.
    /// </summary>
    public static async ValueTask<TextFileFormatInfo> ProbeFormatAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FileStream stream;
        try
        {
            stream = OpenRead(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new TextFileFormatInfo(HasUtf8Bom: false, TextLineEnding.Lf);
        }

        using (stream)
        {
            var length = stream.Length;
            if (length == 0)
            {
                return new TextFileFormatInfo(HasUtf8Bom: false, TextLineEnding.Lf);
            }

            var want = (int)Math.Min(length, ProbeBytes);
            var buffer = ArrayPool<byte>.Shared.Rent(want);
            try
            {
                var read = await FillAsync(stream, buffer, want, cancellationToken).ConfigureAwait(false);
                var probe = buffer.AsSpan(0, read);
                var truncated = read < length;

                if (probe.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
                {
                    return new TextFileFormatInfo(
                        HasUtf8Bom: true,
                        LineEndings.DetectFromUtf8(probe[Utf8BomLength..], truncated));
                }

                if (probe.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])
                    || probe.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
                {
                    var bigEndian = probe[0] == 0xFE;
                    var encoding = bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;
                    var usable = Math.Max(0, read - Utf16BomLength) & ~1;
                    var decoded = encoding.GetString(probe.Slice(Utf16BomLength, usable));
                    return new TextFileFormatInfo(
                        HasUtf8Bom: false,
                        LineEndings.Detect(decoded, truncated || usable < read - Utf16BomLength),
                        bigEndian ? TextFileEncoding.Utf16Be : TextFileEncoding.Utf16Le);
                }

                TextFileEncoding detected;
                try
                {
                    detected = Narrow(probe, length).Encoding;
                }
                catch (NotTextFileException)
                {
                    // A binary file being overwritten needs no encoding of its own: the new text is written as UTF-8.
                    return new TextFileFormatInfo(HasUtf8Bom: false, TextLineEnding.Lf);
                }

                return new TextFileFormatInfo(HasUtf8Bom: false, LineEndings.DetectFromUtf8(probe, truncated), detected);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static FileStream OpenRead(string path) => new(
        path,
        new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        });

    private static async ValueTask<int> FillAsync(Stream stream, byte[] buffer, int count, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, count - total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    /// <summary>
    /// What a sample of bytes says a file is: the encoding, its BOM length, the width of its line terminator, and whether
    /// the sample was pure ASCII — which every narrow encoding decodes alike, so it decides nothing.
    /// </summary>
    private readonly record struct Sniffed(TextFileEncoding Encoding, Encoding Codec, LineBreaks Breaks, int Header, bool PlainAscii);

    /// <summary>
    /// Detects the encoding from a leading sample: a BOM names it outright (UTF-8, UTF-16LE, UTF-16BE); without one the
    /// sample is read as strict UTF-8, else as GBK, else as Windows-1252 — the first encoding it is valid text in, with
    /// Chinese taking precedence when a byte pair is valid in both GBK and Windows-1252.
    /// </summary>
    private static Sniffed Sniff(ReadOnlySpan<byte> sample, long byteLength)
    {
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return new Sniffed(
                TextFileEncoding.Utf8, TextCodecs.Of(TextFileEncoding.Utf8), LineBreaks.Narrow, Utf8BomLength, PlainAscii: false);
        }

        if (sample.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            return new Sniffed(
                TextFileEncoding.Utf16Le, TextCodecs.Of(TextFileEncoding.Utf16Le), LineBreaks.LittleEndian16, Utf16BomLength, PlainAscii: false);
        }

        if (sample.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return new Sniffed(
                TextFileEncoding.Utf16Be, TextCodecs.Of(TextFileEncoding.Utf16Be), LineBreaks.BigEndian16, Utf16BomLength, PlainAscii: false);
        }

        return Narrow(sample, byteLength);
    }

    /// <summary>
    /// Detects a BOM-less narrow encoding from <paramref name="sample"/>: NUL → not text; pure ASCII → undecided (reported
    /// as UTF-8 with <see cref="Sniffed.PlainAscii"/>); strict UTF-8 → UTF-8; a C0 control byte other than tab, line feed,
    /// form feed and carriage return → not text; strict GBK → GBK; otherwise Windows-1252, whose decoder takes all bytes.
    /// </summary>
    private static Sniffed Narrow(ReadOnlySpan<byte> sample, long byteLength)
    {
        if (sample.Contains((byte)0))
        {
            throw new NotTextFileException(byteLength);
        }

        if (sample.IndexOfAnyInRange((byte)0x80, (byte)0xFF) < 0)
        {
            return new Sniffed(
                TextFileEncoding.Utf8, TextCodecs.Of(TextFileEncoding.Utf8), LineBreaks.Narrow, 0, PlainAscii: true);
        }

        if (Decodable(TextCodecs.Of(TextFileEncoding.Utf8), sample))
        {
            return new Sniffed(
                TextFileEncoding.Utf8, TextCodecs.Of(TextFileEncoding.Utf8), LineBreaks.Narrow, 0, PlainAscii: false);
        }

        // A UTF-8 file may carry control bytes (an ANSI log has ESC); a legacy candidate does not, and a binary sample
        // commonly does, so only the legacy fallback screens them.
        if (HasBinaryControl(sample))
        {
            throw new NotTextFileException(byteLength);
        }

        if (Decodable(TextCodecs.Of(TextFileEncoding.Gbk), sample))
        {
            return new Sniffed(
                TextFileEncoding.Gbk, TextCodecs.Of(TextFileEncoding.Gbk), LineBreaks.Narrow, 0, PlainAscii: false);
        }

        return new Sniffed(
            TextFileEncoding.Cp1252, TextCodecs.Of(TextFileEncoding.Cp1252), LineBreaks.Narrow, 0, PlainAscii: false);
    }

    /// <summary>True when <paramref name="sample"/> decodes strictly under <paramref name="codec"/>; a sequence the sample
    /// cut in half at its end is not a failure, because a sample is a prefix and not the whole file.</summary>
    private static bool Decodable(Encoding codec, ReadOnlySpan<byte> sample)
    {
        try
        {
            codec.GetDecoder().GetCharCount(sample, flush: false);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>A C0 control byte other than tab, line feed, form feed and carriage return: text spells characters as
    /// control bytes in no supported encoding, so one marks a binary sample.</summary>
    private static bool HasBinaryControl(ReadOnlySpan<byte> sample)
    {
        foreach (var value in sample)
        {
            if (value < 0x20 && value is not (0x09 or 0x0A or 0x0C or 0x0D))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The lines of a window, decoded strictly under the sniffed encoding: invalid bytes are a
    /// <see cref="NotTextFileException"/>, never U+FFFD. When the probe was pure ASCII it decided nothing, so the bytes
    /// this window hands out decide instead (GBK, then Windows-1252).
    /// </summary>
    private static string[] DecodeWindow(
        byte[] window,
        int length,
        int capacity,
        in Sniffed sniffed,
        bool truncated,
        long byteLength)
    {
        try
        {
            return DecodeLines(window.AsSpan(0, length), capacity, sniffed.Codec, truncated);
        }
        catch (DecoderFallbackException) when (sniffed.PlainAscii && length > 0)
        {
            var detected = Narrow(window.AsSpan(0, length), byteLength);
            try
            {
                return DecodeLines(window.AsSpan(0, length), capacity, detected.Codec, truncated);
            }
            catch (DecoderFallbackException)
            {
                throw new NotTextFileException(byteLength);
            }
        }
        catch (DecoderFallbackException)
        {
            throw new NotTextFileException(byteLength);
        }
    }

    /// <summary>
    /// The window's lines, decoded in one pass under the strict <paramref name="codec"/> and split on the decoded
    /// <c>'\n'</c>: a line keeps its carriage return, because read hands out the source and a CRLF repository must not be
    /// rewritten on the way to the model. When <paramref name="truncated"/> the byte budget may have cut the last
    /// character in half, so the incomplete tail is dropped rather than counted as damage.
    /// </summary>
    private static string[] DecodeLines(ReadOnlySpan<byte> bytes, int capacity, Encoding codec, bool truncated)
    {
        if (bytes.IsEmpty)
        {
            return [];
        }

        var chars = ArrayPool<char>.Shared.Rent(codec.GetMaxCharCount(bytes.Length));
        try
        {
            var written = codec.GetDecoder().GetChars(bytes, chars, flush: !truncated);
            var text = chars.AsSpan(0, written);
            var lines = new List<string>(capacity);
            var start = 0;
            while (start < text.Length)
            {
                var newline = text[start..].IndexOf('\n');
                if (newline < 0)
                {
                    lines.Add(text[start..].ToString());
                    break;
                }

                lines.Add(text[start..(start + newline)].ToString());
                start += newline + 1;
            }

            return [.. lines];
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
        }
    }

    /// <summary>One line terminator in a byte stream: a single <c>\n</c> unit, or a two-byte unit of a UTF-16 stream.</summary>
    private readonly struct LineBreaks
    {
        public static readonly LineBreaks Narrow = new(wide: false, (byte)'\n', 0);
        public static readonly LineBreaks LittleEndian16 = new(wide: true, (byte)'\n', 0);
        public static readonly LineBreaks BigEndian16 = new(wide: true, 0, (byte)'\n');

        private readonly bool wide;
        private readonly byte newlineFirst;
        private readonly byte newlineSecond;

        private LineBreaks(bool wide, byte newlineFirst, byte newlineSecond)
        {
            this.wide = wide;
            this.newlineFirst = newlineFirst;
            this.newlineSecond = newlineSecond;
        }

        /// <summary>Two bytes per unit, so a line can only start and end on an even offset.</summary>
        public bool Wide => wide;

        /// <summary>The width of one terminator in bytes.</summary>
        public int Length => wide ? 2 : 1;

        /// <summary>The index of the first terminator at or after <paramref name="start"/>, or -1.</summary>
        public int IndexOfNewline(ReadOnlySpan<byte> buffer, int start)
        {
            if (!wide)
            {
                var found = buffer[start..].IndexOf((byte)'\n');
                return found < 0 ? -1 : start + found;
            }

            for (var index = start; index + 1 < buffer.Length; index += 2)
            {
                if (buffer[index] == newlineFirst && buffer[index + 1] == newlineSecond)
                {
                    return index;
                }
            }

            return -1;
        }
    }
}
