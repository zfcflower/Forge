using Forge.IO;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// Which file-system events under a worktree can change what the file panel shows, matching Forge.App's WorkingTreeEvents:
/// gitignored paths and unrelated .git metadata are filtered out, a .gitignore edit reloads the rules and counts as a listing
/// change, and only listing-affecting events make the file index re-read.
/// </summary>
internal sealed class ForgeWorkspaceWatchEvents(string root)
{
    private GitIgnore _ignore = new(root);

    public bool Refreshes(string relativePath)
    {
        var path = relativePath.Replace('\\', '/');
        if (path == ".git")
        {
            return false;
        }

        if (path.StartsWith(".git/", StringComparison.Ordinal))
        {
            var inner = path.AsSpan(5);
            return inner is "HEAD" or "index" or "packed-refs" || inner.StartsWith("refs/", StringComparison.Ordinal);
        }

        if (Path.GetFileName(path) == ".gitignore")
        {
            Volatile.Write(ref _ignore, new GitIgnore(root));
            return true;
        }

        return !Volatile.Read(ref _ignore).IsIgnoredWithAncestors(path, Directory.Exists(Path.Combine(root, path)));
    }

    public bool ChangesTheListing(WatcherChangeTypes kind, string relativePath)
    {
        var path = relativePath.Replace('\\', '/');
        return kind != WatcherChangeTypes.Changed
            || path == ".git/index"
            || Path.GetFileName(path) == ".gitignore"
            || Directory.Exists(Path.Combine(root, relativePath));
    }
}
