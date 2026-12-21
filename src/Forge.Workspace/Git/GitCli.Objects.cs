namespace Forge.Workspace;

/// <summary>
/// The pathspec-limited commit: commits the working-tree state of exactly the named paths and nothing else. Same rules
/// as the rest of <see cref="GitCli"/>: arguments go through the argument list, refs and ids are validated against
/// option injection, expected remote failures are returned, not thrown.
/// </summary>
public sealed partial class GitCli
{
    /// <summary>
    /// Commits the working-tree state of exactly <paramref name="paths"/> (additions and deletions) and nothing else: anything
    /// else that is staged stays staged and out of the commit. Cancellation after git created the commit still returns it,
    /// like <see cref="CommitAsync"/>.
    /// </summary>
    /// <param name="alsoCommitted">
    /// Paths that are already staged and no longer exist in the tree or the index (the old side of a staged rename): they
    /// cannot be given to <c>add</c> - git says no path matches - but the commit must take them or it would split the rename.
    /// </param>
    public Task<GitCommit> CommitPathsAsync(
        string workingDirectory,
        IReadOnlyList<string> paths,
        string message,
        IReadOnlyList<string>? alsoCommitted = null,
        CancellationToken ct = default) =>
        CommitPathsAsync(workingDirectory, paths, message, alsoCommitted, noVerify: false, ct);

    public async Task<GitCommit> CommitPathsAsync(
        string workingDirectory,
        IReadOnlyList<string> paths,
        string message,
        IReadOnlyList<string>? alsoCommitted,
        bool noVerify,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (paths.Count == 0)
        {
            throw new ArgumentException("At least one path is required.", nameof(paths));
        }

        var add = Args("--literal-pathspecs", "add", "-A", "--");
        add.AddRange(paths);
        await RunCheckedAsync(workingDirectory, add, ct).ConfigureAwait(false);

        var commit = noVerify
            ? Args("--literal-pathspecs", "commit", "--no-verify", "-F", "-", "--only", "--")
            : Args("--literal-pathspecs", "commit", "-F", "-", "--only", "--");
        commit.AddRange(paths);
        if (alsoCommitted is not null)
        {
            commit.AddRange(alsoCommitted);
        }
        var result = await RunCoreAsync(
                workingDirectory,
                commit,
                new GitRunOptions(),
                null,
                ct,
                standardInput: message,
                keepCompletedResult: true)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw Failure(result, commit);
        }

        return await GetCommitAsync(workingDirectory, "HEAD", CancellationToken.None).ConfigureAwait(false);
    }
}
