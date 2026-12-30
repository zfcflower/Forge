using System.Text;
using Forge.App.Terminal.Vt;

namespace Forge.App.Terminal;

/// <summary>
/// A match found in the terminal buffer. Lines are stored relative to the emulator's <see cref="TerminalEmulator.ScrollbackDropped"/>
/// counter at snapshot time (<c>LineBase = absolute line + dropped</c>), so later scrollback drops only subtract from the
/// counter: a match's current absolute line is <c>LineBase - dropped</c> and needs no per-drop shifting, the same trick the
/// selection anchor uses.
/// </summary>
internal readonly record struct TerminalSearchMatch(long LineBase, int StartColumn, int EndColumn)
{
    /// <summary>The line in the emulator's current index space, or negative once the line was dropped from the scrollback.</summary>
    public int AbsoluteLine(long dropped) => (int)(LineBase - dropped);
}

/// <summary>One line's plain text plus, for non-simple lines (wide/combining/non-BMP), the per-UTF-16-unit column start and span width.
/// When <see cref="StartColumns"/> is <see langword="null"/>, every UTF-16 code unit maps 1:1 to its own single-width column.
/// A <see langword="default"/> value stands for a blank row: <see cref="TerminalSearch.Find"/> skips it without touching the maps.</summary>
internal readonly struct TerminalSearchLine(string text, int[]? startColumns, int[]? widths)
{
    public string Text { get; } = text;

    public int[]? StartColumns { get; } = startColumns;

    public int[]? Widths { get; } = widths;
}

/// <summary>
/// Search over the terminal's buffer text (screen and scrollback). Pure and allocation-light: it takes an already
/// extracted <see cref="TerminalSearchLine"/> snapshot, so it never touches the emulator or the UI thread. Matching is
/// per line (terminal search is line based, not cross-line), case sensitivity follows the toggle, and wide characters map
/// back to their two-cell column range so the highlight covers exactly what the glyph covers.
/// </summary>
internal static class TerminalSearch
{
    /// <summary>
    /// Extracts one row's text and column map. Blank cells become spaces (they are part of the visual line), wide
    /// characters contribute one rune but two cell columns, and combining marks attach to the base cell.
    /// </summary>
    public static TerminalSearchLine SnapshotLine(TerminalLine line, StringBuilder? reusable = null)
    {
        ArgumentNullException.ThrowIfNull(line);
        var cells = line.Cells;
        var length = cells.Length;
        if (length == 0)
        {
            return new TerminalSearchLine(string.Empty, startColumns: null, widths: null);
        }

        // Fast path: most terminal lines are pure single-width BMP without combining marks, so column == charIndex and width == 1
        // with zero StringBuilder and zero column-map int[] allocations.
        char[]? rented = null;
        var buffer = length <= 256
            ? stackalloc char[length]
            : (rented = System.Buffers.ArrayPool<char>.Shared.Rent(length)).AsSpan(0, length);
        try
        {
            var allSimple = true;
            for (var column = 0; column < length; column++)
            {
                var cell = cells[column];
                if (cell.IsWideContinuation || line.GetCombining(column) is not null)
                {
                    allSimple = false;
                    break;
                }

                var r = cell.Rune;
                if (r == 0)
                {
                    buffer[column] = ' ';
                }
                else if (r < 0x80)
                {
                    buffer[column] = (char)r;
                }
                else if (r <= 0xFFFF && CellWidth.Of(r) == 1)
                {
                    buffer[column] = (char)r;
                }
                else
                {
                    allSimple = false;
                    break;
                }
            }

            if (allSimple)
            {
                return new TerminalSearchLine(new string(buffer), startColumns: null, widths: null);
            }
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<char>.Shared.Return(rented);
            }
        }

        // Slow path for lines containing wide characters, non-BMP runes, or combining marks.
        var text = reusable ?? new StringBuilder(length);
        text.Clear();
        text.EnsureCapacity(length);
        var startColumns = new int[length];
        var widths = new int[length];
        var count = 0;
        Span<char> utf16 = stackalloc char[2];

        void AppendChar(char character, int column, int width)
        {
            if (count == startColumns.Length)
            {
                Array.Resize(ref startColumns, startColumns.Length * 2);
                Array.Resize(ref widths, widths.Length * 2);
            }

            text.Append(character);
            startColumns[count] = column;
            widths[count] = width;
            count++;
        }

        for (var column = 0; column < length; column++)
        {
            var cell = cells[column];
            if (cell.IsWideContinuation)
            {
                continue;
            }

            if (cell.Rune == 0)
            {
                AppendChar(' ', column, 1);
                continue;
            }

            if (cell.Rune < 0x80)
            {
                AppendChar((char)cell.Rune, column, 1);
            }
            else
            {
                var written = new Rune(cell.Rune).EncodeToUtf16(utf16);
                AppendChar(utf16[0], column, CellWidth.Of(cell.Rune));
                for (var i = 1; i < written; i++)
                {
                    AppendChar(utf16[i], column, 0);
                }
            }

            var combining = line.GetCombining(column);
            if (combining is null)
            {
                continue;
            }

            foreach (var character in combining)
            {
                AppendChar(character, column, 0);
            }
        }

        return new TerminalSearchLine(
            text.ToString(),
            count == startColumns.Length ? startColumns : startColumns[..count],
            count == widths.Length ? widths : widths[..count]);
    }

    /// <summary>Finds every per-line match of <paramref name="query"/> across <paramref name="lines"/>.</summary>
    public static List<TerminalSearchMatch> Find(
        IReadOnlyList<TerminalSearchLine> lines,
        string query,
        bool caseSensitive,
        long baseDropped)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(query);
        if (query.Length == 0 || lines.Count == 0)
        {
            return [];
        }

        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var querySpan = query.AsSpan();
        var matches = new List<TerminalSearchMatch>();

        if (lines is TerminalSearchLine[] array)
        {
            FindCore(array, querySpan, comparison, baseDropped, matches);
        }
        else if (lines is List<TerminalSearchLine> list)
        {
            FindCore(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list), querySpan, comparison, baseDropped, matches);
        }
        else
        {
            for (var line = 0; line < lines.Count; line++)
            {
                ScanLine(lines[line], line, querySpan, comparison, baseDropped, matches);
            }
        }

        return matches;
    }

    private static void FindCore(
        ReadOnlySpan<TerminalSearchLine> lines,
        ReadOnlySpan<char> query,
        StringComparison comparison,
        long baseDropped,
        List<TerminalSearchMatch> matches)
    {
        for (var line = 0; line < lines.Length; line++)
        {
            ScanLine(lines[line], line, query, comparison, baseDropped, matches);
        }
    }

    private static void ScanLine(
        in TerminalSearchLine snapshot,
        int line,
        ReadOnlySpan<char> query,
        StringComparison comparison,
        long baseDropped,
        List<TerminalSearchMatch> matches)
    {
        var text = snapshot.Text;

        // A default line is a blank row: the caller skips blank rows on purpose, so there is nothing to scan.
        if (text is not { Length: > 0 } || text.Length < query.Length)
        {
            return;
        }

        var span = text.AsSpan();
        var searchFrom = 0;
        var maxStart = span.Length - query.Length;
        var startColumns = snapshot.StartColumns;
        var widths = snapshot.Widths;
        var lineBase = line + baseDropped;

        while (searchFrom <= maxStart)
        {
            var relative = span[searchFrom..].IndexOf(query, comparison);
            if (relative < 0)
            {
                break;
            }

            var found = searchFrom + relative;
            var last = found + query.Length - 1;
            if (startColumns is not null && widths is not null)
            {
                matches.Add(new TerminalSearchMatch(
                    lineBase,
                    startColumns[found],
                    startColumns[last] + Math.Max(0, widths[last] - 1)));
            }
            else
            {
                matches.Add(new TerminalSearchMatch(lineBase, found, last));
            }

            searchFrom = found + query.Length;
        }
    }
}
