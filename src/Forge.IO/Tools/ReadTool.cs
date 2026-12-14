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
/// configured inline limit (<see cref="ToolOptions.ReadMaxChars"/>) and ends with a pointer to the next line, so "the file
/// has more" and "the answer was cut" never read the same. A single line longer than the whole budget is returned as its
/// prefix and the pointer names the cut column — continuing with <c>offset=N+1</c> keeps the model from believing the line
/// ended there.
/// </para>
/// </summary>
public sealed class ReadTool : ToolBase
{
    /// <summary>The largest byte window one read asks the reader for: four bytes per character plus the probe.</summary>
    private const int MaxWindowBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Room the answer keeps for its own continuation pointer (the same device <c>read_session</c> uses): a page that fills the
    /// budget exactly would be pushed over it by the one line that says how to continue, and the loop would spill a result that
    /// had already paged itself.
    /// </summary>
    private const int PointerReserve = 256;

    private const int MinWindowBytes = 4 * 1024;

    /// <summary>UTF-8's worst case, so a byte guard never cuts a character the configured limit would have returned.</summary>
    private const int BytesPerChar = 4;

    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"File to read: workspace-relative, absolute, or `~/…` for your home directory."},"offset":{"type":"integer","description":"First line to return, 1-based; default 1.","minimum":1},"limit":{"type":"integer","description":"How many lines; default 2000, at most 20000 (a larger value is capped, and the answer says so).","minimum":1},"column":{"type":"integer","description":"Character (code point) inside the first returned line to start at, 0-based; only needed to continue inside a line the answer reported as cut (a minified file). Default 0.","minimum":0}},"required":["path"],"additionalProperties":false}""";

    private const string Description =
        "Read a text file (workspace-relative, absolute, or `~/…`) and return its own text, with no line numbers and no "
        + "tool-written file-info line, so the content is what a later write would store. Use `offset` (1-based line) and "
        + "`limit` to page through a large file; the answer stops at the configured inline limit and ends with one "
        + "`[--- ... ---]` line naming `next: read {\"path\":…,\"offset\":N}`, and `line N truncated at col K` when a line itself was cut (pass `column`, 0-based code-point offset, to continue that line).";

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
        var firstLine = ToolJson.OptionalInt(arguments, "offset", ToolOptions.DefaultReadLineOffset, 1, int.MaxValue);
        // A count above the ceiling asks for more than one answer can carry, so it is clamped and the pointer that closes the
        // answer repeats the value that ran; a count below 1 is a malformed call and stays an argument error. The two kinds of
        // bound are not the same question (see ToolNumber).
        var lines = ToolNumber.Capped(
            "limit",
            ToolJson.OptionalInt(
                arguments,
                "limit",
                Math.Clamp(current.ReadMaxLines, 1, ToolOptions.MaxReadMaxLines),
                1,
                int.MaxValue),
            ToolOptions.MaxReadMaxLines);
        // A column only exists to finish a line the previous answer cut; a negative one addresses nothing.
        var column = ToolJson.OptionalInt(arguments, "column", 0, 0, int.MaxValue);
        // The answer budget covers the continuation pointer too: a page of exactly the budget plus its own "next:" line was
        // a result the loop then spilled, so the one tool that is supposed to page itself came back as an artifact.
        var maxChars = Math.Max(1, Math.Clamp(current.ReadMaxChars, ToolOptions.MinReadMaxChars, ToolOptions.MaxReadMaxChars) - PointerReserve);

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
            var window = await TextFileReader
                .ReadWindowAsync(path, firstLine, lines.Value, WindowBytes(maxChars), ct)
                .ConfigureAwait(false);
            var page = Format(window, firstLine, maxChars, display, lines.Note, column, out var shown, out var cutLine, out var cutColumn);
            // The ledger's coverage is what this answer delivered, not what the reader scanned: the reader's byte window holds up
            // to four times the characters an answer carries, so a file that fits the window is still a file the model has not
            // seen. Two shapes deliver less than a whole line and neither counts: the line the answer cut inside itself, and the
            // line a `column` read enters in the middle - unless that column is the one the previous answer's pointer named,
            // because then the model holds the prefix and this call the rest of it. A window that delivered no line certifies
            // nothing about a file that has lines (an offset past its end).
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
            return new ToolResult(page);
        }
        catch (NotTextFileException exception)
        {
            return new ToolResult(
                $"{Definition.Name}: '{display}' looks binary or is not UTF-8 text ({exception.ByteLength} bytes).",
                IsError: true);
        }
    }

    /// <summary>
    /// The file's text for the window, cut at <paramref name="maxChars"/>, plus the one bracketed pointer that says where to
    /// continue. Nothing else is added: the source is what the model copies, edits and reasons about.
    /// </summary>
    /// <param name="shown">The lines the answer actually carries, which is the coverage this call can claim.</param>
    /// <param name="cutLine">The line the answer cut inside itself, 0 when it cut none: that line is not coverage either.</param>
    /// <param name="cutColumn">The column the pointer names for <paramref name="cutLine"/>, 0 when nothing was cut.</param>
    private static string Format(
        in TextFileWindow window,
        int firstLine,
        int maxChars,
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

        var text = new StringBuilder(Math.Min(maxChars, 64 * 1024));
        for (var index = 0; index < lines.Length && text.Length < maxChars; index++)
        {
            var line = lines[index];
            var separator = index == 0 ? 0 : 1;
            var room = maxChars - text.Length - separator;
            if (line.Length <= room)
            {
                if (separator == 1)
                {
                    text.Append('\n');
                }

                text.Append(line);
                shown++;
                continue;
            }

            if (index == 0)
            {
                // A line longer than the whole budget: return its prefix so the call makes progress, and say how much of it
                // the model has. The next offset skips the remainder, which is why the column is named at all.
                text.Append(line.AsSpan(0, Math.Max(room, 0)));
                shown = 1;
                cutLine = firstLine;
                cutColumn = column + Math.Max(room, 0);
            }

            break;
        }

        var more = shown < lines.Length || window.Truncated;
        // The cap rides the pointer and never gains a line of its own: this answer is the file's own text, so nothing else may
        // be added to it (forge-io R14). A capped limit the file never reached cut nothing, and then there is nothing to say.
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
                    Continuation.Json("offset", firstLine + shown)))));
        }

        return text.ToString();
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

    /// <summary>The byte window the reader scans: enough for <paramref name="maxChars"/> UTF-8 characters, bounded for memory.</summary>
    private static int WindowBytes(int maxChars)
    {
        var wanted = (long)maxChars * BytesPerChar + 512;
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