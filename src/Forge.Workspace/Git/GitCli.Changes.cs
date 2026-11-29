namespace Forge.Workspace;

/// <summary>
/// The working-tree writes behind the files panel's dock: amend, stash and throw away - each for the whole tree or for the
/// listed paths only. Paths are repository-relative, so the caller runs these from the repository root; they are matched
/// literally, never as globs.
/// </summary>
public sealed partial class GitCli
{
    /// <summary>
    /// Folds the working tree (additions and deletions included) into the last commit and keeps its message; with
    /// <paramref name="paths"/> only those files go in and everything else stays as it is. Only for a commit that has not
    /// been published; the caller decides that.
    /// </summary>
    /// <param name="alsoAmended">The already-staged old side of a rename, named only in the commit (see <see cref="CommitPathsAsync"/>).</param>
    public async Task<GitCommit> AmendAsync(
        string workingDirectory,
        IReadOnlyList<string>? paths = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? alsoAmended = null)
    {
        if (paths is not { Count: > 0 })
        {
            await RunCheckedAsync(workingDirectory, Args("add", "-A"), ct).ConfigureAwait(false);
            await RunCheckedAsync(workingDirectory, Args("commit", "--amend", "--no-edit"), ct).ConfigureAwait(false);
        }
        else
        {
            var add = Args("--literal-pathspecs", "add", "-A", "--");
            add.AddRange(paths);
            await RunCheckedAsync(workingDirectory, add, ct).ConfigureAwait(false);
            var amend = Args("--literal-pathspecs", "commit", "--amend", "--no-edit", "--only", "--");
            amend.AddRange(paths);
            if (alsoAmended is not null)
            {
                amend.AddRange(alsoAmended);
            }
            await RunCheckedAsync(workingDirectory, amend, ct).ConfigureAwait(false);
        }

        return await GetCommitAsync(workingDirectory, "HEAD", CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Puts the changes - untracked files included - on the stash: all of them, or only <paramref name="paths"/>.</summary>
    public async Task StashAsync(string workingDirectory, IReadOnlyList<string>? paths = null, CancellationToken ct = default)
    {
        // Literal matching only when there are pathspecs: with none, git's own "everything" pathspec is itself a magic one
        // and the global flag leaves the untracked files out.
        var stash = paths is { Count: > 0 }
            ? Args("--literal-pathspecs", "stash", "push", "--include-untracked", "--")
            : Args("stash", "push", "--include-untracked");
        if (paths is { Count: > 0 })
        {
            stash.AddRange(paths);
        }

        await RunCheckedAsync(workingDirectory, stash, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Resets index and working tree to HEAD. Files git does not know yet are not touched here: the caller moves them to the
    /// trash first, which is the only way back for them.
    /// </summary>
    public async Task ResetToHeadAsync(string workingDirectory, CancellationToken ct = default) =>
        await RunCheckedAsync(workingDirectory, Args("reset", "--hard", "HEAD"), ct).ConfigureAwait(false);

    /// <summary>
    /// Throws away the changes of some files: <paramref name="restore"/> (known to HEAD) go back to HEAD in index and tree,
    /// <paramref name="forget"/> (new files the caller already moved to the trash) leave the index.
    /// </summary>
    public async Task DiscardPathsAsync(
        string workingDirectory,
        IReadOnlyList<string> restore,
        IReadOnlyList<string> forget,
        CancellationToken ct = default)
    {
        if (forget.Count > 0)
        {
            var remove = Args("--literal-pathspecs", "rm", "--cached", "-q", "-f", "--ignore-unmatch", "--");
            remove.AddRange(forget);
            await RunCheckedAsync(workingDirectory, remove, ct).ConfigureAwait(false);
        }

        if (restore.Count > 0)
        {
            var back = Args("--literal-pathspecs", "restore", "--source=HEAD", "--staged", "--worktree", "--");
            back.AddRange(restore);
            await RunCheckedAsync(workingDirectory, back, ct).ConfigureAwait(false);
        }
    }
}
