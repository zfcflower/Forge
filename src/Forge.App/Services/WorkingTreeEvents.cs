using Forge.IO;

namespace Forge.App.Services;

/// <summary>
/// Which file-system events under a worktree can change what the file panel shows. The panel watches the whole worktree, and
/// most of what moves there is noise to it: a build rewrites hundreds of files under ignored <c>bin/</c> and <c>obj/</c>, and
/// every git command the agent runs touches <c>.git</c>. Each event that gets through costs a full refresh (an index walk and
/// two status reads), so only events that can change the listed files or their status get through.
/// <para>Thread-safe: the watcher raises events on pool threads.</para>
/// </summary>
internal sealed class WorkingTreeEvents(string root)
{
    private GitIgnore ignore = new(root);

    /// <summary>
    /// Whether a change to <paramref name="relativePath"/> (relative to the watched root, either separator) can change the
    /// panel: inside <c>.git</c> only the refs, <c>HEAD</c> and the index can (a branch switch, a commit, a staging); a path
    /// the ignore rules hide is never listed; a <c>.gitignore</c> changes what the rules hide, so it reloads them and counts.
    /// </summary>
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
            Volatile.Write(ref ignore, new GitIgnore(root));
            return true;
        }

        return !Volatile.Read(ref ignore).IsIgnoredWithAncestors(path, Directory.Exists(Path.Combine(root, path)));
    }

    /// <summary>
    /// Whether the event can change which files the panel's index lists (<c>git ls-files --cached --others
    /// --exclude-standard</c>) rather than only a listed file's content or status, which leaves the index as it is: a create,
    /// delete or rename, anything on a directory, an edited <c>.gitignore</c> (what the rules hide), or a rewritten
    /// <c>.git/index</c> (what is tracked: <c>git add -f</c>, <c>git rm --cached</c>).
    /// </summary>
    public bool ChangesTheListing(WatcherChangeTypes kind, string relativePath)
    {
        var path = relativePath.Replace('\\', '/');
        return kind != WatcherChangeTypes.Changed
            || path == ".git/index"
            || Path.GetFileName(path) == ".gitignore"
            || Directory.Exists(Path.Combine(root, relativePath));
    }
}
