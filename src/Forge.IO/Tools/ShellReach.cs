using System.Text.Json;

namespace Forge.IO.Tools;

/// <summary>
/// Whether a shell line may be answered by a directory grant. The question is not "which shapes are dangerous" (that list
/// can never be finished) but "does this line only do what it names": a program that copies, moves, removes or writes a
/// path is bounded by the paths in its arguments, so a later call whose outside places all lie inside an allowed directory
/// can run without a card.
/// <para>The judgment is made on the words as written, never on what a shell or the command analyzer would make of them: a
/// wrapper (<c>sudo</c>, <c>env -S</c>, <c>xargs</c>, <c>timeout</c>) runs something else, an interpreter runs a payload, and
/// <c>$NAME</c>/<c>`…`</c> names a place the line does not show. Each of those keeps asking, because one click here becomes
/// "anything in this directory" for the rest of the session.</para>
/// </summary>
public static class ShellReach
{
    /// <summary>
    /// Programs whose whole effect is on the paths they name. Kept deliberately small: a name here turns one click into
    /// "anything in this directory", so only the file operations the built-in tools already own are named, and command
    /// aliases that collide with real programs (<c>sc</c>, <c>ni</c>, <c>ri</c>) are left out.
    /// </summary>
    private static readonly HashSet<string> FileOperations = new(StringComparer.Ordinal)
    {
        // POSIX and coreutils.
        "cp", "mv", "rm", "rmdir", "mkdir", "touch", "ln", "chmod", "tee",
        // cmd.
        "copy", "move", "del", "ren", "md", "rd",
        // PowerShell cmdlets.
        "copy-item", "move-item", "remove-item", "new-item", "set-content", "add-content", "clear-content", "out-file",
        "rename-item",
    };

    /// <summary>What a shell would split a line into commands on.</summary>
    private static readonly char[] SegmentSeparators = [';', '|', '&', '\n', '\r', '(', ')', '{', '}'];

    /// <summary>
    /// The command line of a <c>shell</c> call's arguments, empty when the JSON carries none (the same reading
    /// <c>ShellTool</c> makes of it, so a card and the tool never disagree about what is about to run).
    /// </summary>
    public static string CommandOf(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("command", out var command)
                   && command.ValueKind == JsonValueKind.String
                ? command.GetString() ?? string.Empty
                : string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// True when every program this line runs is a file operation, so the line's reach is the places it names. False when
    /// the line hides a place or a program: <c>$NAME</c>, <c>`…`</c> and cmd's <c>%NAME%</c> (a target the line does not
    /// show), <c>&lt;</c> and <c>&gt;</c> (a redirection to one), any program that is not on the list - which covers wrappers and interpreters,
    /// because neither is - and a one-file C# app, whose behaviour is the file's.
    /// </summary>
    public static bool NamesEverythingItTouches(string commandText)
    {
        // `$NAME`/`${…}`/`$()` (bash, pwsh), a backtick (either) and `%NAME%` (cmd, the fallback dialect on Windows) all name a
        // place the line does not show; a redirection names one too.
        if (string.IsNullOrWhiteSpace(commandText) || commandText.AsSpan().IndexOfAny("$`%<>") >= 0)
        {
            return false;
        }

        var analyzed = ShellCommandAnalyzer.Analyze(commandText);
        if (analyzed.Count == 0 || ShellPolicy.FileAppPath(analyzed) is not null)
        {
            return false;
        }

        var segments = 0;
        foreach (var segment in commandText.Split(SegmentSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var program = FirstWord(segment);
            if (program.Length == 0)
            {
                continue;
            }

            segments++;
            if (!FileOperations.Contains(program.ToLowerInvariant()))
            {
                return false;
            }
        }

        return segments > 0;
    }

    /// <summary>
    /// The first word of one segment with its quotes removed: the program as the line spells it. A quoted program keeps the
    /// text between its quotes; an unquoted one ends at whitespace.
    /// </summary>
    private static string FirstWord(string segment)
    {
        var text = segment.AsSpan().TrimStart();
        if (text.IsEmpty)
        {
            return string.Empty;
        }

        var quoted = text[0] is '"' or '\'';
        if (quoted)
        {
            text = text[1..];
        }

        var end = 0;
        while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not ('"' or '\''))
        {
            end++;
        }

        return text[..end].ToString();
    }
}
