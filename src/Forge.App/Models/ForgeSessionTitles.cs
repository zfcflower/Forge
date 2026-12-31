using System.Buffers;

namespace Forge.App.Models;

/// <summary>
/// Session display labels: a stored title is folded onto one line, stripped of edge punctuation and cut to one tab label.
/// </summary>
internal static class ForgeSessionTitles
{
    /// <summary>
    /// Longest display label, in UTF-16 code units: one tab label (the strip's label is 180px wide, about two dozen
    /// characters). Generated titles are cut to it for display only.
    /// </summary>
    internal const int MaxLength = 24;

    /// <summary>Punctuation a kept word sheds from either end, so a label does not start or end with a colon.</summary>
    private static readonly char[] Edges = [' ', '\t', '.', ',', ':', ';', '!', '?', '(', ')', '[', ']', '"', '\'', '`',
        '，', '。', '、', '：', '；', '！', '？', '（', '）', '「', '」', '“', '”'];

    /// <summary>Clause breaks a long generated title may end at; a colon stays inside the title ("Bug: login loop" is one clause).</summary>
    private static readonly char[] CutBreaks = ['，', '。', '、', '；', '！', '？', ',', ';', '!', '?'];

    /// <summary>The cut breaks as a cached scan set.</summary>
    private static readonly SearchValues<char> BreakChars = SearchValues.Create(CutBreaks);

    /// <summary>
    /// The name a session shows: folded onto one line, edges of punctuation shed, and cut to one tab label. Null when
    /// there is nothing readable in it.
    /// </summary>
    public static string? Name(string? raw)
    {
        var text = Fold(raw);
        if (text is null)
        {
            return null;
        }

        return text.Length <= MaxLength ? text : Cut(text, MaxLength);
    }

    /// <summary>Folds a raw name onto one line and sheds edge punctuation; null when there is nothing readable in it.</summary>
    private static string? Fold(string? raw)
    {
        var text = string.Join(' ', (raw ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim(Edges);
        return text.Length == 0 || !text.Any(char.IsLetterOrDigit) ? null : text;
    }

    /// <summary>
    /// Cuts a long name to a label budget (at most <paramref name="maxLength"/> UTF-16 code units): at a word boundary
    /// when the part before it still fits, otherwise hard at a code-point-safe boundary, so the label never overflows its row
    /// or leaves half a surrogate pair. Callers pass a title longer than the budget.
    /// </summary>
    private static string Cut(string title, int maxLength)
    {
        var probe = title[..SafePrefix(title, maxLength + 1)];
        var clause = probe.AsSpan().IndexOfAny(BreakChars);
        if (clause > 1)
        {
            var trimmed = probe[..clause].TrimEnd(Edges);
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        var boundary = probe.LastIndexOf(' ');
        var hard = title[..SafePrefix(title, maxLength)];
        var result = (boundary > 0 ? probe[..boundary] : hard).TrimEnd(Edges);
        return result.Length == 0 ? hard.TrimEnd(Edges) : result;
    }

    /// <summary>The largest prefix length no longer than <paramref name="limit"/> UTF-16 code units without splitting a surrogate pair.</summary>
    private static int SafePrefix(string text, int limit)
    {
        if (limit >= text.Length)
        {
            return text.Length;
        }

        if (limit <= 0)
        {
            return 0;
        }

        return char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
    }
}
