using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// Reads a bounded window of a text file and returns the file's own text: no line numbers, and no tool-written file-info line
/// before it. The model sees what is on disk, so a result copied back into <c>write</c> cannot carry a gutter into the
/// source — the one way <c>N→text</c> rendering had of corrupting a file.
/// <para>
/// Paging stays line-based: <c>offset</c> is the 1-based first line, <c>limit</c> how many lines. The answer stops at the
/// configured inline UTF-8 byte budget (<see cref="ToolOptions.ReadMaxBytes"/>) and the line ceiling and ends with a pointer
/// to the next line, so "the file has more" and "the answer was cut" never read the same. A single line longer than the whole
/// budget is returned as its prefix and the pointer names the cut column — continuing with <c>offset=N+1</c> keeps the model
/// from believing the line ended there.
/// </para>
/// </summary>
public sealed class ReadTool : ToolBase
{
    /// <summary>The largest raw byte window one read asks the reader for.</summary>
    private const int MaxWindowBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Room the answer keeps for its own continuation pointer (the same device <c>session_read</c> uses): a page that fills the
    /// budget exactly would be pushed over it by the one line that says how to continue, and the loop would spill a result that
    /// had already paged itself. A longer or escaped display path expands the reserve to the pointer's own byte cost.
    /// </summary>
    private const int PointerReserve = 256;

    private const int MinWindowBytes = 4 * 1024;

    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"File to read (workspace-relative or absolute)."},"offset":{"type":"integer","description":"1-based start line (default 1).","minimum":1},"limit":{"type":"integer","description":"Max lines (default 2000, max 2000).","minimum":1},"column":{"type":"integer","description":"0-based code-point offset to continue a cut line (default 0).","minimum":0}},"required":["path"],"additionalProperties":false}""";

    private const string Description =
        "Read a text file verbatim (no line numbers or header, safe to pass back to `write`). `path` may be workspace-relative or absolute, including saved full-output files outside the workspace. "
        + "Page large files with 1-based `offset` and `limit`; stops at inline budget with `[--- ... ---]` `next: read {\"path\":…,\"offset\":N}` and `line N truncated at col K` (continue with 0-based code-point `column`).";

    private readonly Func<ToolOptions> options;

    public ReadTool()
        : this(static () => ToolOptions.Default)
    {
    }

    public ReadTool(Func<ToolOptions> options)
        : base("read", Description, Schema, ToolSideEffect.ReadOnly)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
    }

    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        var requested = ToolJson.RequiredString(arguments, "path");
        var current = options();
        var active = context.Budget is { Spills: true } loopBudget ? loopBudget : (OutputBudget?)null;
        var answerBytes = active?.InlineBytes
            ?? Math.Clamp(current.ReadMaxBytes, ToolOptions.MinReadMaxBytes, ToolOptions.MaxReadMaxBytes);
        var maxLines = Math.Max(1, active?.MaxLines ?? OutputBudget.DefaultMaxLines);
        var firstLine = ToolJson.OptionalInt(arguments, "offset", ToolOptions.DefaultReadLineOffset, 1, int.MaxValue);
        // A count above the ceiling asks for more than one answer can carry, so it is clamped and the pointer that closes the
        // answer repeats the value that ran; a count below 1 is a malformed call and stays an argument error. The two kinds of
        // bound are not the same question (see ToolNumber).
        var defaultLines = Math.Clamp(current.ReadMaxLines, 1, maxLines);
        var lines = ToolNumber.Capped(
            "limit",
            ToolJson.OptionalInt(arguments, "limit", defaultLines, 1, int.MaxValue),
            maxLines);
        // A column only exists to finish a line the previous answer cut; a negative one addresses nothing.
        var column = ToolJson.OptionalInt(arguments, "column", 0, 0, int.MaxValue);
        // The answer budget covers the continuation pointer and its two newlines too: a page of exactly the budget plus its
        // own "next:" line was a result the loop then spilled, so the one tool that is supposed to page itself came back
        // as a preview of itself.
        var budget = Math.Max(1, answerBytes);

        var root = Root(context);
        var path = WorkspacePath.ResolveReadable(root, requested);
        var display = FileOps.Display(root, path);
        if (Directory.Exists(path))
        {
            return new ToolResult($"{Definition.Name}: '{display}' is a directory; use `ls` to list it.", IsError: true);
        }

        var state = Stat(context, path);
        if (state is null && !File.Exists(path))
        {
            return new ToolResult($"{Definition.Name}: '{display}' does not exist.", IsError: true);
        }

        try
        {
            var bodyBytes = Math.Max(1, budget - PointerBytes(display, lines.Note));
            var window = await TextFileReader
                .ReadWindowAsync(path, firstLine, lines.Value, WindowBytes(budget), ct)
                .ConfigureAwait(false);
            var page = Format(
                window,
                firstLine,
                bodyBytes,
                maxLines,
                display,
                lines.Note,
                column,
                out var shown,
                out var cutLine,
                out var cutColumn);
            // The ledger's coverage is what this answer delivered, not what the reader scanned: the answer stops at its
            // byte budget, while the reader's window can hold more bytes than the page prints, so a file that fits the
            // window is still a file the model has not seen. Two shapes deliver less than a whole line and neither counts:
            // the line the answer cut inside itself, and the line a `column` read enters in the middle - unless that column
            // is the one the previous answer's pointer named, because then the model holds the prefix and this call the rest
            // of it. A window that delivered no line certifies nothing about a file that has lines (an offset past its end).
            var continued = column > 0
                && context.FileVersions is { } known
                && known.TryGet(path, out var seen)
                && seen.CutLine == firstLine
                && seen.CutColumn == column;
            var from = column > 0 && !continued ? firstLine + 1 : firstLine;
            var covered = firstLine + shown - 1 - (cutLine > 0 ? 1 : 0);
            var reachedEnd = !window.Truncated
                && shown == window.Lines.Length
                && cutLine == 0
                && (covered >= from || state is { Length: 0 });
            Record(context, path, state, from, covered, reachedEnd, window.ContentHash, cutLine, cutColumn);
            return new ToolResult(page) { SelfBounded = true };
        }
        catch (NotTextFileException exception)
        {
            return new ToolResult(
                $"{Definition.Name}: '{display}' looks binary or is not text in UTF-8, UTF-16, GBK or Windows-1252 "
                + $"({exception.ByteLength} bytes).",
                IsError: true);
        }
    }

    /// <summary>
    /// The file's text for the window, cut at <paramref name="maxBytes"/> UTF-8 bytes and <paramref name="maxLines"/> lines,
    /// plus the one bracketed pointer that says where to continue. Nothing else is added: the source is what the model copies,
    /// edits and reasons about.
    /// </summary>
    /// <param name="shown">The lines the answer actually carries, which is the coverage this call can claim.</param>
    /// <param name="cutLine">The line the answer cut inside itself, 0 when it cut none: that line is not coverage either.</param>
    /// <param name="cutColumn">The column the pointer names for <paramref name="cutLine"/>, 0 when nothing was cut.</param>
    private static string Format(
        in TextFileWindow window,
        int firstLine,
        int maxBytes,
        int maxLines,
        string display,
        string? capNote,
        int column,
        out int shown,
        out int cutLine,
        out int cutColumn)
    {
        shown = 0;
        cutLine = 0;
        cutColumn = 0;
        var lines = window.Lines;
        if (column > 0 && lines.Length > 0)
        {
            // Starting inside a line: the window's first line is sliced by code points, so the model continues exactly where
            // the previous cut pointer said instead of the tool's own idea of the line.
            lines = [.. lines];
            lines[0] = SliceRunes(lines[0], column);
        }

        if (lines.Length == 0)
        {
            return firstLine > 1
                ? HarnessMarkers.Fact($"the file ends before line {firstLine.ToString(CultureInfo.InvariantCulture)}")
                : string.Empty;
        }

        // A page with a pointer spends a blank separator and the fact line itself, so the answer never ends two lines over
        // the ceiling the loop enforces.
        const int PointerLines = 2;
        var contentLimit = window.Truncated ? Math.Max(0, maxLines - PointerLines) : lines.Length;
        var text = new StringBuilder(Math.Min(maxBytes, 64 * 1024));
        Fill(lines, maxBytes, contentLimit, firstLine, column, text, ref shown, ref cutLine, ref cutColumn);
        var more = shown < lines.Length || window.Truncated;
        if (more && cutLine == 0 && shown > maxLines - PointerLines)
        {
            // The byte budget held more whole lines than the ceiling allows once the pointer is counted: fill again from the
            // same window under the smaller count so the pointer states the next line not yet delivered.
            text.Clear();
            contentLimit = Math.Max(0, maxLines - PointerLines);
            Fill(lines, maxBytes, contentLimit, firstLine, column, text, ref shown, ref cutLine, ref cutColumn);
            more = shown < lines.Length || window.Truncated;
        }

        // The cap rides the pointer and never gains a line of its own: this answer is the file's own text, so nothing else may
        // be added to it. A capped limit the file never reached cut nothing, and then there is nothing to say.
        if (cutLine > 0)
        {
            text.Append('\n').Append('\n').Append(HarnessMarkers.FactJoin(
                Cap(capNote),
                Continuation.Next("read", Continuation.Arguments(
                    Continuation.Json("path", display),
                    Continuation.Json("offset", firstLine),
                    Continuation.Json("column", cutColumn))),
                "line " + cutLine.ToString(CultureInfo.InvariantCulture)
                    + " truncated at col " + cutColumn.ToString(CultureInfo.InvariantCulture)));
        }
        else if (more)
        {
            text.Append('\n').Append('\n').Append(HarnessMarkers.FactJoin(
                Cap(capNote),
                Continuation.Next("read", Continuation.Arguments(
                    Continuation.Json("path", display),
                    Continuation.Json("offset", (long)firstLine + shown)))));
        }

        return text.ToString();
    }

    /// <summary>Fills <paramref name="text"/> with the leading lines that fit the byte and line limits.</summary>
    private static void Fill(
        string[] lines,
        int maxBytes,
        int maxLines,
        int firstLine,
        int column,
        StringBuilder text,
        ref int shown,
        ref int cutLine,
        ref int cutColumn)
    {
        shown = 0;
        cutLine = 0;
        cutColumn = 0;
        var used = 0;
        for (var index = 0; index < lines.Length && shown < maxLines; index++)
        {
            var line = lines[index];
            var separator = shown == 0 ? 0 : 1;
            var room = maxBytes - used - separator;
            if (room < 0)
            {
                break;
            }

            var bytes = OutputText.ByteCount(line);
            if (bytes <= room)
            {
                if (separator == 1)
                {
                    text.Append('\n');
                }

                text.Append(line);
                used += separator + bytes;
                shown++;
                continue;
            }

            if (shown == 0)
            {
                // A line longer than the whole budget: return its UTF-8 prefix so the call makes progress, on a whole code
                // point so no surrogate pair or UTF-8 sequence is split, and name the code-point column that continues it.
                var prefixLength = OutputText.PrefixWithinBytes(line, room, out var prefixBytes);
                if (prefixLength > 0)
                {
                    text.Append(line.AsSpan(0, prefixLength));
                    used += prefixBytes;
                    shown = 1;
                    cutLine = firstLine;
                    cutColumn = (int)Math.Min(int.MaxValue, (long)column + CountRunes(line.AsSpan(0, prefixLength)));
                }
            }

            break;
        }
    }

    private static int CountRunes(ReadOnlySpan<char> text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    /// <summary>The text after <paramref name="column"/> code points of <paramref name="line"/>; never half a surrogate pair.</summary>
    private static string SliceRunes(string line, int column)
    {
        var index = 0;
        var skipped = 0;
        while (index < line.Length && skipped < column)
        {
            index += char.IsHighSurrogate(line[index]) && index + 1 < line.Length ? 2 : 1;
            skipped++;
        }

        return skipped < column ? string.Empty : line[index..];
    }

    /// <summary>The cap that applied, ready to be one part of the answer's fact line; empty when nothing was capped.</summary>
    private static string Cap(string? capNote) => capNote ?? string.Empty;

    /// <summary>
    /// The UTF-8 bytes to keep for the closing pointer, including its two leading newlines: at least
    /// <see cref="PointerReserve"/> bytes, or the exact worst-case pointer for this display path and cap note when a long or
    /// escaped path needs more, so the answer and its pointer together never pass the configured byte budget.
    /// </summary>
    private static int PointerBytes(string display, string? capNote)
    {
        var pointer = HarnessMarkers.FactJoin(
            Cap(capNote),
            Continuation.Next("read", Continuation.Arguments(
                Continuation.Json("path", display),
                Continuation.Json("offset", int.MaxValue),
                Continuation.Json("column", int.MaxValue))),
            "line " + int.MaxValue.ToString(CultureInfo.InvariantCulture)
                + " truncated at col " + int.MaxValue.ToString(CultureInfo.InvariantCulture));
        return Math.Max(PointerReserve, 2 + OutputText.ByteCount(pointer));
    }

    /// <summary>
    /// The raw byte window the reader scans: at most two raw bytes per delivered UTF-8 byte (UTF-16 ASCII is the densest
    /// supported encoding), plus a probe margin so the window can fill the answer's body and still tell whether more
    /// lines or columns follow. That replaces the old four-bytes-per-character guard at half the memory.
    /// </summary>
    private static int WindowBytes(int maxBytes)
    {
        var wanted = (long)maxBytes * 2 + 512;
        return (int)Math.Min(MaxWindowBytes, Math.Max(MinWindowBytes, wanted));
    }

    /// <summary>
    /// Stat the file before reading it, and after the window comes back record which lines it covered: a later whole-file
    /// write needs the agent to have read all of them, not just to have touched the path. A change during the read leaves the
    /// older identity behind, so the write is refused instead of replacing whatever arrived in between.
    /// </summary>
    private static FileVersion? Stat(ToolContext context, string path)
    {
        if (context.FileVersions is null)
        {
            return null;
        }

        return FileVersionCheck.Stat(path);
    }

    private static void Record(
        ToolContext context,
        string path,
        FileVersion? version,
        int first,
        int last,
        bool reachedEnd,
        ulong contentHash,
        int cutLine,
        int cutColumn)
    {
        if (context.FileVersions is not { } ledger)
        {
            return;
        }

        // A window that stopped short hashes only the bytes it went through, so it must not replace a whole-file hash with a
        // partial one: an unchanged identity carries the known hash forward, and only a real whole-file read (or a file that
        // changed) replaces it.
        var state = version ?? new FileVersion(0, 0);
        if (contentHash == 0
            && ledger.TryGet(path, out var seen)
            && seen.SameFileAs(state))
        {
            contentHash = seen.ContentHash;
        }

        // The cut marker rides the record: it is how the next call knows whether a read starting inside a line is the
        // continuation this answer handed out, and every read replaces the record, so it lives exactly one call.
        ledger.RecordRead(
            path,
            state with { ContentHash = contentHash, CutLine = cutLine, CutColumn = cutColumn },
            first,
            last,
            reachedEnd);
    }
}