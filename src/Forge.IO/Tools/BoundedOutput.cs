using System.Globalization;
using System.Text;
using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// Caps a line-oriented tool result at the session's inline UTF-8 byte budget and line ceiling, cutting at a line boundary
/// and saying how to narrow the call. The budget is the caller's (<see cref="ToolOptions.ReadMaxBytes"/>), never a constant
/// of this class: a tool that cut at its own number returned more than the loop was willing to keep, which is how a
/// "bounded" answer ends up larger than the answer it was bounding.
/// </summary>
internal static class BoundedOutput
{
    /// <summary>
    /// Joins <paramref name="lines"/> into at most <paramref name="budget"/> UTF-8 bytes and <paramref name="maxLines"/>
    /// lines, keeping the last <paramref name="reservedTail"/> lines and inserting one fact line when the middle loses
    /// lines. Line content, newlines, the cut marker and the narrowing hint all count against the budget.
    /// </summary>
    public static string Join(
        IReadOnlyList<string> lines,
        string narrowingHint,
        int budget,
        int reservedTail,
        int maxLines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(narrowingHint);
        var all = string.Join('\n', lines);
        if (budget >= 0
            && OutputText.ByteCount(all) <= budget
            && OutputText.LineCount(all) <= maxLines)
        {
            return all;
        }

        var body = Math.Clamp(reservedTail, 0, lines.Count);
        if (maxLines <= 0)
        {
            return string.Empty;
        }

        if (body > maxLines - 1)
        {
            body = maxLines - 1;
        }

        // The marker names how many lines were shown and how many were not; its widest form reserves for the longest
        // counts this answer can print, so the chosen prefix cannot overshoot the byte budget.
        var markerMax = OutputText.ByteCount(Marker(lines.Count, Math.Min(int.MaxValue, lines.Count * 2), narrowingHint));
        var candidates = lines.Count - body;
        var bodyBytes = 0;
        for (var index = candidates; index < lines.Count; index++)
        {
            bodyBytes += OutputText.ByteCount(lines[index]) + 1;
        }

        var allowance = budget - bodyBytes - markerMax;
        var maxShown = Math.Min(candidates, maxLines - 1 - body);
        var used = 0;
        var shown = 0;
        while (shown < maxShown)
        {
            var cost = OutputText.ByteCount(lines[shown]) + 1;
            if (used + cost > allowance)
            {
                break;
            }

            used += cost;
            shown++;
        }

        var text = new StringBuilder(Math.Max(64, used + bodyBytes + markerMax));
        for (var index = 0; index < shown; index++)
        {
            text.Append(lines[index]).Append('\n');
        }

        text.Append(Marker(shown, lines.Count, narrowingHint));
        for (var index = candidates; index < lines.Count; index++)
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
    /// How many leading lines fit in <paramref name="budgetBytes"/> UTF-8 bytes and <paramref name="maxLines"/> lines, leaving
    /// <paramref name="reservedBytes"/> and <paramref name="reservedLines"/> for the facts that follow them. A list is trimmed
    /// by its bytes rather than by its entry count, because one entry here can be three times as long as another: a count
    /// that fits one tree overflows the next, and a count small enough for the long one wastes most of the budget on the short
    /// one. This is the same choice <c>grep</c>'s <c>totalBytes</c> makes.
    /// </summary>
    public static int Fit(
        IReadOnlyList<string> lines,
        int budgetBytes,
        int maxLines,
        int reservedBytes = 0,
        int reservedLines = 0)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var byteLimit = Math.Max(0, budgetBytes - Math.Max(0, reservedBytes));
        var lineLimit = Math.Max(0, maxLines - Math.Max(0, reservedLines));
        var used = 0;
        var fit = 0;
        while (fit < lines.Count && fit < lineLimit)
        {
            var cost = OutputText.ByteCount(lines[fit]) + 1;
            if (used + cost > byteLimit)
            {
                break;
            }

            used += cost;
            fit++;
        }

        return fit;
    }

    private static string Marker(int shown, int total, string narrowingHint) =>
        HarnessMarkers.FactJoin(
            "output cut after " + shown.ToString(CultureInfo.InvariantCulture) + " lines",
            (total - shown).ToString(CultureInfo.InvariantCulture) + " more not shown",
            narrowingHint);
}
