namespace Forge.App.Services;

/// <summary>What a live Markdown range means inside the composer input.</summary>
internal enum ComposerMarkdownKind
{
    BoldMarker,
    BoldText,
    Bullet,
    Ordered,
}

/// <summary>One range of the composer draft that needs live Markdown rendering, as source offsets.</summary>
internal readonly record struct ComposerMarkdownSpan(int Start, int Length, ComposerMarkdownKind Kind)
{
    public int End => Start + Length;
}

/// <summary>The selection replacement that continues a Markdown list on a newline.</summary>
internal readonly record struct ComposerListEdit(int Start, int Length, string Replacement)
{
    public int Caret => Start + Replacement.Length;
}

/// <summary>
/// Finds the live Markdown ranges the composer input draws differently: <c>- </c>, <c>* </c> and <c>+ </c> bullet
/// markers, ordered list markers (<c>1. </c> / <c>1) </c>), and <c>**bold**</c> runs. The source text is never edited.
/// </summary>
internal static class ComposerMarkdown
{
    public static IReadOnlyList<ComposerMarkdownSpan> Analyze(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var spans = new List<ComposerMarkdownSpan>();
        var lineStart = 0;
        while (lineStart <= text.Length)
        {
            var lineEnd = lineStart;
            while (lineEnd < text.Length && text[lineEnd] is not ('\n' or '\r'))
            {
                lineEnd++;
            }

            AnalyzeLine(text, lineStart, lineEnd, spans);
            if (lineEnd >= text.Length)
            {
                break;
            }

            lineStart = text[lineEnd] == '\r' && lineEnd + 1 < text.Length && text[lineEnd + 1] == '\n'
                ? lineEnd + 2
                : lineEnd + 1;
        }

        return spans;
    }

    /// <summary>
    /// Continues the list marker when a newline replaces the selection: repeats <c>- </c>, <c>* </c> or <c>+ </c>,
    /// increments <c>1. </c> / <c>1) </c>, and removes the marker when the current item is empty.
    /// </summary>
    public static ComposerListEdit? ContinueList(string? text, int selectionStart, int selectionEnd)
    {
        var value = text ?? string.Empty;
        if (selectionStart < 0 || selectionEnd < selectionStart || selectionEnd > value.Length)
        {
            return null;
        }

        var (lineStart, lineEnd, terminatorLength) = LineAt(value, selectionStart);
        if (selectionEnd > lineEnd)
        {
            return null;
        }

        var markerStart = lineStart;
        while (markerStart < lineEnd && value[markerStart] is ' ' or '\t')
        {
            markerStart++;
        }

        if (markerStart >= lineEnd)
        {
            return null;
        }

        string? nextMarker = null;
        var contentStart = -1;
        var first = value[markerStart];
        if (first is '-' or '*' or '+' && markerStart + 1 < lineEnd && value[markerStart + 1] is ' ' or '\t')
        {
            var gapEnd = markerStart + 1;
            while (gapEnd < lineEnd && value[gapEnd] is ' ' or '\t')
            {
                gapEnd++;
            }

            contentStart = gapEnd;
            nextMarker = value[markerStart..gapEnd];
        }
        else if (char.IsAsciiDigit(first))
        {
            var numberEnd = markerStart;
            while (numberEnd < lineEnd && char.IsAsciiDigit(value[numberEnd]))
            {
                numberEnd++;
            }

            if (numberEnd < lineEnd && value[numberEnd] is '.' or ')'
                && numberEnd + 1 < lineEnd && value[numberEnd + 1] is ' ' or '\t')
            {
                var gapEnd = numberEnd + 1;
                while (gapEnd < lineEnd && value[gapEnd] is ' ' or '\t')
                {
                    gapEnd++;
                }

                contentStart = gapEnd;
                var digits = value[markerStart..numberEnd];
                var next = long.TryParse(
                    digits,
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var number)
                    ? (number + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : digits;
                nextMarker = next + value[numberEnd..gapEnd];
            }
        }

        if (contentStart < 0 || nextMarker is null || selectionStart < contentStart)
        {
            return null;
        }

        if (value.AsSpan(contentStart, lineEnd - contentStart).IsWhiteSpace())
        {
            return new ComposerListEdit(lineStart, lineEnd - lineStart, string.Empty);
        }

        var newline = PreferredNewLine(value, lineEnd, terminatorLength);
        var insertion = newline + value[lineStart..markerStart] + nextMarker;
        return new ComposerListEdit(selectionStart, selectionEnd - selectionStart, insertion);
    }

    private static string PreferredNewLine(string value, int lineEnd, int terminatorLength)
    {
        if (terminatorLength > 0)
        {
            return value.Substring(lineEnd, terminatorLength);
        }

        var cr = value.IndexOf('\r');
        var lf = value.IndexOf('\n');
        if (cr < 0)
        {
            return "\n";
        }

        if (lf < 0 || cr < lf)
        {
            return cr + 1 < value.Length && value[cr + 1] == '\n' ? "\r\n" : "\r";
        }

        return "\n";
    }

    private static (int Start, int End, int TerminatorLength) LineAt(string value, int caret)
    {
        var lineStart = caret;
        while (lineStart > 0 && value[lineStart - 1] is not ('\n' or '\r'))
        {
            lineStart--;
        }

        var lineEnd = caret;
        while (lineEnd < value.Length && value[lineEnd] is not ('\n' or '\r'))
        {
            lineEnd++;
        }

        var terminatorLength = lineEnd >= value.Length
            ? 0
            : value[lineEnd] == '\r' && lineEnd + 1 < value.Length && value[lineEnd + 1] == '\n' ? 2 : 1;
        return (lineStart, lineEnd, terminatorLength);
    }

    private static void AnalyzeLine(string text, int lineStart, int lineEnd, List<ComposerMarkdownSpan> spans)
    {
        var marker = lineStart;
        while (marker < lineEnd && text[marker] is ' ' or '\t')
        {
            marker++;
        }

        if (marker < lineEnd)
        {
            if (text[marker] is '-' or '*' or '+' && marker + 1 < lineEnd && text[marker + 1] is ' ' or '\t')
            {
                spans.Add(new ComposerMarkdownSpan(marker, 1, ComposerMarkdownKind.Bullet));
            }
            else if (char.IsAsciiDigit(text[marker]))
            {
                var end = marker;
                while (end < lineEnd && char.IsAsciiDigit(text[end]))
                {
                    end++;
                }

                if (end < lineEnd && text[end] is '.' or ')' && end + 1 < lineEnd && text[end + 1] is ' ' or '\t')
                {
                    spans.Add(new ComposerMarkdownSpan(marker, end + 1 - marker, ComposerMarkdownKind.Ordered));
                }
            }
        }

        var cursor = lineStart;
        while (cursor + 1 < lineEnd)
        {
            var open = text.IndexOf("**", cursor, lineEnd - cursor, StringComparison.Ordinal);
            if (open < 0)
            {
                break;
            }

            var contentStart = open + 2;
            var close = contentStart < lineEnd
                ? text.IndexOf("**", contentStart, lineEnd - contentStart, StringComparison.Ordinal)
                : -1;
            if (close < 0)
            {
                break;
            }

            if (close == contentStart)
            {
                cursor = close + 2;
                continue;
            }

            spans.Add(new ComposerMarkdownSpan(open, 2, ComposerMarkdownKind.BoldMarker));
            spans.Add(new ComposerMarkdownSpan(contentStart, close - contentStart, ComposerMarkdownKind.BoldText));
            spans.Add(new ComposerMarkdownSpan(close, 2, ComposerMarkdownKind.BoldMarker));
            cursor = close + 2;
        }
    }
}
