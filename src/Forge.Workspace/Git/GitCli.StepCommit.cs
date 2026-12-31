using Forge.Logging;

namespace Forge.Workspace;

/// <summary>
/// The exact-path commit a finished TODO step runs: stages and commits only the delta paths its work window proved,
/// never whatever happens to be dirty in the worktree. The real index file is snapshotted byte-for-byte before staging
/// and restored whenever the commit did not land, so a refused step commit leaves the user's staged work untouched.
/// </summary>
public sealed partial class GitCli
{
    /// <summary>
    /// Commits exactly <paramref name="paths"/> (literal filenames, additions and deletions included) with
    /// <paramref name="message"/> as the whole message and <c>--no-verify</c> so the host commit never runs the user's
    /// hooks. Returns the new commit sha, or null for an empty path set, an unmerged index, a git refusal before HEAD moved,
    /// or a commit that was not the one this call asked for; a timeout before the commit throws <see cref="GitException"/>.
    /// </summary>
    public async Task<string?> TryCommitPathsExactAsync(
        string workingDirectory,
        IReadOnlyList<string> paths,
        string message,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return null;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        var unmerged = await RunAsync(workingDirectory, Args("ls-files", "-u"), ct).ConfigureAwait(false);
        if (!unmerged.Success || unmerged.StandardOutput.Length > 0)
        {
            if (unmerged.TimedOut)
            {
                throw Failure(unmerged, Args("ls-files", "-u"));
            }

            return null;
        }

        var indexPath = await ResolveIndexPathAsync(workingDirectory, ct).ConfigureAwait(false);
        if (indexPath is null)
        {
            return null;
        }

        var beforeHead = await RevParseAsync(workingDirectory, "HEAD", ct).ConfigureAwait(false);
        byte[]? savedIndex = null;
        try
        {
            if (File.Exists(indexPath))
            {
                savedIndex = await File.ReadAllBytesAsync(indexPath, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("git", $"could not snapshot the index '{indexPath}' before a step commit: {exception.Message}");
            return null;
        }

        var restoreIndex = () => RestoreIndex(indexPath, savedIndex);
        try
        {
            var addArgs = Args("--literal-pathspecs", "add", "-A", "--");
            addArgs.AddRange(paths);
            var added = await RunAsync(workingDirectory, addArgs, ct).ConfigureAwait(false);
            if (!added.Success)
            {
                restoreIndex();
                if (added.TimedOut)
                {
                    throw Failure(added, addArgs);
                }

                return null;
            }

            var diffArgs = Args("--literal-pathspecs", "diff", "--cached", "--quiet", "--");
            diffArgs.AddRange(paths);
            var staged = await RunAsync(workingDirectory, diffArgs, ct).ConfigureAwait(false);
            if (staged.TimedOut)
            {
                restoreIndex();
                throw Failure(staged, diffArgs);
            }

            if (staged.ExitCode == 0)
            {
                // The named paths had nothing to commit (another commit or the worktree already matched).
                restoreIndex();
                return null;
            }

            if (staged.ExitCode != 1)
            {
                restoreIndex();
                return null;
            }

            var commitArgs = Args("--literal-pathspecs", "commit", "--no-verify", "--only", "-F", "-", "--");
            commitArgs.AddRange(paths);
            var committed = await RunCoreAsync(
                    workingDirectory,
                    commitArgs,
                    new GitRunOptions(),
                    null,
                    ct,
                    standardInput: message,
                    keepCompletedResult: true)
                .ConfigureAwait(false);

            var head = await RevParseAsync(workingDirectory, "HEAD", CancellationToken.None).ConfigureAwait(false);
            if (committed.Success)
            {
                return head;
            }

            if (head is not null && !string.Equals(head, beforeHead, StringComparison.Ordinal))
            {
                if (await IsOurCommitAsync(workingDirectory, head, beforeHead, message, paths).ConfigureAwait(false))
                {
                    return head;
                }

                // Another writer moved HEAD: restoring the index would stage a reversal of that commit, so keep it.
                return null;
            }

            restoreIndex();
            if (committed.TimedOut)
            {
                throw Failure(committed, commitArgs);
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            var cancelledHead = await RevParseAsync(workingDirectory, "HEAD", CancellationToken.None).ConfigureAwait(false);
            if (string.Equals(cancelledHead, beforeHead, StringComparison.Ordinal))
            {
                restoreIndex();
            }
            else if (cancelledHead is not null
                     && await IsOurCommitAsync(workingDirectory, cancelledHead, beforeHead, message, paths).ConfigureAwait(false))
            {
                // The cancellation killed git after our commit was written: the commit exists and is reported.
                return cancelledHead;
            }

            throw;
        }
    }

    private async Task<bool> IsOurCommitAsync(
        string workingDirectory,
        string head,
        string? beforeHead,
        string message,
        IReadOnlyList<string> paths)
    {
        var parentArgs = Args("rev-parse", "--verify", "--quiet", "--end-of-options", head + "^");
        var parent = await RunAsync(workingDirectory, parentArgs, CancellationToken.None).ConfigureAwait(false);
        var parentSha = parent.Success ? parent.StandardOutput.Trim() : null;
        if (!string.Equals(parentSha ?? string.Empty, beforeHead ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        var bodyArgs = Args("log", "-1", "--format=%B", "--end-of-options", head, "--");
        var body = await RunAsync(workingDirectory, bodyArgs, CancellationToken.None).ConfigureAwait(false);
        if (!body.Success || !string.Equals(body.StandardOutput.Trim(), message.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        var touchedArgs = Args("--literal-pathspecs", "diff-tree", "--quiet", "-r", "--root", "--end-of-options", head, "--");
        touchedArgs.AddRange(paths);
        var touched = await RunAsync(workingDirectory, touchedArgs, CancellationToken.None).ConfigureAwait(false);
        return touched.ExitCode == 1 && string.IsNullOrEmpty(touched.StandardError);
    }

    private static void RestoreIndex(string indexPath, byte[]? saved)
    {
        try
        {
            if (saved is null)
            {
                File.Delete(indexPath);
            }
            else
            {
                File.WriteAllBytes(indexPath, saved);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("git", $"could not restore the index '{indexPath}' after a refused step commit: {exception.Message}");
        }
    }
}
