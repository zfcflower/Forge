namespace Forge.Workspace;

/// <summary>The three working-tree writes behind the files panel's commit button: amend, stash and throw away.</summary>
public sealed partial class GitCli
{
    /// <summary>
    /// Folds the whole working tree (additions and deletions included) into the last commit and keeps its message. Only for a
    /// commit that has not been published; the caller decides that.
    /// </summary>
    public async Task<GitCommit> AmendAsync(string workingDirectory, CancellationToken ct = default)
    {
        await RunCheckedAsync(workingDirectory, Args("add", "-A"), ct).ConfigureAwait(false);
        await RunCheckedAsync(workingDirectory, Args("commit", "--amend", "--no-edit"), ct).ConfigureAwait(false);
        return await GetCommitAsync(workingDirectory, "HEAD", CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Puts every change, untracked files included, on the stash and leaves a clean tree.</summary>
    public async Task StashAsync(string workingDirectory, CancellationToken ct = default) =>
        await RunCheckedAsync(workingDirectory, Args("stash", "push", "--include-untracked"), ct).ConfigureAwait(false);

    /// <summary>
    /// Resets index and working tree to HEAD. Files git does not know yet are not touched here: the caller moves them to the
    /// trash first, which is the only way back for them.
    /// </summary>
    public async Task ResetToHeadAsync(string workingDirectory, CancellationToken ct = default) =>
        await RunCheckedAsync(workingDirectory, Args("reset", "--hard", "HEAD"), ct).ConfigureAwait(false);
}
