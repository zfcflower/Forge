using System.Text;

namespace Forge.App.Agents;

/// <summary>
/// The title a session shows before anyone has named it. It keeps only what the first user message says about the task, and
/// nothing else: no code, no URLs, no paths, no mention references - those carry credentials, absolute locations and other
/// things that do not belong in a tab label, or in the notification and approval cards that repeat it.
/// </summary>
internal static class SessionTitles
{
    /// <summary>
    /// Longest name, in characters: one tab label (the strip's label is 180px wide, about two dozen characters), and the budget
    /// both the derived placeholder and the model's own name are cut to.
    /// </summary>
    internal const int MaxLength = 24;

    /// <summary>Punctuation a kept word sheds from either end, so a label does not start or end with a colon.</summary>
    private static readonly char[] Edges = [' ', '\t', '.', ',', ':', ';', '!', '?', '(', ')', '[', ']', '"', '\'', '`',
        '，', '。', '、', '：', '；', '！', '？', '（', '）', '「', '」', '“', '”'];

    /// <summary>Where one sentence ends: the label keeps the words on either side, never the mark itself.</summary>
    private static readonly char[] SentenceBreaks = ['，', '。', '、', '：', '；', '！', '？', '（', '）', '「', '」', '“', '”',
        ',', ';', '!', '?', '(', ')', '[', ']', '"'];

    /// <summary>The breaks as a cached scan set. Declared after <see cref="SentenceBreaks"/> because field initializers
    /// run in textual order; <see cref="SentenceBreaks"/> also stays a char[] because Split needs one.</summary>
    private static readonly System.Buffers.SearchValues<char> BreakChars = System.Buffers.SearchValues.Create(SentenceBreaks);

    /// <summary>
    /// The derived title for <paramref name="text"/>, or null when it says nothing usable (empty, only an attachment mention,
    /// only code). Pure and cheap: it runs on the turn's own path before the first request.
    /// </summary>
    public static string? Derive(string? text) =>
        DeriveWords(text) is { Length: > 0 } words ? Name(words) : null;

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

    /// <summary>Between a name the model wrote and the agent kind it belongs to: the name says the task, the kind says whose.</summary>
    internal const string KindSeparator = " · ";

    /// <summary>
    /// The name a session shows for a line of text - the model's <c>set_title</c> argument, or the phrase derived from the
    /// first message: folded onto one line, edges of punctuation shed, and cut to one tab label. With a non-empty
    /// <paramref name="agentKind"/> the kind is appended after the name (a child or user-driven agent session keeps whose
    /// name it is, still within <see cref="MaxLength"/> characters: the kind's room is reserved first, the name cut to the
    /// rest). Null when there is nothing readable in it.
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
    /// Cuts a long name to a label budget (at most <paramref name="maxLength"/> characters): at the first clause end it can
    /// keep (a name that arrives as a sentence keeps the part that says what the task is - "修复登录跳转：src/… 里写错了" →
    /// "修复登录跳转"), else at a word boundary, else hard, so the label never overflows its row. Callers pass a title
    /// longer than the budget.
    /// </summary>
    private static string Cut(string title, int maxLength)
    {
        var clause = title.AsSpan().IndexOfAny(BreakChars);
        if (clause is > 1 && clause <= maxLength)
        {
            return title[..clause].TrimEnd(Edges);
        }

        var cut = title[..(maxLength + 1)];
        var boundary = cut.LastIndexOf(' ');
        var result = (boundary > 0 ? cut[..boundary] : title[..maxLength]).TrimEnd(Edges);
        return result.Length == 0 ? title[..maxLength].TrimEnd(Edges) : result;
    }

    /// <summary>
    /// The derived fallback label for a model-spawned child: the first meaningful words of its task, cut to one tab label
    /// with its agent kind appended. Sub-agents never call <c>set_title</c>; their row is named from the task they were
    /// handed, exactly as a root session derives its placeholder from the first user message.
    /// </summary>
    public static string? NameFromTask(string? task, string? agentKind = null) =>
        DeriveWords(task) is { Length: > 0 } words ? Name(words, agentKind) : null;

    /// <summary>
    /// The line a still-unnamed session appends to its requests as a dynamic suffix: the model cannot see whether the session
    /// already has a name, so it is told once per session, and the line disappears on its own once a name is written. It is
    /// the only place the naming guidance lives (how many words, what they should say): <c>SetTitleTool</c>'s definition is
    /// neutral, so a session that already has a name is never asked to rename itself.
    /// </summary>
    public static string Nudge(string? currentTitle) =>
        "Session title: this chat is still unnamed"
        + (string.IsNullOrWhiteSpace(currentTitle)
            ? string.Empty
            : $" (placeholder: \"{currentTitle}\")")
        + ". Call `set_title` once with a 3-6 word name in the user's language describing the outcome (the task's result, not a greeting); do not call it again once set or kept.";
}
