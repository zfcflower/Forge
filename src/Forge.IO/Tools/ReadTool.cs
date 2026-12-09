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
public sealed class ReadTool : ToolBase, IBoundedOutputTool
{
    /// <summary>The largest byte window one read asks the reader for: four bytes per character plus the probe.</summary>
    private const int MaxWindowBytes = 4 * 1024 * 1024;

    private const int MinWindowBytes = 4 * 1024;

    /// <summary>UTF-8's worst case, so a byte guard never cuts a character the configured limit would have returned.</summary>
    private const int BytesPerChar = 4;

    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"File to read, workspace-relative or absolute."},"offset":{"type":"integer","description":"First line to return, 1-based.","minimum":1},"limit":{"type":"integer","description":"How many lines; default 2000, at most 20000.","minimum":1,"maximum":20000}},"required":["path"],"additionalProperties":false}""";

    private const string Description =
        "Read a text file (workspace-relative or any absolute path) and return its own text, with no line numbers and no "
        + "tool-written file-info line, so the content is what a later write would store. Use `offset` (1-based line) and "
        + "`limit` to page through a large file; the answer stops at the configured inline limit and ends with "
        + "`… [continue with offset=N]`, adding `line N truncated at col K` when a line itself was cut.";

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
        var maxLines = ToolJson.OptionalInt(
            arguments,
            "limit",
            Math.Clamp(current.ReadMaxLines, 1, ToolOptions.MaxReadMaxLines),
            1,
            ToolOptions.MaxReadMaxLines);
        var maxChars = Math.Clamp(current.ReadMaxChars, ToolOptions.MinReadMaxChars, ToolOptions.MaxReadMaxChars);

        var root = Root(context);
        var path = WorkspacePath.ResolveReadable(root, requested);
        var display = FileOps.Display(root, path);
        if (Directory.Exists(path))
        {
            return new ToolResult($"{Definition.Name}: '{display}' is a directory; use `ls` to list it.", IsError: true);
        }

        if (!Record(context, path))
        {
            return new ToolResult($"{Definition.Name}: '{display}' does not exist.", IsError: true);
        }

        try
        {
            var window = await TextFileReader
                .ReadWindowAsync(path, firstLine, maxLines, WindowBytes(maxChars), ct)
                .ConfigureAwait(false);
            return new ToolResult(Format(window, firstLine, maxChars));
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
    private static string Format(in TextFileWindow window, int firstLine, int maxChars)
    {
        var lines = window.Lines;
        if (lines.Length == 0)
        {
            return firstLine > 1
                ? $"… [the file ends before line {firstLine.ToString(CultureInfo.InvariantCulture)}]"
                : string.Empty;
        }

        var text = new StringBuilder(Math.Min(maxChars, 64 * 1024));
        var shown = 0;
        var cutLine = 0;
        var cutColumn = 0;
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
                cutColumn = Math.Max(room, 0);
            }

            break;
        }

        var more = shown < lines.Length || window.Truncated;
        if (cutLine > 0)
        {
            text.Append("\n\n… [continue with offset=")
                .Append((firstLine + 1).ToString(CultureInfo.InvariantCulture))
                .Append("; line ").Append(cutLine.ToString(CultureInfo.InvariantCulture))
                .Append(" truncated at col ").Append(cutColumn.ToString(CultureInfo.InvariantCulture))
                .Append(']');
        }
        else if (more)
        {
            text.Append("\n\n… [continue with offset=")
                .Append((firstLine + shown).ToString(CultureInfo.InvariantCulture))
                .Append(']');
        }

        return text.ToString();
    }

    /// <summary>The byte window the reader scans: enough for <paramref name="maxChars"/> UTF-8 characters, bounded for memory.</summary>
    private static int WindowBytes(int maxChars)
    {
        var wanted = (long)maxChars * BytesPerChar + 512;
        return (int)Math.Min(MaxWindowBytes, Math.Max(MinWindowBytes, wanted));
    }

    /// <summary>
    /// Stat and record the file before reading it: a change during the read leaves the older state behind, so a later
    /// whole-file write is refused instead of silently replacing whatever arrived in between. Without a ledger (a script, a
    /// plugin bridge) the read pays nothing beyond the existence check it always did.
    /// </summary>
    private static bool Record(ToolContext context, string path)
    {
        var ledger = context.FileVersions;
        if (ledger is null)
        {
            return File.Exists(path);
        }

        if (FileVersionCheck.Stat(path) is not { } version)
        {
            return File.Exists(path);
        }

        ledger.Record(path, version);
        return true;
    }
}
