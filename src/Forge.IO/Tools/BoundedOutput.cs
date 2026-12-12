using System.Text;
using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// Caps a line-oriented tool result at the session's inline budget, cutting at a line boundary and saying how to narrow the
/// call. The budget is the caller's (<see cref="ToolOptions.ReadMaxChars"/>), never a constant of this class: a tool that cut
/// at its own number returned more than the loop was willing to keep, which is how a "bounded" answer ends up larger than
/// the answer it was bounding.
/// </summary>
internal static class BoundedOutput
{
    /// <summary>The narrowest budget worth honoring: below it the cut marker and the hint alone would not fit.</summary>
    private const int MinimumChars = 1_000;

    public static string Join(IReadOnlyList<string> lines, string narrowingHint, int budget, int reservedTail = 0)
    {
        // The budget covers the cut marker and the hint that follow the lines: a listing of exactly the budget plus its own
        // tail line was a "bounded" answer larger than the bound. The last lines are the tool's own explanation (which capped
        // budget lost what) and they survive the cut - losing them is worse than showing fewer hits.
        var limit = Math.Max(MinimumChars, budget - narrowingHint.Length - 100);
        var body = Math.Clamp(reservedTail, 0, lines.Count);
        var total = 0;
        var shown = 0;
        while (shown < lines.Count - body && total + lines[shown].Length + 1 <= limit)
        {
            total += lines[shown].Length + 1;
            shown++;
        }

        if (shown == lines.Count - body)
        {
            return string.Join('\n', lines);
        }

        var text = new StringBuilder(total + 200);
        for (var index = 0; index < shown; index++)
        {
            text.Append(lines[index]).Append('\n');
        }

        text.Append(HarnessMarkers.FactJoin(
            "output cut after " + shown.ToString(System.Globalization.CultureInfo.InvariantCulture) + " lines",
            (lines.Count - shown).ToString(System.Globalization.CultureInfo.InvariantCulture) + " more not shown",
            narrowingHint));
        for (var index = lines.Count - body; index < lines.Count; index++)
        {
            text.Append('\n').Append(lines[index]);
        }

        return text.ToString();
    }

    /// <summary>
    /// One line cut to <paramref name="maxRunes"/> code points, in the unit a continuation column counts in: a UTF-16 index
    /// would point the continuation at the wrong place on any line holding an emoji or a character outside the basic plane, and
    /// would cut a surrogate pair in half. Null when the line fits. This is the one place that knows how a line is cut, so
    /// every line-oriented tool that has to name where the rest of a line lives cuts the same way.
    /// </summary>
    /// <param name="Prefix">The characters kept, always ending on a whole code point.</param>
    /// <param name="PrefixRunes">How many code points the prefix holds - the column to continue from.</param>
    /// <param name="OmittedRunes">How many code points the marker says were left out.</param>
    public static (string Prefix, int PrefixRunes, int OmittedRunes)? CutLine(string text, int maxRunes)
    {
        ArgumentNullException.ThrowIfNull(text);
        // UTF-16 units are never fewer than code points, so a short-enough string is short enough in either unit: the scan
        // below only runs for the rare long line instead of once per match of every answer.
        if (text.Length <= maxRunes)
        {
            return null;
        }

        var total = 0;
        var cutAt = -1;
        for (var index = 0; index < text.Length;)
        {
            index += index + 1 < text.Length && char.IsSurrogatePair(text[index], text[index + 1]) ? 2 : 1;
            total++;
            if (total == maxRunes)
            {
                cutAt = index;
            }
        }

        return total <= maxRunes ? null : (text[..cutAt], maxRunes, total - maxRunes);
    }

    /// <summary>
    /// How many leading lines fit in <paramref name="budget"/> characters, leaving <paramref name="reservedTail"/> characters
    /// for the note that follows them. A list is trimmed by its characters rather than by its entry count, because one entry
    /// here can be three times as long as another: a count that fits one tree overflows the next, and a count small enough for
    /// the long one wastes most of the budget on the short one. This is the same choice <c>grep</c>'s <c>totalChars</c> makes.
    /// </summary>
    public static int Fit(IReadOnlyList<string> lines, int budget, int reservedTail = 0)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var limit = Math.Max(0, budget - Math.Max(0, reservedTail));
        var used = 0;
        var fit = 0;
        while (fit < lines.Count && used + lines[fit].Length + 1 <= limit)
        {
            used += lines[fit].Length + 1;
            fit++;
        }

        return fit;
    }
}