using System.Text.Json;

namespace Forge.IO.Tools;

/// <summary>
/// Whether a shell line's reach is the places its own text names. A card may then offer "allow this directory for the
/// session": the directories it names are exactly what a later call has to stay inside.
/// <para>False for the shapes whose behaviour lives somewhere else - a one-file C# app, an interpreter fed on the command
/// line, a script file, a redirection to a path - because a directory the user allowed for a name in the line must never
/// answer what that other text does. The reading is deliberately conservative: a line it cannot bound keeps asking.</para>
/// </summary>
public static class BashReach
{
    /// <summary>Interpreters whose payload (inline or a script file) is not this command line.</summary>
    private static readonly HashSet<string> Interpreters = new(StringComparer.Ordinal)
    {
        "sh", "bash", "zsh", "dash", "pwsh", "powershell", "cmd", "py", "node", "nodejs", "bun", "deno",
        "perl", "ruby", "php", "lua", "rscript", "tclsh",
    };

    /// <summary>Suffixes of a script this line runs rather than describes.</summary>
    private static readonly string[] ScriptSuffixes = [".ps1", ".sh", ".cmd", ".bat", ".py", ".js", ".ts", ".csx"];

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
    /// True when everything this line can run is the programs it names, with the places it names as their arguments: no
    /// file app, no interpreter or script file, and no redirection that reads or writes a path.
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
            if (IsInterpreter(command.Name))
            {
                return false;
            }

            foreach (var suffix in ScriptSuffixes)
            {
                if (command.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>A program that runs a script that is not this line: <c>python3.12</c> and <c>pythonw</c> are the same
    /// shape as <c>python</c>, which is why the family is matched by prefix rather than by exact name.</summary>
    private static bool IsInterpreter(string name) =>
        Interpreters.Contains(name) || name.StartsWith("python", StringComparison.Ordinal);
}
