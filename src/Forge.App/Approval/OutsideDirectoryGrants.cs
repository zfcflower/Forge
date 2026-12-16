using Forge.Abstractions;
using Forge.IO;
using Forge.IO.Tools;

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
    /// path is a home form the tools refuse (<c>~user</c>, an unknown home - its real directory is not known, so nothing can be
    /// granted), a directory is a filesystem root or the user's home directory itself (one click must not open a drive or the whole
    /// home), or the call is a shell line whose behaviour lives outside its own text (<see cref="ShellReach"/>).
    /// </summary>
    public static IReadOnlyList<string>? Offer(ApprovalRequest request)
    {
        // An Antigravity action is another agent's tool call, and the places it names do not bound what it does: one command
        // can write anywhere it likes. A directory allowed here would then answer every later action in it without a card, so
        // these cards keep asking and never hand out a grant (see the channel's scope judgement for why the boundary still holds).
        // The same holds for every provider-owned call (an ACP agent's own action): forge-acp R6 says it never gets a grant.
        if (request.ToolName == ExternalAgentToolNames.Antigravity || request.Source == ToolCallSource.ProviderOwned)
        {
            return null;
        }

        // A shell line names places in its text, so the directories it names are what a later call of the session has to stay
        // inside - except for the shapes whose behaviour is another text's (a one-file C# app, an interpreter's payload, a
        // script file, a redirection): a directory allowed for a name in the line must never answer what that text does.
        if (request.ToolName == "shell" && !ShellReach.NamesEverythingItTouches(ShellReach.CommandOf(request.ArgumentsJson)))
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
            if (DirectoryOf(path, request.WorkingDirectory) is not { } directory
                || directory == Path.GetPathRoot(directory)
                || WorkspacePath.IsHomeDirectory(directory))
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
