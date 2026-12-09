using System.Buffers;

namespace Forge.IO;

/// <summary>The dominant line ending of a text file.</summary>
public enum TextLineEnding
{
    Lf,
    CrLf,
    Cr,
}

/// <summary>
/// Line-ending handling for the file tools. Matching runs in the LF view, but nothing is ever re-emitted: read hands out
/// the file as it is, and write/edit/append store exactly the bytes the model gave. FORGE's own LF rule is a rule for this
/// repository, not something these tools may impose on the project they are pointed at.
/// </summary>
internal static class LineEndings
{
    /// <summary>
    /// Rewrites <c>\r\n</c> and a lone <c>\r</c> to <c>\n</c>. Returns the same instance when there is no <c>\r</c>, which
    /// is the common case and costs one vectorized scan.
    /// </summary>
    public static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.AsSpan().IndexOf('\r') < 0)
        {
            return text;
        }

        var buffer = ArrayPool<char>.Shared.Rent(text.Length);
        try
        {
            var length = 0;
            for (var index = 0; index < text.Length; index++)
            {
                var character = text[index];
                if (character != '\r')
                {
                    buffer[length++] = character;
                    continue;
                }

                buffer[length++] = '\n';
                if (index + 1 < text.Length && text[index + 1] == '\n')
                {
                    index++;
                }
            }

            return new string(buffer, 0, length);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// For each character of <paramref name="normalized"/> (the LF view of <paramref name="original"/>), the index in
    /// <paramref name="original"/> it came from; null when there was nothing to normalize. A caller that must edit the file's
    /// own bytes uses this to find the span a match covers without normalizing the file itself.
    /// </summary>
    public static int[]? MapToOriginal(string original, string normalized)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(normalized);
        if (string.Equals(original, normalized, StringComparison.Ordinal))
        {
            return null;
        }

        var map = new int[normalized.Length];
        var target = 0;
        for (var index = 0; index < original.Length && target < map.Length; index++)
        {
            if (original[index] == '\r')
            {
                // CRLF folds into one newline whose origin is the carriage return; a lone CR becomes a newline of its own.
                map[target++] = index;
                if (index + 1 < original.Length && original[index + 1] == '\n')
                {
                    index++;
                }

                continue;
            }

            map[target++] = index;
        }

        return map;
    }

    /// <summary>
    /// The index just past the line break that starts at <paramref name="index"/>: two characters for a CRLF, one otherwise. A
    /// match that ends on a newline of the LF view covers the whole break in the file, so replacing it replaces the break
    /// instead of leaving half of it behind.
    /// </summary>
    public static int EndOfBreak(string original, int index)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, original.Length);
        return original[index] == '\r' && index + 1 < original.Length && original[index + 1] == '\n'
            ? index + 2
            : index + 1;
    }

    /// <summary>
    /// Counts LF, CRLF and lone CR in <paramref name="text"/> and returns the dominant line ending (default LF). When
    /// <paramref name="truncated"/> is true, a trailing <c>\r</c> is ignored so a <c>\r\n</c> split across the probe
    /// boundary is not counted as CR-only.
    /// </summary>
    public static TextLineEnding Detect(ReadOnlySpan<char> text, bool truncated = false) =>
        DetectCore(text, '\r', '\n', truncated);

    /// <summary>
    /// Detects the dominant line ending in an ASCII/UTF-8 byte slice. When <paramref name="truncated"/> is true, a trailing
    /// <c>\r</c> is ignored so a <c>\r\n</c> split across the probe boundary is not counted as CR-only.
    /// </summary>
    public static TextLineEnding DetectFromUtf8(ReadOnlySpan<byte> bytes, bool truncated) =>
        DetectCore(bytes, (byte)'\r', (byte)'\n', truncated);

    private static TextLineEnding DetectCore<T>(ReadOnlySpan<T> data, T crValue, T lfValue, bool truncated)
        where T : struct, IEquatable<T>
    {
        int lf = 0, crlf = 0, cr = 0;
        for (var index = 0; index < data.Length; index++)
        {
            var current = data[index];
            if (current.Equals(crValue))
            {
                if (index + 1 < data.Length)
                {
                    if (data[index + 1].Equals(lfValue))
                    {
                        crlf++;
                        index++;
                    }
                    else
                    {
                        cr++;
                    }
                }
                else if (!truncated)
                {
                    cr++;
                }
            }
            else if (current.Equals(lfValue))
            {
                lf++;
            }
        }

        return PickDominant(lf, crlf, cr);
    }


    private static TextLineEnding PickDominant(int lf, int crlf, int cr)
    {
        if (crlf > lf && crlf >= cr)
        {
            return TextLineEnding.CrLf;
        }

        return cr > lf && cr > crlf ? TextLineEnding.Cr : TextLineEnding.Lf;
    }

    private static string ToCrLf(string lfText)
    {
        var newlines = lfText.AsSpan().Count('\n');
        if (newlines == 0)
        {
            return lfText;
        }

        var buffer = ArrayPool<char>.Shared.Rent(lfText.Length + newlines);
        try
        {
            var written = 0;
            foreach (var character in lfText)
            {
                if (character == '\n')
                {
                    buffer[written++] = '\r';
                }

                buffer[written++] = character;
            }

            return new string(buffer, 0, written);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
}
