using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Forge.Abstractions;

/// <summary>
/// Whether one call's paths all stay inside the session's workspace. It is the boundary the approval policy answers on: a
/// read-only call is always allowed, a write or an execution inside the workspace needs no card, and one that names a path
/// outside asks the user once.
/// </summary>
public enum ToolCallScope { InsideWorkspace, OutsideWorkspace }

/// <summary>
/// A tool that can say, before it runs, whether this call would touch a path outside the session's workspace. Implemented by
/// the file and shell tools (<c>Forge.IO</c>), which resolve exactly the paths they later execute; every other tool falls back
/// to <see cref="ToolScopes.Of"/>'s argument scan, which is a best effort at path-shaped arguments and no guess at behaviour.
/// </summary>
public interface IToolCallScope
{
    /// <summary>
    /// The scope of one call. Must not throw and must not touch the disk more than resolving the paths costs: an argument it
    /// cannot read is <see cref="ToolCallScope.OutsideWorkspace"/>, so the user is asked rather than silently skipped.
    /// </summary>
    ToolCallScope ScopeOf(ToolCall call, string workingDirectory);
}

/// <summary>
/// How one call's scope is answered: the tool's own resolution when it has one, otherwise a scan of the arguments for path-shaped
/// values — the only reading available for a plugin or MCP tool, whose arguments are all the main program knows about it.
/// </summary>
public static class ToolScopes
{
    /// <summary>
    /// Key words that mark a string as a path, matched as the start of a key's word: <c>paths</c>, <c>file_path</c>,
    /// <c>filePath</c> and <c>dirname</c> count, <c>profile</c> does not.
    /// </summary>
    private static readonly string[] PathKeyWords =
    [
        "path", "file", "dir", "folder", "cwd", "workdir", "root", "target", "source", "src", "dest", "dst", "input", "output",
    ];

    /// <summary>What a command line is cut on to get fragments that can stand alone as paths.</summary>
    private static readonly SearchValues<char> ShellSeparators = SearchValues.Create(" \t\r\n\"'(),;|&{}<>");

    private static readonly SearchValues<char> PathSeparators = SearchValues.Create("/\\");

    /// <summary>
    /// Every piece of a command line that can stand alone as a path: the words, whatever a quote, bracket or comma sets apart (an
    /// interpreter payload such as <c>python -c "open('/etc/x','w')"</c>), the right-hand side of an assignment
    /// (<c>OUT=/tmp/x tool</c>, whose left side the analyzer drops) and the tail glued to a switch (<c>-I/abs/include</c>,
    /// <c>--output=/tmp/x</c>). Still a guard rail, not a shell: a value a variable or a script file supplies is not seen.
    /// </summary>
    public static void AddShellFragments(string command, List<string> into)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(into);
        var span = command.AsSpan();
        foreach (var wordRange in span.SplitAny(ShellSeparators))
        {
            var word = span[wordRange];
            if (word.IsEmpty)
            {
                continue;
            }

            AddWord(word, into);
            if (word.IndexOf('=') < 0)
            {
                continue;
            }

            foreach (var partRange in word.Split('='))
            {
                var part = word[partRange];
                if (!part.IsEmpty)
                {
                    AddWord(part, into);
                }
            }
        }
    }

    /// <summary>
    /// One word, plus the path glued to a switch in it (<c>-I/abs/include</c>, <c>/log:C:\x</c>), each kept only when it can
    /// name a place (<see cref="MayBePath"/>). <c>/dev/null</c> is the one device every shell redirects to, on any platform,
    /// and touches nothing.
    /// </summary>
    private static void AddWord(ReadOnlySpan<char> word, List<string> into)
    {
        if (MayBePath(word) && !word.Equals("/dev/null", StringComparison.Ordinal))
        {
            into.Add(word.ToString());
        }

        if (word[0] is not ('-' or '/'))
        {
            return;
        }

        var offset = word[0] == '/' ? 1 : 0;
        var relative = word[offset..].IndexOfAny('/', '\\');
        if (relative >= 0)
        {
            var tail = word[(offset + relative)..];
            if (MayBePath(tail))
            {
                into.Add(tail.ToString());
            }
        }
    }

    /// <summary>
    /// Whether a fragment of a command line can name a place. A fragment with no letter or digit cannot (a comment marker such
    /// as <c>//</c> or <c>/*</c> in a script's text, an operator). On Windows a fragment that starts with one <c>/</c> or
    /// <c>\</c> and no drive is read by the platform as the current drive's root, which a command practically never means:
    /// there it is a switch (<c>cmd /c</c>, <c>dotnet build /p:X=1</c>) or a regular expression (<c>\s+</c>, <c>\r?\n</c>), so it
    /// counts only when it reads like a real path - two or more segments of plain path characters (<c>/tmp/out</c>,
    /// <c>\Users\me\x</c>). A share (<c>\\host\x</c>) and every other fragment are judged as written.
    /// </summary>
    private static bool MayBePath(ReadOnlySpan<char> fragment)
    {
        var hasAlphaNum = false;
        foreach (var ch in fragment)
        {
            if (char.IsLetterOrDigit(ch))
            {
                hasAlphaNum = true;
                break;
            }
        }

        if (!hasAlphaNum)
        {
            return false;
        }

        if (!OperatingSystem.IsWindows() || fragment.Length < 2 || fragment[0] is not ('/' or '\\') || fragment[1] is '/' or '\\')
        {
            return true;
        }

        var segmentCount = 0;
        foreach (var segmentRange in fragment.SplitAny(PathSeparators))
        {
            var segment = fragment[segmentRange];
            if (segment.IsEmpty)
            {
                continue;
            }

            segmentCount++;
            foreach (var character in segment)
            {
                if (!(char.IsLetterOrDigit(character) || character is '.' or '_' or '-' or '~' or '*'))
                {
                    return false;
                }
            }
        }

        return segmentCount >= 2;
    }

    /// <summary>
    /// The strings of a call's arguments that name a place outside the workspace, whatever their key: each string whole plus its
    /// shell fragments, with a leading <c>~</c> already expanded (a grant must store a path that can be compared with the next
    /// call). Reading more than a tool's own scope check does can only add paths, so a grant built from this list covers a call
    /// only when it covers everything the check could have seen. Empty when the arguments are not JSON.
    /// </summary>
    public static IReadOnlyList<string> OutsidePaths(string? argumentsJson, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return [];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException)
        {
            return [];
        }

        using (document)
        {
            var normalizedRoot = TryNormalizeRoot(workingDirectory, out var root) ? root : null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var found = new List<string>();
            var candidates = new List<string>(16);
            CollectOutside(document.RootElement, workingDirectory, normalizedRoot, candidates, seen, found);
            return found;
        }
    }

    private static void CollectOutside(
        JsonElement element,
        string workingDirectory,
        string? normalizedRoot,
        List<string> candidates,
        HashSet<string> seen,
        List<string> into)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                if (element.GetString() is not { Length: > 0 } text)
                {
                    break;
                }

                candidates.Clear();
                candidates.Add(text);
                AddShellFragments(text, candidates);
                foreach (var candidate in candidates)
                {
                    var isOutside = normalizedRoot is not null
                        ? NamesOutsideNormalized(candidate, workingDirectory, normalizedRoot)
                        : NamesOutside(candidate, workingDirectory);
                    if (isOutside)
                    {
                        var expanded = HomePath.ExpandOrSelf(candidate).Trim();
                        if (seen.Add(expanded))
                        {
                            into.Add(expanded);
                        }
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectOutside(item, workingDirectory, normalizedRoot, candidates, seen, into);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectOutside(property.Value, workingDirectory, normalizedRoot, candidates, seen, into);
                }

                break;
        }
    }

    public static ToolCallScope Of(ITool tool, ToolCall call, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(call);
        if (tool is IToolCallScope scope)
        {
            try
            {
                return scope.ScopeOf(call, workingDirectory);
            }
            catch (Exception)
            {
                return ToolCallScope.OutsideWorkspace;
            }
        }

        return ScanArguments(call.ArgumentsJson, workingDirectory);
    }

    /// <summary>
    /// True when the path is the root itself or below it, compared the way the platform compares paths (no volume probing:
    /// macOS' case-insensitive default therefore counts a differently-cased spelling as outside, which asks instead of allowing).
    /// </summary>
    public static bool IsWithin(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || !TryNormalizeRoot(root, out var fullRoot))
        {
            return false;
        }

        string full;
        try
        {
            full = NormalizePath(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        return IsWithinNormalized(full, fullRoot);
    }

    internal static bool TryParseObject(string json, [NotNullWhen(true)] out JsonDocument? document)
    {
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            document = null;
            return false;
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            document = null;
            return false;
        }

        return true;
    }

    internal static bool TryNormalizeRoot(string workingDirectory, [NotNullWhen(true)] out string? normalizedRoot)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            normalizedRoot = null;
            return false;
        }

        try
        {
            normalizedRoot = NormalizePath(Path.GetFullPath(workingDirectory));
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            normalizedRoot = null;
            return false;
        }
    }

    private static bool IsWithinNormalized(string full, string fullRoot)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(fullRoot, comparison))
        {
            return false;
        }

        if (full.Length == fullRoot.Length || Path.EndsInDirectorySeparator(fullRoot))
        {
            return true;
        }

        var next = full[fullRoot.Length];
        return next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar;
    }

    private static ToolCallScope ScanArguments(string json, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return ToolCallScope.InsideWorkspace;
        }

        if (!TryNormalizeRoot(workingDirectory, out var normalizedRoot) || !TryParseObject(json, out var document))
        {
            return ToolCallScope.OutsideWorkspace;
        }

        using (document)
        {
            return Scan(document.RootElement, workingDirectory, normalizedRoot);
        }
    }

    private static ToolCallScope Scan(JsonElement element, string workingDirectory, string normalizedRoot)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var scope = LooksLikePathKey(property.Name)
                        ? ScanValue(property.Value, workingDirectory, normalizedRoot)
                        : Scan(property.Value, workingDirectory, normalizedRoot);
                    if (scope == ToolCallScope.OutsideWorkspace)
                    {
                        return scope;
                    }
                }

                return ToolCallScope.InsideWorkspace;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (Scan(item, workingDirectory, normalizedRoot) == ToolCallScope.OutsideWorkspace)
                    {
                        return ToolCallScope.OutsideWorkspace;
                    }
                }

                return ToolCallScope.InsideWorkspace;
            default:
                return ToolCallScope.InsideWorkspace;
        }
    }

    /// <summary>One path-shaped value: a string, or an array of them; anything else is inspected as plain JSON.</summary>
    private static ToolCallScope ScanValue(JsonElement value, string workingDirectory, string normalizedRoot)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return NamesOutsideNormalized(value.GetString(), workingDirectory, normalizedRoot)
                    ? ToolCallScope.OutsideWorkspace
                    : ToolCallScope.InsideWorkspace;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String
                        ? NamesOutsideNormalized(item.GetString(), workingDirectory, normalizedRoot)
                        : Scan(item, workingDirectory, normalizedRoot) == ToolCallScope.OutsideWorkspace)
                    {
                        return ToolCallScope.OutsideWorkspace;
                    }
                }

                return ToolCallScope.InsideWorkspace;
            default:
                return Scan(value, workingDirectory, normalizedRoot);
        }
    }

    /// <summary>
    /// True when a path argument can only mean something outside the workspace: home-relative (<c>~</c> is expanded through
    /// <see cref="HomePath"/>; a form it refuses counts as outside, so the user is asked rather than silently skipped), or rooted
    /// or escaping upwards by a <c>..</c> segment and resolving outside, or a path the platform refuses to parse. The test is
    /// lexical - it reads no directory - so a plain relative name is inside; a link inside the workspace that points outside is left
    /// to the tool's own containment check, which then answers with an error rather than a card.
    /// </summary>
    public static bool NamesOutside(string? value, string workingDirectory)
    {
        if (!TryNormalizeRoot(workingDirectory, out var normalizedRoot))
        {
            var trimmed = value?.Trim();
            return !string.IsNullOrEmpty(trimmed) && (trimmed[0] == '~' || Path.IsPathRooted(trimmed) || HasParentSegment(trimmed));
        }

        return NamesOutsideNormalized(value, workingDirectory, normalizedRoot);
    }

    internal static bool NamesOutsideNormalized(string? value, string workingDirectory, string normalizedRoot)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (trimmed[0] == '~')
        {
            try
            {
                trimmed = HomePath.Expand(trimmed);
            }
            catch (ArgumentException)
            {
                // `~user` or a host without a home directory: the caller can only tell the user why after asking.
                return true;
            }
        }

        var rooted = Path.IsPathRooted(trimmed);
        if (!rooted && !HasParentSegment(trimmed))
        {
            return false;
        }

        try
        {
            var full = NormalizePath(Path.GetFullPath(rooted ? trimmed : Path.Combine(workingDirectory, trimmed)));
            return !IsWithinNormalized(full, normalizedRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    private static bool HasParentSegment(string value)
    {
        var span = value.AsSpan();
        var start = 0;
        for (var index = 0; index <= span.Length; index++)
        {
            if (index < span.Length && span[index] is not ('/' or '\\'))
            {
                continue;
            }

            if (index - start == 2 && span[start] == '.' && span[start + 1] == '.')
            {
                return true;
            }

            start = index + 1;
        }

        return false;
    }

    /// <summary>True when a property name has a path word among its parts (<c>file_path</c>, <c>filePath</c>, <c>target</c>).</summary>
    private static bool LooksLikePathKey(string name)
    {
        var start = 0;
        for (var index = 0; index <= name.Length; index++)
        {
            var boundary = index == name.Length
                           || name[index] is '_' or '-' or '.'
                           || (index > start && char.IsUpper(name[index]));
            if (!boundary)
            {
                continue;
            }

            if (index - start > 0 && StartsWithPathWord(name.AsSpan(start, index - start)))
            {
                return true;
            }

            start = index;
            if (index < name.Length && name[index] is '_' or '-' or '.')
            {
                start = index + 1;
            }
        }

        return false;
    }

    private static bool StartsWithPathWord(ReadOnlySpan<char> word)
    {
        foreach (var key in PathKeyWords)
        {
            if (word.StartsWith(key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(path);
}
