using System.Text;

namespace Forge.App.Changes.Markdown;

/// <summary>
/// The HTML character references a Markdown text can carry, decoded where inline text is built.
/// <para>
/// A language server's hover answer and a doc comment that went through an XML escaper both arrive with
/// <c>&amp;nbsp;</c> and <c>&amp;lt;</c> in them; Markdown says those are character references, so the reader must see the
/// character, not the escape. The table is deliberately the six references that reach this renderer — XML's five and the
/// non-breaking space an HTML pipeline writes for indentation — plus numeric references, which cover everything else;
/// carrying HTML5's full list here would be a second HTML implementation for text that never contains it. A reference the
/// table does not know stays literal, so prose like <c>AT&amp;T</c> or a half-typed <c>&amp;nbs</c> is never rewritten.
/// </para>
/// </summary>
internal static class MarkdownEntities
{
    /// <summary>Longest reference accepted, in characters: <c>&amp;</c>, up to six hex digits, the one that pads a surrogate pair, and <c>;</c>.</summary>
    private const int LongestReference = 34;

    /// <summary>
    /// Decodes the reference that starts at <paramref name="index"/>, when the text has one there.
    /// </summary>
    /// <param name="text">The Markdown text being parsed.</param>
    /// <param name="index">The offset of its <c>&amp;</c>.</param>
    /// <param name="end">The exclusive end of the range being parsed.</param>
    /// <param name="value">The characters the reference stands for.</param>
    /// <param name="length">How many characters of <paramref name="text"/> the reference spans.</param>
    /// <returns>True when a known reference was decoded.</returns>
    public static bool TryDecode(ReadOnlySpan<char> text, int index, int end, out string value, out int length)
    {
        value = string.Empty;
        length = 0;
        if ((uint)index >= (uint)end || text[index] != '&')
        {
            return false;
        }

        var limit = Math.Min(end, index + LongestReference);
        var semicolon = -1;
        for (var i = index + 1; i < limit; i++)
        {
            if (text[i] == ';')
            {
                semicolon = i;
                break;
            }

            // A reference is letters, digits and '#'; an ampersand or a space before the ';' means this one is prose
            // ("a & b; c") or a reference immediately followed by another ("&amp&nbsp;" is not one reference).
            if (text[i] is '&' or ' ' or '\n' or '\r' or '\t')
            {
                return false;
            }
        }

        if (semicolon < 0)
        {
            return false;
        }

        var body = text[(index + 1)..semicolon];
        if (TryNumeric(body, out value))
        {
            length = semicolon - index + 1;
            return true;
        }

        if (Name(body) is { } named)
        {
            value = named;
            length = semicolon - index + 1;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Decodes every known reference in a text that is not Markdown syntax, for the plain-text form of server markup
    /// (<see cref="Forge.App.Editing.EditorLspMarkup"/>): one pass, so <c>&amp;amp;lt;</c> decodes once and stays <c>&amp;lt;</c>.
    /// </summary>
    /// <param name="text">The text to decode.</param>
    /// <returns>The text with its references replaced.</returns>
    public static string Decode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.IndexOf('&') < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        var plain = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '&' || !TryDecode(text.AsSpan(), i, text.Length, out var value, out var length))
            {
                continue;
            }

            builder.Append(text, plain, i - plain).Append(value);
            i += length - 1;
            plain = i + 1;
        }

        return plain == 0 ? text : builder.Append(text, plain, text.Length - plain).ToString();
    }

    // XML's five, plus the space an HTML pipeline writes for indentation. &nbsp; is a plain space on purpose: a
    // non-breaking space in a card that wraps its own width would decide where lines cannot break, which is the browser's
    // problem to solve and not this renderer's.
    private static string? Name(ReadOnlySpan<char> body) => body.Length switch
    {
        2 when body.SequenceEqual("lt") => "<",
        2 when body.SequenceEqual("gt") => ">",
        3 when body.SequenceEqual("amp") => "&",
        4 when body.SequenceEqual("quot") => "\"",
        4 when body.SequenceEqual("apos") => "'",
        4 when body.SequenceEqual("nbsp") => " ",
        _ => null,
    };

    private static bool TryNumeric(ReadOnlySpan<char> body, out string value)
    {
        value = string.Empty;
        if (body.Length < 2 || body[0] != '#')
        {
            return false;
        }

        var digits = body[1..];
        var hex = digits[0] is 'x' or 'X';
        if (hex)
        {
            digits = digits[1..];
        }

        if (digits.Length is 0 or > 8)
        {
            return false;
        }

        var code = 0;
        foreach (var character in digits)
        {
            var digit = character switch
            {
                >= '0' and <= '9' => character - '0',
                >= 'a' and <= 'f' when hex => character - 'a' + 10,
                >= 'A' and <= 'F' when hex => character - 'A' + 10,
                _ => -1,
            };
            if (digit < 0)
            {
                return false;
            }

            code = (code * (hex ? 16 : 10)) + digit;
            if (code > 0x10FFFF)
            {
                return false;
            }
        }

        // A control character or an unpaired surrogate has no place in a paragraph: the reference stays literal, which is
        // visible and fixable, instead of landing an unrenderable code point in the layout.
        if (code < 0x20 || code is >= 0x7F and <= 0x9F || code is >= 0xD800 and <= 0xDFFF)
        {
            return false;
        }

        value = code == 0xA0 ? " " : char.ConvertFromUtf32(code);
        return true;
    }
}
