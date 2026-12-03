using System.Text.Json;

namespace Forge.IO.Tools;

/// <summary>
/// Whether a shell line may be answered by a directory grant. The question is not "which shapes are dangerous" (that list
/// can never be finished) but "does this line only do what it names": a program that copies, moves, removes or writes a
/// path is bounded by the paths in its arguments, so a later call whose outside places all lie inside an allowed directory
/// can run without a card. Anything else - an interpreter, a build tool fed a project file, a script or binary run by name,
/// <c>git -C</c>, <c>source</c> - puts the behaviour in another text, so it keeps asking every time.
/// </summary>
public static class BashReach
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

    /// <summary>
    /// The command line of a <c>bash</c> call's arguments, empty when the JSON carries none (the same reading
    /// <c>BashTool</c> makes of it, so a card and the tool never disagree about what is about to run).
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
    /// True when every program this line runs is a file operation, so the line's reach is the places it names: no file app
    /// and no redirection (both move the target out of the named arguments). A line with nothing runnable is not bounded.
    /// </summary>
    public static bool NamesEverythingItTouches(string commandText)
    {
        if (string.IsNullOrWhiteSpace(commandText) || commandText.AsSpan().IndexOfAny('<', '>') >= 0)
        {
            return false;
        }

        var commands = BashCommandAnalyzer.Analyze(commandText);
        if (commands.Count == 0 || BashPolicy.FileAppPath(commands) is not null)
        {
            return false;
        }

        foreach (var command in commands)
        {
            if (!FileOperations.Contains(command.Name))
            {
                return false;
            }
        }

        return true;
    }
}
