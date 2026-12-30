using Forge.Abstractions;
using Forge.IO;
using Forge.IO.Tools;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// Per-workspace directories the user allowed outside the workspace. A grant answers only calls whose every outside
/// place lies inside a granted directory; a root directory, the home directory, shell shapes whose reach is not bounded
/// by their text, and provider-owned calls are never offered a grant.
/// </summary>
internal sealed class ForgeOutsideDirectoryGrants
{
    private readonly List<string> granted = [];
    private readonly Lock gate = new();

    public static IReadOnlyList<string>? Offer(ApprovalRequest request)
    {
        if (request.Source == ToolCallSource.ProviderOwned)
        {
            return null;
        }

        if (request.ToolName == "shell" &&
            !ShellReach.NamesEverythingItTouches(ShellReach.CommandOf(request.ArgumentsJson)))
        {
            return null;
        }

        var paths = ToolScopes.OutsidePaths(request.ArgumentsJson, request.WorkingDirectory);
        if (paths.Count == 0 || paths.Any(static path => path.StartsWith('~')))
        {
            return null;
        }

        var directories = new List<string>();
        foreach (var path in paths)
        {
            if (DirectoryOf(path, request.WorkingDirectory) is not { } directory ||
                string.Equals(directory, Path.GetPathRoot(directory), StringComparison.OrdinalIgnoreCase) ||
                WorkspacePath.IsHomeDirectory(directory))
            {
                return null;
            }

            if (!directories.Contains(directory, StringComparer.Ordinal))
            {
                directories.Add(directory);
            }
        }

        return directories.Count > 0 ? directories : null;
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
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
