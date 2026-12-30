namespace Forge.App.Cushty.Backend;

/// <summary>What a live Markdown range means inside the composer input.</summary>
internal enum ForgeComposerMarkdownKind
{
    BoldMarker,
    BoldText,
    Bullet,
    Ordered,
}

/// <summary>One range of the composer draft that needs live Markdown rendering, as source offsets.</summary>
internal readonly record struct ForgeComposerMarkdownSpan(
    int Start,
    int Length,
    ForgeComposerMarkdownKind Kind);

/// <summary>
/// Finds the live Markdown ranges drawn differently by the composer input: <c>- </c>, <c>* </c> and <c>+ </c> bullet
/// markers, ordered list markers (<c>1. </c> / <c>1) </c>), and <c>**bold**</c> runs. The source text is never edited.
/// Mirrors <c>Forge.App.Services.ComposerMarkdown.Analyze</c>.
/// </summary>
internal static class ForgeComposerMarkdownLive
{
    public static IReadOnlyList<ForgeComposerMarkdownSpan> Analyze(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var spans = new List<ForgeComposerMarkdownSpan>();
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

    private static void AnalyzeLine(
        string text,
        int lineStart,
        int lineEnd,
        List<ForgeComposerMarkdownSpan> spans)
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
                spans.Add(new ForgeComposerMarkdownSpan(marker, 1, ForgeComposerMarkdownKind.Bullet));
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
                    spans.Add(new ForgeComposerMarkdownSpan(marker, end + 1 - marker, ForgeComposerMarkdownKind.Ordered));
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

            spans.Add(new ForgeComposerMarkdownSpan(open, 2, ForgeComposerMarkdownKind.BoldMarker));
            spans.Add(new ForgeComposerMarkdownSpan(contentStart, close - contentStart, ForgeComposerMarkdownKind.BoldText));
            spans.Add(new ForgeComposerMarkdownSpan(close, 2, ForgeComposerMarkdownKind.BoldMarker));
            cursor = close + 2;
        }
    }
}
