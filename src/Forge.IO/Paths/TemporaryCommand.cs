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
    /// <summary>The variable forms a command uses for temp: they name whatever the child's <c>TMPDIR</c>/<c>TMP</c>/<c>TEMP</c>
    /// are, which is the session's scratch folder when the caller redirected them and the OS temp folder otherwise.</summary>
    private static readonly string[] VariableMarkers =
    [
        "%temp%", "%tmp%", "%tmpdir%",
        "$temp", "${temp}", "$tmp", "${tmp}", "$tmpdir", "${tmpdir}",
    ];

    /// <summary>Path forms that name the OS temp folder wherever the variables point, so they are refused either way.</summary>
    private static readonly string[] PathMarkers =
    [
        "appdata/local/temp", "appdata\\local\\temp",
    ];

    /// <summary>The POSIX convention, which needs no folder to exist and is often spelled without a trailing separator
    /// (<c>tar -C /var/tmp</c>), so it is matched with forward slashes only and on path boundaries (never as Windows
    /// <c>\tmp</c> or inside relative paths like <c>src/tmp/x</c>).</summary>
    private static readonly string[] Conventional = ["/tmp", "/var/tmp"];

    /// <summary>
    /// The offending path (or variable) the command names, or null when it names none. Mentions of the workspace root itself
    /// are removed first: a workspace that lives under the system temp folder (an automation run, a test) is named by every
    /// command that touches it, and those mentions are not a temporary destination.
    /// </summary>
    /// <param name="workspaceRoot">The workspace whose own paths are not temporary, whatever they look like.</param>
    /// <param name="tempVariablesInWorkspace">
    /// True when this call's child sees <c>TMPDIR</c>/<c>TMP</c>/<c>TEMP</c> pointing inside the workspace (the session's scratch
    /// folder), so naming one of them names a workspace path rather than the OS temp folder. The literal temp paths
    /// (<c>/tmp</c>, <c>/var/tmp</c>, <c>AppData/Local/Temp</c>, the OS roots) stay refused either way.
    /// </param>
    internal static string? Names(string command, string? workspaceRoot, bool tempVariablesInWorkspace)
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

        if (!tempVariablesInWorkspace && FirstMarker(text, VariableMarkers) is { } variable)
        {
            return variable;
        }

        if (FirstMarker(text, PathMarkers) is { } path)
        {
            return path;
        }

        // The conventional POSIX temp folders: matched on both start and end path boundaries, so `/tmpfoo`, `src/tmp/x`,
        // `./tmp/x`, or `'*/tmp*'` do not count, while `/tmp`, `>/tmp/a`, or `echo /tmpfoo > /tmp/a` do.
        foreach (var literal in Conventional)
        {
            if (ContainsPath(text, literal))
            {
                return literal;
            }
        }

        // The platform's own temp roots, for a temp folder the markers above do not spell (a custom TMPDIR, a profile path
        // without AppData): matched on path boundaries using the separator forms the current OS accepts.
        foreach (var root in TemporaryFolders.Current)
        {
            foreach (var form in Forms(root))
            {
                if (ContainsPath(text, form))
                {
                    return form;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The first marker present in <paramref name="text"/>, or null. <c>$temp</c> matches <c>$temporary</c> and
    /// <c>appdata/local/temp</c> matches <c>appdata/local/temporary</c>; a marker that ends in an identifier character must
    /// end the token, and earlier false hits must not shadow a real hit later in the same line
    /// (<c>echo $TEMPERATURE &gt; $TEMP/x</c>).
    /// </summary>
    private static string? FirstMarker(string text, string[] markers)
    {
        foreach (var marker in markers)
        {
            var needsTokenEnd = IsNameCharacter(marker, marker.Length - 1);
            for (var start = 0; start < text.Length;)
            {
                var at = text.IndexOf(marker, start, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    break;
                }

                if (!needsTokenEnd || !IsNameCharacter(text, at + marker.Length))
                {
                    return marker;
                }

                start = at + 1;
            }
        }

        return null;
    }

    private static bool ContainsPath(string text, string path)
    {
        for (var start = 0; start < text.Length;)
        {
            var at = text.IndexOf(path, start, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                return false;
            }

            if (IsPathStartBoundary(text, at) && IsPathEndBoundary(text, at + path.Length))
            {
                return true;
            }

            start = at + 1;
        }

        return false;
    }

    private static bool IsPathStartBoundary(string text, int at) =>
        at == 0 || text[at - 1] is ' ' or '\t' or '\r' or '\n' or '"' or '\'' or '=' or ':' or '>' or '<' or ';' or '&' or '|' or '(' or '{' or ',';

    private static bool IsPathEndBoundary(string text, int after) =>
        after == text.Length || text[after] is '/' or '\\' or '"' or '\'' or ' ' or '\t' or '\r' or '\n' or ';' or '&' or '|' or ')' or '}' or ',';

    /// <summary>One path in every separator form the current OS accepts; on POSIX backslash is an escape, not a separator.</summary>
    private static string[] Forms(string path)
    {
        if (Path.DirectorySeparatorChar == Path.AltDirectorySeparatorChar)
        {
            return [path];
        }

        var slashed = path.Replace('\\', '/');
        var backslashed = path.Replace('/', '\\');
        if (slashed == backslashed)
        {
            return [path];
        }

        return path == slashed || path == backslashed
            ? [slashed, backslashed]
            : [path, slashed, backslashed];
    }

    private static bool IsNameCharacter(string command, int at) =>
        at < command.Length && (char.IsLetterOrDigit(command[at]) || command[at] == '_');
}

/// <summary>One place that answers a refused temporary path, so every tool teaches the same habit.</summary>
internal static class TemporaryRefusal
{
    internal static string Text(string tool, string shown) => TemporaryFolders.Refusal(tool, shown);
}
