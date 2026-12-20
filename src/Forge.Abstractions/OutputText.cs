using System.Buffers;
using System.Text;

namespace Forge.Abstractions;

/// <summary>
/// UTF-8 byte and line accounting shared by every tool-output budget. Counting and boundary search are allocation-free;
/// cutting always stops on a whole Unicode scalar value, never inside a surrogate pair or a UTF-8 sequence.
/// </summary>
public static class OutputText
{
    /// <summary>The UTF-8 byte length of <paramref name="text"/>; zero for null or empty.</summary>
    public static int ByteCount(ReadOnlySpan<char> text) => Encoding.UTF8.GetByteCount(text);

    /// <summary>The UTF-8 byte length of <paramref name="text"/>; zero for null or empty.</summary>
    public static int ByteCount(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text.AsSpan());

    /// <summary>
    /// Lines in <paramref name="text"/> under OpenCode's rule: empty is 0, a trailing newline does not open an extra empty
    /// line, and every other <c>\n</c> starts one.
    /// </summary>
    public static int LineCount(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return 0;
        }

        var lines = 1;
        for (var index = text.IndexOf('\n'); index >= 0 && index < text.Length - 1; index = text[(index + 1)..].IndexOf('\n') is var next and >= 0 ? index + 1 + next : -1)
        {
            lines++;
        }

        return lines;
    }

    /// <summary>Lines in <paramref name="text"/>; zero for null or empty.</summary>
    public static int LineCount(string? text) => string.IsNullOrEmpty(text) ? 0 : LineCount(text.AsSpan());

    /// <summary>Whether <paramref name="text"/> exceeds the byte budget or, when positive, the line budget.</summary>
    public static bool Exceeds(ReadOnlySpan<char> text, int maxBytes, int maxLines)
    {
        if (!text.IsEmpty && maxBytes >= 0 && Encoding.UTF8.GetByteCount(text) > maxBytes)
        {
            return true;
        }

        return maxLines > 0 && ExceedsLines(text, maxLines);
    }

    /// <summary>Whether <paramref name="text"/> exceeds the byte budget or, when positive, the line budget.</summary>
    public static bool Exceeds(string? text, int maxBytes, int maxLines) =>
        !string.IsNullOrEmpty(text) && Exceeds(text.AsSpan(), maxBytes, maxLines);

    /// <summary>
    /// The longest prefix of <paramref name="text"/> whose UTF-8 encoding is at most <paramref name="maxBytes"/> bytes.
    /// Returns the prefix length in UTF-16 characters and its exact UTF-8 byte count.
    /// </summary>
    public static int PrefixWithinBytes(ReadOnlySpan<char> text, int maxBytes, out int byteCount)
    {
        byteCount = 0;
        if (maxBytes <= 0 || text.IsEmpty)
        {
            return 0;
        }

        var index = 0;
        while (index < text.Length)
        {
            int consumed;
            int bytes;
            if (text[index] <= '\u007F')
            {
                consumed = 1;
                bytes = 1;
            }
            else
            {
                var status = Rune.DecodeFromUtf16(text[index..], out var rune, out consumed);
                if (status == OperationStatus.Done)
                {
                    bytes = Utf8Length(rune.Value);
                }
                else
                {
                    consumed = 1;
                    bytes = 3;
                }
            }

            if (byteCount + bytes > maxBytes)
            {
                break;
            }

            byteCount += bytes;
            index += consumed;
        }

        return index;
    }

    /// <summary>
    /// The start of the longest suffix of <paramref name="text"/> whose UTF-8 encoding is at most <paramref name="maxBytes"/>
    /// bytes. Returns the suffix start in UTF-16 characters and its exact UTF-8 byte count.
    /// </summary>
    public static int SuffixStartWithinBytes(ReadOnlySpan<char> text, int maxBytes, out int byteCount)
    {
        byteCount = 0;
        if (maxBytes <= 0 || text.IsEmpty)
        {
            return text.Length;
        }

        var index = text.Length;
        while (index > 0)
        {
            int consumed;
            int bytes;
            if (text[index - 1] <= '\u007F')
            {
                consumed = 1;
                bytes = 1;
            }
            else
            {
                var status = Rune.DecodeLastFromUtf16(text[..index], out var rune, out consumed);
                if (status == OperationStatus.Done)
                {
                    bytes = Utf8Length(rune.Value);
                }
                else
                {
                    consumed = 1;
                    bytes = 3;
                }
            }

            if (byteCount + bytes > maxBytes)
            {
                break;
            }

            byteCount += bytes;
            index -= consumed;
        }

        return index;
    }

    private static bool ExceedsLines(ReadOnlySpan<char> text, int maxLines)
    {
        if (text.IsEmpty)
        {
            return false;
        }

        var lines = 1;
        for (var index = text.IndexOf('\n'); index >= 0 && index < text.Length - 1; index = text[(index + 1)..].IndexOf('\n') is var next and >= 0 ? index + 1 + next : -1)
        {
            if (++lines > maxLines)
            {
                return true;
            }
        }

        return false;
    }

    private static int Utf8Length(int codePoint) => codePoint <= 0x7FF ? 2 : codePoint <= 0xFFFF ? 3 : 4;
}
