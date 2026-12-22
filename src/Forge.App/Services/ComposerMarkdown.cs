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
            var lineEnd = text.IndexOf('\n', lineStart);
            if (lineEnd < 0)
            {
                lineEnd = text.Length;
            }

            AnalyzeLine(text, lineStart, lineEnd, spans);
            if (lineEnd == text.Length)
            {
                break;
            }

            lineStart = lineEnd + 1;
        }

        return spans;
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
