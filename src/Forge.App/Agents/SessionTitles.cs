using Forge.Core.Agents;

namespace Forge.App.Agents;

/// <summary>
/// Session display labels: a stored title (kept up to <see cref="SessionTitleGenerator.MaxLength"/> characters) and the
/// task-derived child labels are folded onto one line, stripped of edge punctuation and cut to one tab label.
/// </summary>
internal static class SessionTitles
{
    /// <summary>
    /// Longest display label, in UTF-16 code units: one tab label (the strip's label is 180px wide, about two dozen
    /// characters). Generated titles and task-derived child labels are cut to it for display only.
    /// </summary>
    internal const int MaxLength = 24;

    /// <summary>Punctuation a kept word sheds from either end, so a label does not start or end with a colon.</summary>
    private static readonly char[] Edges = [' ', '\t', '.', ',', ':', ';', '!', '?', '(', ')', '[', ']', '"', '\'', '`',
        '，', '。', '、', '：', '；', '！', '？', '（', '）', '「', '」', '“', '”'];

    /// <summary>Where one sentence ends: the label keeps the words on either side, never the mark itself.</summary>
    private static readonly char[] SentenceBreaks = ['，', '。', '、', '：', '；', '！', '？', '（', '）', '「', '」', '“', '”',
        ',', ';', '!', '?', '(', ')', '[', ']', '"'];

    /// <summary>Clause breaks a long generated title may end at; a colon stays inside the title ("Bug: login loop" is one clause).</summary>
    private static readonly char[] CutBreaks = ['，', '。', '、', '；', '！', '？', ',', ';', '!', '?'];

    /// <summary>The cut breaks as a cached scan set.</summary>
    private static readonly System.Buffers.SearchValues<char> BreakChars = System.Buffers.SearchValues.Create(CutBreaks);

    /// <summary>The meaningful words of the first usable line, before any tab-label cut.</summary>
    private static string? DeriveWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var line = FirstUsableLine(text);
        if (line is null)
        {
            return null;
        }

        var kept = line
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(static word => word.Split(SentenceBreaks, StringSplitOptions.RemoveEmptyEntries))
            .Where(static word => !IsReference(word))
            .Where(static word => KeepsMeaning(word))
            .Select(static word => word.Trim(Edges))
            .Where(static word => word.Length > 0);

        var joined = string.Join(' ', kept);
        return joined.Length == 0 ? null : joined;
    }

    /// <summary>Between a task-derived label and the agent kind it belongs to: the label says the task, the kind says whose.</summary>
    internal const string KindSeparator = " · ";

    /// <summary>
    /// The name a session shows: folded onto one line, edges of punctuation shed, and cut to one tab label. With a
    /// non-empty <paramref name="agentKind"/> the kind is appended after the name (a child or user-driven agent session
    /// keeps whose name it is, still within <see cref="MaxLength"/> characters: the kind's room is reserved first, the name
    /// cut to the rest). Null when there is nothing readable in it.
    /// </summary>
    public static string? Name(string? raw, string? agentKind = null)
    {
        var text = Fold(raw);
        if (text is null)
        {
            return null;
        }

        if (Fold(agentKind) is not { } kind)
        {
            return text.Length <= MaxLength ? text : Cut(text, MaxLength);
        }

        var suffix = KindSeparator + kind;
        var budget = MaxLength - suffix.Length;
        if (budget < 1)
        {
            return Cut(text + suffix, MaxLength);
        }

        return (text.Length <= budget ? text : Cut(text, budget)) + suffix;
    }

    /// <summary>Folds a raw name onto one line and sheds edge punctuation; null when there is nothing readable in it.</summary>
    private static string? Fold(string? raw)
    {
        var text = string.Join(' ', (raw ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim(Edges);
        return text.Length == 0 || !text.Any(char.IsLetterOrDigit) ? null : text;
    }

    /// <summary>The first line with a readable word in it; skips a leading fence, blank lines and a bare list marker.</summary>
    private static string? FirstUsableLine(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimStart(' ', '\t', '-', '*', '>', '#', '\r').Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.Any(char.IsLetterOrDigit))
            {
                return line;
            }
        }

        return null;
    }

    /// <summary>
    /// True for a whole word that is a location or a reference rather than part of the sentence: a URL, a path, a file name,
    /// an <c>@</c> mention or a <c>#</c> reference. Read after the sentence was cut at its punctuation, so the sentence word next
    /// to a path stays ("修复登录跳转：src/Auth/Login.cs" keeps the first half) and a URL still holds its own slashes and colons.
    /// </summary>
    private static bool IsReference(string word) =>
        word.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
        || word.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
        || word.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
        || word.Contains("://", StringComparison.Ordinal)
        || word.Contains('/') || word.Contains('\\') || word.Contains('`')
        || word.StartsWith('@') || word.StartsWith('#');

    /// <summary>False for a word with nothing readable in it ("--flag", "11-21", "14:00"), or a bare file name (App.cs).</summary>
    private static bool KeepsMeaning(string word)
    {
        // A file name: a dot with a short letter extension on the end (App.cs, main.ts). "3.5" is not one.
        var dot = word.LastIndexOf('.');
        if (dot > 0 && word.Length - dot is > 1 and <= 6 && word[(dot + 1)..].All(char.IsLetter))
        {
            return false;
        }

        return word.Any(char.IsLetter);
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

    /// <summary>
    /// The label for a model-spawned child: the first meaningful words of its task, cut to one tab label with its agent
    /// kind appended. Sub-agent sessions skip automatic title generation; their row is named from the task they were handed.
    /// </summary>
    public static string? NameFromTask(string? task, string? agentKind = null) =>
        DeriveWords(task) is { Length: > 0 } words ? Name(words, agentKind) : null;
}
