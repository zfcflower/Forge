namespace Forge.Workspace;

/// <summary>One ATX heading of a spec body (level 2 or deeper) and the lines its section spans, the heading line included.</summary>
internal sealed record SpecSection(int Level, string Title, int StartLine, int LineCount);

/// <summary>
/// The section structure of a spec body: its <c>##</c> and deeper headings, outside fenced code blocks. A section runs from
/// its heading to the next heading of the same or a higher level, so it includes its own subsections.
/// </summary>
internal static class SpecSections
{
    /// <summary>
    /// The body's lines outside fenced code blocks, each with its 0-based line index: a fence opens on a line starting
    /// with <c>```</c> or <c>~~~</c> and closes on the next line starting with the same marker.
    /// </summary>
    public static IEnumerable<(int Line, string Text)> ProseLines(IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var fence = (string?)null;
        for (var index = 0; index < lines.Count; index++)
        {
            var trimmed = lines[index].TrimStart();
            if (fence is not null)
            {
                if (trimmed.StartsWith(fence, StringComparison.Ordinal))
                {
                    fence = null;
                }

                continue;
            }

            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                fence = trimmed[..3];
                continue;
            }

            yield return (index, lines[index]);
        }
    }

    public static IReadOnlyList<SpecSection> Outline(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var lines = TextLines.Split(body).ToArray();
        var headings = new List<(int Level, string Title, int Line)>();
        foreach (var (index, text) in ProseLines(lines))
        {
            var trimmed = text.TrimStart();
            var level = trimmed.Length - trimmed.TrimStart('#').Length;
            if (level >= 2 && level <= 6 && trimmed.Length > level && trimmed[level] == ' ')
            {
                headings.Add((level, trimmed[level..].Trim().TrimEnd('#').TrimEnd(), index));
            }
        }

        var sections = new SpecSection[headings.Count];
        for (var at = 0; at < headings.Count; at++)
        {
            var end = lines.Length;
            for (var next = at + 1; next < headings.Count; next++)
            {
                if (headings[next].Level <= headings[at].Level)
                {
                    end = headings[next].Line;
                    break;
                }
            }

            sections[at] = new SpecSection(headings[at].Level, headings[at].Title, headings[at].Line, end - headings[at].Line);
        }

        return sections;
    }

    /// <summary>
    /// The text of the first section titled <paramref name="title"/> (case-insensitive; leading <c>#</c> marks are ignored),
    /// heading line included, or null when there is none.
    /// </summary>
    public static string? Read(string body, string title)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var wanted = title.Trim().TrimStart('#').Trim();
        var section = Outline(body).FirstOrDefault(section => string.Equals(section.Title, wanted, StringComparison.OrdinalIgnoreCase));
        return section is null
            ? null
            : string.Join('\n', TextLines.Split(body).Skip(section.StartLine).Take(section.LineCount)).TrimEnd();
    }
}
