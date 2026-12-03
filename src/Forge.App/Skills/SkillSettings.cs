namespace Forge.App.Skills;

/// <summary>
/// The skill table preference (<c>skillSets</c>) and its one reading: which skills each collection may see, plus how the added
/// folders are stored. A collection is either a root conversation type (<see cref="RegularSet"/>, <see cref="MainSet"/>) or an
/// agent kind's name.
/// <para>A table entry is <c>key|name,name</c>. An absent entry means the collection's default: a root sees every enabled
/// skill, an agent kind gets <see cref="AgentSkillPlan.Default"/>. An entry with no values is the explicit "nothing" and is
/// kept, because that is a choice the chips can produce.</para>
/// </summary>
internal static class SkillSettings
{
    /// <summary>The collection key of a regular (not main-agent) root session.</summary>
    public const string RegularSet = "regular";

    /// <summary>The collection key of a root session that runs a main agent kind.</summary>
    public const string MainSet = "main";

    private const char TableSeparator = '|';

    /// <summary>
    /// The skill names one collection lists, or null when the table has no entry for it (that collection's default then
    /// applies). The list may be empty, which is the explicit "this collection gets nothing".
    /// </summary>
    public static IReadOnlyList<string>? SetEntries(IReadOnlyList<string>? entries, string? key)
    {
        if (key is not { Length: > 0 })
        {
            return null;
        }

        foreach (var entry in entries ?? [])
        {
            var separator = entry.IndexOf(TableSeparator, StringComparison.Ordinal);
            if (separator <= 0 || !string.Equals(Unescape(entry[..separator].Trim()), key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return Split(entry[(separator + 1)..]);
        }

        return null;
    }

    /// <summary>
    /// Whether a table entry's key half names <paramref name="key"/>; the writers that drop a row read it, so a name holding a
    /// separator is matched the same way the readers match it.
    /// </summary>
    public static bool HasKey(string entry, string key)
    {
        var separator = entry.IndexOf(TableSeparator, StringComparison.Ordinal);
        return string.Equals(Unescape(separator < 0 ? entry : entry[..separator]).Trim(), key, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One table entry, from a key and its values; the empty value list is kept (it is a real "none"). The key and every value
    /// are escaped, so a skill whose front matter names it <c>a|b,c</c> still round-trips instead of being split into a key and
    /// values it never meant.
    /// </summary>
    public static string Entry(string key, IEnumerable<string> values) =>
        Escape(key) + TableSeparator + string.Join(',', values.Select(Escape));

    /// <summary>
    /// Normalizes <c>skillSets</c>: one entry per collection (last wins), sorted by key, its skill names sorted and
    /// deduplicated. An empty list stays: it is how a user says a collection gets no skills.
    /// </summary>
    public static string[] NormalizeSets(IEnumerable<string>? entries)
    {
        var table = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, values) in Parse(entries))
        {
            table[key] = new SortedSet<string>(values, StringComparer.Ordinal);
        }

        return [.. table.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => Escape(pair.Key) + TableSeparator + string.Join(',', pair.Value.Select(Escape)))];
    }

    /// <summary>
    /// Normalizes <c>skillImports</c>: trimmed, blanks dropped, duplicates (case-insensitive, so one folder is never added
    /// twice) removed, sorted. The path form itself is stored by <see cref="SkillSources.StorePath"/>.
    /// </summary>
    public static string[] NormalizeImports(IEnumerable<string>? entries) =>
        entries is null
            ? []
            : [.. entries.Select(static entry => entry?.Trim() ?? string.Empty)
                .Where(static entry => entry.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The escaped values of an entry half, split on the commas the table owns.</summary>
    private static string[] Split(string values) =>
        [.. values.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static value => Unescape(value))];

    /// <summary>
    /// Why the table escapes at all: a skill or kind name is free text (front matter, a template file name), so it may
    /// contain the two characters the table uses. Percent-escapes keep the encoding round-trippable; safe names are unchanged.
    /// </summary>
    private static string Escape(string text) =>
        text.Replace("%", "%25", StringComparison.Ordinal)
            .Replace("|", "%7C", StringComparison.Ordinal)
            .Replace(",", "%2C", StringComparison.Ordinal);

    /// <summary>The inverse of <see cref="Escape"/>: the two separators first, the escape character last.</summary>
    private static string Unescape(string text) =>
        text.Replace("%2C", ",", StringComparison.Ordinal)
            .Replace("%7C", "|", StringComparison.Ordinal)
            .Replace("%25", "%", StringComparison.Ordinal);

    /// <summary>Every legal entry of the table as (key, values); a line without a separator or with no key is skipped.</summary>
    private static List<(string Key, string[] Values)> Parse(IEnumerable<string>? entries)
    {
        var parsed = new List<(string Key, string[] Values)>();
        foreach (var entry in entries ?? [])
        {
            var text = entry?.Trim() ?? string.Empty;
            var separator = text.IndexOf(TableSeparator, StringComparison.Ordinal);
            var key = Unescape(separator < 0 ? text : text[..separator]).Trim();
            if (key.Length == 0)
            {
                continue;
            }

            parsed.Add((key, separator < 0 ? [] : Split(text[(separator + 1)..])));
        }

        return parsed;
    }
}
