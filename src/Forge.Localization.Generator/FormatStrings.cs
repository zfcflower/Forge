namespace Forge.Localization.Generator;

/// <summary>
/// Composite-format validation: paired braces (<c>{{</c>/<c>}}</c> are escapes, as in <c>string.Format</c>) and
/// ASCII-digit placeholder indices. The alignment and format parts after the index are not interpreted.
/// </summary>
internal static class FormatStrings
{
    /// <summary>
    /// Validates <paramref name="text"/>; <paramref name="maxIndex"/> is the largest placeholder index, or -1 when
    /// the text has none. <paramref name="reason"/> says why an invalid text was rejected.
    /// </summary>
    internal static bool Validate(string text, out int maxIndex, out string reason)
    {
        maxIndex = -1;
        var literalGroups = 0;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '{')
            {
                if (i + 1 < text.Length && text[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }

                var close = text.IndexOf('}', i + 1);
                if (close < 0)
                {
                    reason = "a '{' has no matching '}'";
                    return false;
                }

                var index = Placeholder(text, i, close);
                if (index.Length == 0)
                {
                    // A balanced brace group that is not an index ({session}, {}): shown as written, so a text that is
                    // never formatted may hold one. Rejected below when the text also has a real placeholder.
                    literalGroups++;
                    i = close + 1;
                    continue;
                }

                for (var j = 0; j < index.Length; j++)
                    if (index[j] < '0' || index[j] > '9')
                    {
                        literalGroups++;
                        goto next;
                    }

                var value = ParseIndex(index);
                if (value > maxIndex) maxIndex = value;
            next:
                i = close + 1;
                continue;
            }

            if (c == '}')
            {
                if (i + 1 < text.Length && text[i + 1] == '}')
                {
                    i += 2;
                    continue;
                }

                reason = "a '}' has no matching '{'";
                return false;
            }

            i++;
        }

        if (maxIndex >= 0 && literalGroups > 0)
        {
            // This text is handed to string.Format, which would throw on the brace group: it has to be escaped ({{ }}).
            reason = "the text has placeholders and also a brace group that is not one; escape the literal braces as '{{' and '}}'";
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>The largest placeholder index of an already validated text, or -1 when there is none.</summary>
    internal static int MaxIndex(string text) =>
        Validate(text, out var maxIndex, out _) ? maxIndex : -1;

    /// <summary>Every placeholder index of an already validated text, in order of appearance.</summary>
    internal static List<int> Indices(string text)
    {
        var result = new List<int>();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '{')
            {
                if (i + 1 < text.Length && text[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }

                var close = text.IndexOf('}', i + 1);
                if (close < 0) return result;
                result.Add(ParseIndex(Placeholder(text, i, close)));
                i = close + 1;
                continue;
            }

            i++;
        }

        return result;
    }

    /// <summary>The placeholder index between the braces at <paramref name="open"/> and <paramref name="close"/>.</summary>
    private static string Placeholder(string text, int open, int close)
    {
        var end = close;
        for (var j = open + 1; j < close; j++)
            if (text[j] is ',' or ':')
            {
                end = j;
                break;
            }

        return text.Substring(open + 1, end - open - 1);
    }

    private static int ParseIndex(string digits)
    {
        // Leading zeros are legal; a longer run of digits than any format call could ever index still parses.
        var value = 0;
        foreach (var c in digits)
        {
            value = value * 10 + (c - '0');
            if (value > 1_000_000)
                return value;
        }

        return value;
    }
}
