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
/// Line-ending normalization, detection and re-emission for file tools: matching runs in LF space, newly created files
/// default to LF, and edits/overwrites/appends of existing files preserve their dominant line ending.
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

    /// <summary>Converts LF-normalized <paramref name="lfText"/> to <paramref name="lineEnding"/>.</summary>
    public static string Apply(string lfText, TextLineEnding lineEnding)
    {
        ArgumentNullException.ThrowIfNull(lfText);
        return lineEnding switch
        {
            TextLineEnding.CrLf => ToCrLf(lfText),
            TextLineEnding.Cr => lfText.IndexOf('\n') < 0 ? lfText : lfText.Replace('\n', '\r'),
            _ => lfText,
        };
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
