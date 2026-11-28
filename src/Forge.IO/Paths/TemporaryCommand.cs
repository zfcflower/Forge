using Forge.Abstractions;

namespace Forge.IO.Paths;

/// <summary>
/// The temporary path a shell command names, if it names one. A command that mentions the OS temp folder - directly, through
/// the platform's own variables, or through the <c>/tmp</c> convention - is refused before it starts, because a shell is the
/// one tool that can lose a file the built-in guards never see: <c>foo &gt; $TEMP/x</c>, <c>cp a /tmp/b</c>,
/// <c>tar -C /var/tmp</c>.
/// </summary>
/// <remarks>
/// The rule is "the command names a temporary path", not "the command writes one": telling a write apart from a read needs a
/// shell parser, and a parser that is wrong in the permissive direction leaves the hole open. Naming temp is therefore the
/// signal, and the answer says which folder to use instead. Reading a temp path is refused by the same rule - rare enough to
/// accept, and the message says to rerun with a workspace path.
/// <para>Out of reach by construction, and stated as such in the SPEC: an empty <c>mktemp</c>, a runtime's own scratch files, a
/// path the command computes (<c>$(echo L3RtcA== | base64 -d)</c>), and a variable the tool expands itself.</para>
/// </remarks>
internal static class TemporaryCommand
{
    /// <summary>The names a command uses for temp, none of which needs the folder to exist to be recognised.</summary>
    private static readonly string[] Markers =
    [
        "%temp%", "%tmp%", "%tmpdir%",
        "$temp", "${temp}", "$tmp", "${tmp}", "$tmpdir", "${tmpdir}",
        "appdata/local/temp", "appdata\\local\\temp",
    ];

    /// <summary>The POSIX convention, which needs no folder to exist and is often spelled without a trailing separator
    /// (<c>tar -C /var/tmp</c>), so it is matched by component end rather than by prefix.</summary>
    private static readonly string[] Conventional = ["/tmp", "/var/tmp"];

    /// <summary>The separator forms one path is written in, so a mention matches whichever the command used.</summary>
    private static readonly char[] Separators = ['/', '\\'];

    /// <summary>
    /// The offending path (or variable) the command names, or null when it names none. Mentions of the workspace root itself
    /// are removed first: a workspace that lives under the system temp folder (an automation run, a test) is named by every
    /// command that touches it, and those mentions are not a temporary destination.
    /// </summary>
    internal static string? Names(string command, string? workspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(command);
        var text = command;
        if (!string.IsNullOrEmpty(workspaceRoot))
        {
            foreach (var form in Forms(workspaceRoot))
            {
                text = text.Replace(form, "<workspace>", StringComparison.OrdinalIgnoreCase);
            }
        }

        foreach (var marker in Markers)
        {
            var at = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                continue;
            }

            // `$temp` matches `$temporary`; a marker that starts a variable name has to end the token to count.
            if (marker[0] is '$' && IsNameCharacter(text, at + marker.Length))
            {
                continue;
            }

            return marker;
        }

        // The conventional folders and the roots themselves, for a temp folder the markers above do not spell (a custom
        // TMPDIR, a profile path without AppData): matched only where the path component ends, so /tmpfoo or src/tmp/x
        // does not count.
        foreach (var literal in Conventional.Concat(TemporaryFolders.Current))
        {
            foreach (var form in Forms(literal))
            {
                var at = text.IndexOf(form, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    continue;
                }

                var after = at + form.Length;
                if (after == text.Length || text[after] is '/' or '\\' or '"' or '\'' or ' ' or '\t' or ';' or '&' or '|')
                {
                    return form;
                }
            }
        }

        return null;
    }

    /// <summary>One path in both separator forms, so a command written with either matches.</summary>
    private static string[] Forms(string path)
    {
        var slashed = path.Replace('\\', '/');
        var backslashed = path.Replace('/', '\\');
        return [path, slashed, backslashed];
    }

    private static bool IsNameCharacter(string command, int at) =>
        at < command.Length && (char.IsLetterOrDigit(command[at]) || command[at] == '_');
}

/// <summary>One place that answers a refused temporary path, so every tool teaches the same habit.</summary>
internal static class TemporaryRefusal
{
    internal static string Text(string tool, string shown) => TemporaryFolders.Refusal(tool, shown);
}
