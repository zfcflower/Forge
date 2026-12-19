using System.Buffers;
using System.Globalization;
using System.Text;

namespace Forge.App.Services;

/// <summary>
/// The preview of a file-backed row: the first lines of a file, or the lines around a position. A read is bounded in
/// characters and lines, runs on the thread pool, and the last file is kept decoded so moving the selection between the
/// lines of one file costs nothing - the palette's arrow keys are the hot path here, not the disk.
/// </summary>
internal sealed class PalettePreview
{
    /// <summary>Lines of a file preview when the row has no position: the head of the file.</summary>
    public const int HeadLines = 40;

    /// <summary>Lines shown before and after a position, so a match has context without becoming a file viewer.</summary>
    public const int AroundLines = 12;

    /// <summary>
    /// Characters kept from one file at most. Past it a preview stops and shows the tail rather than pretending the file
    /// is short; the bound exists so a generated megabyte file cannot turn one arrow key into a large allocation.
    /// </summary>
    public const int MaxPreviewChars = 256 * 1024;

    private const char LineBreak = '\n';
    private const char CarriageReturn = '\r';

    private readonly Lock gate = new();
    private string? cachedPath;
    private CachedContent? cachedContent;
    private bool cachedHeadOnly;

    private sealed class CachedContent(string text, int[] lineEnds)
    {
        public static readonly CachedContent Empty = new(string.Empty, []);
        public readonly string Text = text;
        // lineEnds[i] is the exclusive end offset of line i (0-based); start offset is i == 0 ? 0 : lineEnds[i - 1].
        public readonly int[] LineEnds = lineEnds;
        public int LineCount => LineEnds.Length;
    }

    /// <summary>
    /// The preview text of <paramref name="absolutePath"/>: numbered lines, the head when <paramref name="line"/> is 0 or
    /// 1, otherwise the window around the 1-based line. A line past what the character budget kept shows the tail of the
    /// kept text; a binary file (a NUL in its first chunk) and an empty file preview as the empty string. Null when the
    /// file cannot be read (missing, unreadable).
    /// </summary>
    public async Task<string?> ReadAsync(string absolutePath, int line, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);
        try
        {
            var lines = await Task.Run(() => Content(absolutePath, line, ct), ct).ConfigureAwait(false);
            return Window(lines, line);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or EncoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>Drops the decoded file; called when the palette closes so a long session holds no file text.</summary>
    public void Clear()
    {
        lock (gate)
        {
            cachedPath = null;
            cachedContent = null;
            cachedHeadOnly = false;
        }
    }

    private CachedContent Content(string path, int line, CancellationToken ct)
    {
        var needAll = line > 1;
        lock (gate)
        {
            if (cachedPath is not null && cachedContent is not null
                && string.Equals(cachedPath, path, StringComparison.Ordinal)
                && (!cachedHeadOnly || !needAll))
            {
                return cachedContent;
            }
        }

        var maxLines = needAll ? int.MaxValue : HeadLines;
        var read = ReadLines(path, maxLines, ct);
        lock (gate)
        {
            cachedPath = path;
            cachedContent = read;
            cachedHeadOnly = !needAll;
        }

        return read;
    }

    /// <summary>
    /// Decodes at most <see cref="MaxPreviewChars"/> characters into a single string with line start/length tables.
    /// The characters are read in chunks and split here rather than with <see cref="StreamReader.ReadLine"/>, because
    /// that method materializes a whole line before any budget can apply - and a minified bundle is one line of megabytes,
    /// which is exactly the file a preview must not allocate. An over-budget line is kept truncated.
    /// </summary>
    private static CachedContent ReadLines(string path, int maxLines, CancellationToken ct)
    {
        var initialLines = Math.Min(maxLines, 64);
        var ends = new List<int>(initialLines);
        var text = new StringBuilder(Math.Min(initialLines * 64, 4096));
        var budget = MaxPreviewChars;
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 16 * 1024, FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = ArrayPool<char>.Shared.Rent(8 * 1024);
        try
        {
            var lineStart = 0;
            var first = true;
            while (budget > 0 && ends.Count < maxLines)
            {
                ct.ThrowIfCancellationRequested();
                var read = reader.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                var remaining = buffer.AsSpan(0, read);
                if (first)
                {
                    // The file list carries images, archives and executables too. A NUL in the first chunk is the same
                    // "binary" test the content search applies; such a file has no lines to show, only decoder noise.
                    first = false;
                    if (remaining.Contains('\0'))
                    {
                        return CachedContent.Empty;
                    }
                }

                while (remaining.Length > 0 && budget > 0 && ends.Count < maxLines)
                {
                    var newline = remaining.IndexOf(LineBreak);
                    if (newline < 0)
                    {
                        AppendBounded(text, remaining, ref budget);
                        break;
                    }

                    AppendBounded(text, remaining[..newline], ref budget);
                    TrimCarriageReturn(text, lineStart);
                    ends.Add(text.Length);
                    lineStart = text.Length;
                    budget--;
                    remaining = remaining[(newline + 1)..];
                }
            }

            if (text.Length > lineStart && ends.Count < maxLines)
            {
                TrimCarriageReturn(text, lineStart);
                ends.Add(text.Length);
            }

            return ends.Count == 0
                ? CachedContent.Empty
                : new CachedContent(text.ToString(), ends.ToArray());
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    /// <summary>Appends what the budget still allows of <paramref name="text"/>; the budget counts characters.</summary>
    private static void AppendBounded(StringBuilder target, ReadOnlySpan<char> text, ref int budget)
    {
        if (budget <= 0 || text.IsEmpty)
        {
            return;
        }

        if (text.Length > budget)
        {
            text = text[..budget];
        }

        target.Append(text);
        budget -= text.Length;
    }

    private static void TrimCarriageReturn(StringBuilder target, int lineStart)
    {
        if (target.Length > lineStart && target[^1] == CarriageReturn)
        {
            target.Length--;
        }
    }

    private static string? Window(CachedContent content, int line)
    {
        if (content.LineCount == 0)
        {
            return string.Empty;
        }

        var first = 1;
        var last = Math.Min(content.LineCount, HeadLines);
        if (line > 1)
        {
            if (line > content.LineCount)
            {
                // The position is in the part the character budget cut off: show the tail rather than a wrong window.
                first = Math.Max(1, content.LineCount - AroundLines * 2);
                last = content.LineCount;
            }
            else
            {
                first = Math.Max(1, line - AroundLines);
                last = Math.Min(content.LineCount, line + AroundLines);
            }
        }

        var builder = new StringBuilder((last - first + 1) * 32);
        var textSpan = content.Text.AsSpan();
        Span<char> numBuf = stackalloc char[16];
        for (var index = first; index <= last; index++)
        {
            if (builder.Length > 0)
            {
                builder.Append(LineBreak);
            }

            index.TryFormat(numBuf, out var written, provider: CultureInfo.InvariantCulture);
            var pad = 5 - written;
            if (pad > 0)
            {
                builder.Append(' ', pad);
            }

            builder.Append(numBuf[..written]).Append("  ");
            var start = index == 1 ? 0 : content.LineEnds[index - 2];
            var len = content.LineEnds[index - 1] - start;
            if (len > 0)
            {
                builder.Append(textSpan.Slice(start, len));
            }
        }

        return builder.ToString();
    }
}
