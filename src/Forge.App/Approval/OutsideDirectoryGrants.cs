using Forge.Abstractions;

namespace Forge.App.Approval;

/// <summary>
/// The directories outside the workspace the user allowed for one session. A grant is a directory, not a tool: a call is
/// answered without a card only when every outside place it names lies inside a granted directory, so allowing one folder never
/// becomes permission to write anywhere (see <see cref="SessionApprovalHandler"/>). Memory only; it ends with the session.
/// </summary>
internal sealed class OutsideDirectoryGrants
{
    private readonly List<string> granted = [];
    private readonly Lock gate = new();

    /// <summary>
    /// The directories a card may offer to allow for this call, or null when none can be offered: nothing outside was found, a
    /// path is home-relative (<c>~</c> is not expanded here), or a directory is a filesystem root (one click must not open a drive).
    /// </summary>
    public static IReadOnlyList<string>? Offer(ApprovalRequest request)
    {
        // A shell line names places only in its text, and what a one-file C# app run does is not in the text: a directory the
        // user allowed for a path in a command must never answer the next run that merely names it. A bash call asks every time.
        if (request.ToolName == "bash")
        {
            return null;
        }

        var paths = ToolScopes.OutsidePaths(request.ArgumentsJson, request.WorkingDirectory);
        if (paths.Count == 0 || paths.Any(path => path.StartsWith('~')))
        {
            return null;
        }

        var directories = new List<string>();
        foreach (var path in paths)
        {
            if (DirectoryOf(path, request.WorkingDirectory) is not { } directory || directory == Path.GetPathRoot(directory))
            {
                return null;
            }

            directories.Add(directory);
        }

        return directories.Distinct(StringComparer.Ordinal).ToArray();
    }

    public void Allow(IEnumerable<string> directories)
    {
        lock (gate)
        {
            foreach (var directory in directories)
            {
                if (!granted.Contains(directory, StringComparer.Ordinal))
                {
                    granted.Add(directory);
                }
            }
        }
    }

    /// <summary>True when the call names outside places and every one of them lies inside a granted directory.</summary>
    public bool Covers(ApprovalRequest request)
    {
        if (Offer(request) is not { } needed)
        {
            return false;
        }

        lock (gate)
        {
            return needed.All(directory => granted.Any(root => ToolScopes.IsWithin(directory, root)));
        }
    }

    /// <summary>The directory a path stands for: itself when it is one, else its parent. Anything after a glob character is dropped.</summary>
    private static string? DirectoryOf(string path, string workingDirectory)
    {
        var glob = path.IndexOfAny(['*', '?', '[', '{']);
        var literal = glob < 0 ? path : path[..glob];
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(workingDirectory, literal)));
            var namesDirectory = literal.Length > 0 && literal[^1] is '/' or '\\';
            return namesDirectory || Directory.Exists(full) ? full : Path.GetDirectoryName(full);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
