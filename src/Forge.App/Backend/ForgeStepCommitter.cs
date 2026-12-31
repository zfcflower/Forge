using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.Backend;

/// <summary>
/// Commits one finished TODO step into the session's own worktree (forge-app spec, Loc.Instance["git.settings.stepCommits"]). It serves both callers of
/// the contract: the <c>todo</c> tool (through <c>AgentHostOptions.StepCommitter</c>, when the agent marks an item done)
/// and the TODO panel (when the user ticks an item or presses "Retry commit").
/// <para>Outcome rules, in order. <see cref="StepCommitOutcome.Skipped"/>: the <c>gitStepCommits</c> preference is off,
/// the session is not committable by its scope (a model-spawned sub-agent - it shares its parent's worktree, so the parent's
/// own steps own those changes - or no worktree of its own: general <c>scratch/</c> sessions live inside the shared general
/// repository and must never be committed into), the worktree directory is gone, or it is not a git repository. Root sessions
/// and sessions opened by the user under a root commit by their own paths only, path-limited, so pre-existing WIP and another
/// session's work in the same worktree are neither swept into a step nor able to trigger one. Both a commit attempt and the
/// status read behind it use that same path set, so the two never disagree.
/// <see cref="StepCommitOutcome.NoChanges"/>: <c>git status</c> (untracked files included) is empty, so no empty commit is
/// made. <see cref="StepCommitOutcome.Failed"/>: a merge, rebase, cherry-pick or revert is in progress, HEAD is detached,
/// or git refused the commit (a hook failed, no identity, ...); the reason is the tail of git's stderr. Otherwise
/// <see cref="StepCommitOutcome.Committed"/>: those own paths are committed, path-limited - only an explicit
/// <see cref="SessionCommitScopeKind.Root"/> scope commits everything uncommitted, untracked files included - with the
/// item's commit subject (title when absent; first non-blank line, trimmed) and, after a blank line, its summary.
/// The verification text is never part of the message.</para>
/// <para>Persistence: the outcome is stored through <see cref="ITodoStore.SetCommitResultAsync"/> before returning -
/// <c>(id, sha, null)</c> on a commit, <c>(id, null, reason)</c> on a failure. <c>NoChanges</c> and <c>Skipped</c> only
/// clear an earlier failure (<c>(id, null, null)</c>), and only when the stored item still carries one, so a recorded
/// commit id is never wiped. A store that cannot persist is traced and does not change the returned result.</para>
/// <para>Failures: when git refuses or the commit otherwise fails, the index is reset to HEAD (a mixed <c>git reset</c>,
/// working tree files untouched), so the rejected changes show up as unstaged again and neither the next retry nor the
/// status display inherits a half-staged index; a reset that fails is traced only.</para>
/// <para>Late cancellation: the HEAD of the worktree is read before the commit, and a cancellation that kills git after
/// the commit object and ref were written (a slow <c>post-commit</c> hook) re-reads HEAD; when it moved, the new sha is
/// persisted and reported as <see cref="StepCommitOutcome.Committed"/>, so a commit that exists is never lost. A
/// cancellation before any commit could exist is rethrown.</para>
/// <para>Concurrency: commits to the same worktree are serialized by a per-path gate held from the status read to the
/// persisted result, so the agent and the user ticking two items at once cannot interleave <c>add</c> and <c>commit</c>
/// (the second one then sees <c>NoChanges</c>). Expected failures are results, never exceptions; only cancellation
/// throws, except the late cancellation above that is recovered into a result. Every git call is asynchronous and runs on
/// whatever thread the caller is on, so callers off the UI thread keep the UI free.</para>
/// </summary>
internal sealed class ForgeStepCommitter : IStepCommitter
{
    /// <summary>Longest failure text kept on a TODO row; git's hook output is cut to its tail.</summary>
    internal const int MaxFailureCharacters = 800;

    /// <summary>Subject used when an item has neither a commit subject nor a title.</summary>
    internal const string FallbackSubject = "Complete step";

    private const int ShortCommitLength = 7;

    private readonly GitCli git;
    private readonly ITodoStore store;
    private readonly ISessionCommitScopeSource scopes;
    private readonly ITurnCheckpointStore checkpoints;
    private readonly Func<bool> isEnabled;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="git">The git wrapper every command goes through.</param>
    /// <param name="store">Where the outcome is recorded.</param>
    /// <param name="scopes">Session id to the worktree it may commit into and the paths of it that are its own.</param>
    /// <param name="checkpoints">The write journal a committed path is released from, so it does not veto a later commit.</param>
    /// <param name="isEnabled">Reads the <c>gitStepCommits</c> preference at the start of every commit.</param>
    public ForgeStepCommitter(
        GitCli git,
        ITodoStore store,
        ISessionCommitScopeSource scopes,
        ITurnCheckpointStore checkpoints,
        Func<bool> isEnabled)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(checkpoints);
        ArgumentNullException.ThrowIfNull(isEnabled);
        this.git = git;
        this.store = store;
        this.scopes = scopes;
        this.checkpoints = checkpoints;
        this.isEnabled = isEnabled;
    }

    public async Task<StepCommitResult> CommitStepAsync(TodoItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        var result = await CommitCoreAsync(item, ct).ConfigureAwait(false);
        if (result.Outcome == StepCommitOutcome.Skipped)
        {
            await TryRecordSkippedChangesAsync(item, ct).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<StepCommitResult> CommitCoreAsync(TodoItem item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!isEnabled())
        {
            return await NothingToCommitAsync(item, StepCommitOutcome.Skipped, "Step commits are switched off.", ct).ConfigureAwait(false);
        }

        SessionCommitScope scope;
        try
        {
            scope = string.IsNullOrWhiteSpace(item.SessionId)
                ? SessionCommitScope.None(ForgeSessionCommitScopeSource.UnknownSessionReason)
                : await scopes.ResolveAsync(item.SessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return await FailAsync(item, "Could not look up the session's worktree: " + exception.Message).ConfigureAwait(false);
        }

        if (!scope.IsCommittable)
        {
            return await NothingToCommitAsync(
                    item,
                    StepCommitOutcome.Skipped,
                    scope.Reason ?? ForgeSessionCommitScopeSource.NoWorktreeReason,
                    ct)
                .ConfigureAwait(false);
        }

        var directory = scope.WorktreePath;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return await NothingToCommitAsync(
                    item,
                    StepCommitOutcome.Skipped,
                    ForgeSessionCommitScopeSource.NoWorktreeReason,
                    ct)
                .ConfigureAwait(false);
        }

        string key;
        try
        {
            directory = Path.GetFullPath(directory);
            key = Path.TrimEndingDirectorySeparator(directory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return await NothingToCommitAsync(item, StepCommitOutcome.Skipped, "The session's worktree path is not valid.", ct).ConfigureAwait(false);
        }

        if (!Directory.Exists(directory))
        {
            return await NothingToCommitAsync(item, StepCommitOutcome.Skipped, "The session's worktree no longer exists.", ct).ConfigureAwait(false);
        }

        StepCommitResult result;
        var gate = gates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            result = await CommitLockedAsync(item, scope, directory, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        return result;
    }

    internal static string BuildMessage(TodoItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return FirstLine(item.CommitSubject) ?? FirstLine(item.Title) ?? FallbackSubject;
    }

    /// <summary>The first non-blank line of <paramref name="text"/>, trimmed; null when there is none.</summary>
    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return null;
    }

    private async Task<StepCommitResult> CommitLockedAsync(TodoItem item, SessionCommitScope scope, string directory, CancellationToken ct)
    {
        // Only a commit attempt can leave staged content behind (the commit stages exactly what it commits: `git add -A`
        // over the whole worktree for a root scope, over the step's own paths otherwise); a failure earlier in the rule
        // chain must not unstage changes the user had staged before the step.
        var commitAttempted = false;

        // The paths this step may commit: the session's own paths when scoped, otherwise the whole worktree (explicit root
        // scope), narrowed to the ones that actually differ right now - `git add` refuses a path that matches nothing.
        var paths = new List<string>();
        var alsoCommitted = new List<string>();
        try
        {
            if (!await git.IsRepositoryAsync(directory, ct).ConfigureAwait(false))
            {
                return await NothingToCommitAsync(
                        item,
                        StepCommitOutcome.Skipped,
                        "The session's worktree is not a git repository.",
                        ct)
                    .ConfigureAwait(false);
            }

            IReadOnlyList<GitStatusEntry> changes;
            IReadOnlyList<string> landed;
            if (scope.Kind == SessionCommitScopeKind.Own)
            {
                changes = await git.GetStatusAsync(directory, scope.Paths ?? [], ct).ConfigureAwait(false);
                var commitPaths = GitCli.CommitPathsOf(changes);
                paths.AddRange(commitPaths.Paths);
                alsoCommitted.AddRange(commitPaths.AlsoCommitted);
                landed = [.. paths, .. alsoCommitted];
            }
            else
            {
                changes = await git.GetStatusAsync(directory, includeUntracked: true, ct).ConfigureAwait(false);
                landed = [.. changes.Select(static change => change.Path)];
            }

            if (changes.Count == 0)
            {
                return await NothingToCommitAsync(item, StepCommitOutcome.NoChanges, "No uncommitted changes to commit.", ct).ConfigureAwait(false);
            }

            var operation = await git.GetConflictStateAsync(directory, ct).ConfigureAwait(false);
            if (operation.InProgress)
            {
                await TryRecordChangeFallbackAsync(item.Id, changes).ConfigureAwait(false);
                return await FailAsync(
                        item,
                        $"A {OperationName(operation.Operation)} is in progress in the worktree; finish or abort it, then retry the commit.")
                    .ConfigureAwait(false);
            }

            var branch = await git.GetBranchStatusAsync(directory, ct).ConfigureAwait(false);
            if (branch.IsDetached)
            {
                await TryRecordChangeFallbackAsync(item.Id, changes).ConfigureAwait(false);
                return await FailAsync(item, "HEAD is detached; check out a branch for the step to land on, then retry the commit.").ConfigureAwait(false);
            }

            // Remember where HEAD was: a cancellation that kills git after the commit object and the ref were written (a
            // slow post-commit hook) is recognized by the new HEAD, so the commit that exists is not lost.
            var previousHead = branch.HeadCommit ?? await git.RevParseAsync(directory, "HEAD", ct).ConfigureAwait(false);
            commitAttempted = true;
            GitCommit commit;
            try
            {
                commit = paths.Count > 0
                    ? await git.CommitPathsAsync(directory, paths, BuildMessage(item), alsoCommitted, noVerify: true, ct).ConfigureAwait(false)
                    : await git.CommitAsync(directory, [], BuildMessage(item), noVerify: true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!string.IsNullOrWhiteSpace(previousHead))
            {
                var head = await ReadHeadAsync(directory).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(head) || string.Equals(head, previousHead, StringComparison.Ordinal))
                {
                    // No commit of this step landed (for example the cancellation hit git add), so the cancellation stands.
                    throw;
                }

                // The commit exists from here on: record it even though the caller's turn is cancelled.
                await PersistAsync(item.Id, head, null, CancellationToken.None).ConfigureAwait(false);
                await ReleaseCommittedClaimsAsync(directory, landed).ConfigureAwait(false);
                return new StepCommitResult(StepCommitOutcome.Committed, head, CommittedMessage(item, head, null));
            }

            // The commit exists from here on: record it even if the caller's turn is cancelled a moment later.
            await PersistAsync(item.Id, commit.Id, null, CancellationToken.None).ConfigureAwait(false);
            await ReleaseCommittedClaimsAsync(directory, landed).ConfigureAwait(false);
            return new StepCommitResult(StepCommitOutcome.Committed, commit.Id, CommittedMessage(item, commit.Id, FirstLine(commit.Subject)));
        }
        catch (GitException exception)
        {
            if (commitAttempted)
            {
                await UnstageAsync(directory, [.. paths, .. alsoCommitted]).ConfigureAwait(false);
            }

            await TryRecordChangePathsFallbackAsync(item.Id, paths).ConfigureAwait(false);
            return await FailAsync(item, "git commit failed: " + FailureText(exception)).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            if (commitAttempted)
            {
                await UnstageAsync(directory, [.. paths, .. alsoCommitted]).ConfigureAwait(false);
            }

            await TryRecordChangePathsFallbackAsync(item.Id, paths).ConfigureAwait(false);
            return await FailAsync(item, "The step could not be committed: " + exception.Message).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Drops the write journal's claims over the paths this commit landed: a committed path must not veto a later step
    /// commit of a session that edits it again. A journal that cannot be written costs attribution, never the commit.
    /// </summary>
    private async Task ReleaseCommittedClaimsAsync(string directory, IReadOnlyList<string> landed)
    {
        if (landed.Count == 0)
        {
            return;
        }

        try
        {
            await checkpoints.ReleaseWrittenPathsAsync(directory, landed, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("commit", $"the write journal kept its claims over the paths {directory} just committed: {exception.Message}");
        }
    }

    private async Task TryRecordSkippedChangesAsync(TodoItem item, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(item.SessionId))
        {
            return;
        }

        try
        {
            var scope = await scopes.ResolveAsync(item.SessionId, ct).ConfigureAwait(false);
            if (!scope.IsCommittable
                || string.IsNullOrWhiteSpace(scope.WorktreePath)
                || !Directory.Exists(scope.WorktreePath)
                || !await git.IsRepositoryAsync(scope.WorktreePath, ct).ConfigureAwait(false))
            {
                return;
            }

            var changes = scope.Kind == SessionCommitScopeKind.Own
                ? await git.GetStatusAsync(scope.WorktreePath, scope.Paths ?? [], ct).ConfigureAwait(false)
                : await git.GetStatusAsync(scope.WorktreePath, includeUntracked: true, ct).ConfigureAwait(false);
            var paths = GitCli.CommitPathsOf(changes).Paths;
            if (paths.Count > 0)
            {
                await TryRecordChangePathsFallbackAsync(item.Id, paths).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            ForgeLog.Warn("step-commit", $"could not record the changed paths of skipped step '{item.Id}': {exception.Message}");
        }
    }

    private async Task TryRecordChangeFallbackAsync(string itemId, IReadOnlyList<GitStatusEntry> changes)
    {
        var changedPaths = new List<string>(changes.Count);
        for (var i = 0; i < changes.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(changes[i].Path))
            {
                changedPaths.Add(changes[i].Path);
            }
        }

        await TryRecordChangePathsFallbackAsync(itemId, changedPaths).ConfigureAwait(false);
    }

    private async Task TryRecordChangePathsFallbackAsync(string itemId, IReadOnlyList<string> changedPaths)
    {
        if (changedPaths.Count == 0)
        {
            return;
        }

        try
        {
            for (var i = 0; i < changedPaths.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(changedPaths[i]))
                {
                    await store.AppendArtifactAsync(itemId, new TodoArtifact(TodoArtifactKind.Change, changedPaths[i]), CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch (NotSupportedException)
        {
            // Minimal test doubles without artifact persistence simply skip change fallback.
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            ForgeLog.Warn("step-commit", $"could not record change artifact fallback for step '{itemId}': {exception.Message}");
        }
    }

    /// <summary>The result text of a commit: short sha and the subject (the item title when git's subject was not read).</summary>
    private static string CommittedMessage(TodoItem item, string commitId, string? subject)
    {
        var shortId = commitId.Length > ShortCommitLength ? commitId[..ShortCommitLength] : commitId;
        return $"Committed {shortId}: {subject ?? FirstLine(item.Title) ?? FallbackSubject}";
    }

    /// <summary>
    /// HEAD after a cancelled commit, read without the cancelled token; null when it cannot be read (the caller then
    /// treats the cancellation as having landed before the commit).
    /// </summary>
    private async Task<string?> ReadHeadAsync(string directory)
    {
        try
        {
            return await git.RevParseAsync(directory, "HEAD", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            ForgeLog.Warn("step-commit", $"could not re-read HEAD in '{directory}' after a cancelled commit: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Puts back what a refused commit staged: the given paths only when the commit was path-scoped (another session's staged
    /// work and the user's own staged files keep their state), the whole index when the commit was the whole tree. Both are a
    /// mixed reset, so working-tree files stay as they are. Best effort: a failure is only traced.
    /// </summary>
    private async Task UnstageAsync(string directory, IReadOnlyList<string> paths)
    {
        try
        {
            if (paths.Count > 0)
            {
                await git.ResetPathsAsync(directory, paths, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var result = await git.RunAsync(directory, ["reset", "-q"], CancellationToken.None).ConfigureAwait(false);
            if (!result.Success)
            {
                ForgeLog.Warn("step-commit", $"could not unstage '{directory}' (git reset -q exited {result.ExitCode}): {result.StandardError.Trim()}");
            }
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            ForgeLog.Warn("step-commit", $"could not unstage '{directory}' after a failed commit: {exception.Message}");
        }
    }

    /// <summary><see cref="StepCommitOutcome.NoChanges"/> or <see cref="StepCommitOutcome.Skipped"/>: clears a recorded failure, nothing else.</summary>
    private async Task<StepCommitResult> NothingToCommitAsync(TodoItem item, StepCommitOutcome outcome, string message, CancellationToken ct)
    {
        if (await HasRecordedFailureAsync(item, ct).ConfigureAwait(false))
        {
            await PersistAsync(item.Id, null, null, ct).ConfigureAwait(false);
        }

        return new StepCommitResult(outcome, null, message);
    }

    private async Task<StepCommitResult> FailAsync(TodoItem item, string reason)
    {
        await PersistAsync(item.Id, null, reason, CancellationToken.None).ConfigureAwait(false);
        ForgeLog.Warn("step-commit", $"step commit failed for '{item.Id}': {reason}");
        ForgeNotificationCenter.Current.Notify(
            ForgeNotificationLevel.Error,
            new LocText("notifications.title.stepCommitFailed"),
            LocText.Literal(reason),
            "step-commit:" + item.Id);
        return new StepCommitResult(StepCommitOutcome.Failed, null, reason);
    }

    /// <summary>
    /// Whether the stored item still carries a failure. The given snapshot can be stale (a retry clicked while the agent
    /// committed the same step), so the store is read again; if it cannot be read, the snapshot decides.
    /// </summary>
    private async Task<bool> HasRecordedFailureAsync(TodoItem item, CancellationToken ct)
    {
        try
        {
            var items = await store.ListAsync(item.SessionId, ct).ConfigureAwait(false);
            foreach (var stored in items)
            {
                if (string.Equals(stored.Id, item.Id, StringComparison.Ordinal))
                {
                    return stored.CommitError is not null;
                }
            }
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            ForgeLog.Warn("step-commit", $"could not re-read the checklist of '{item.SessionId}': {exception.Message}");
        }

        return item.CommitError is not null;
    }

    private async Task PersistAsync(string id, string? commitId, string? commitError, CancellationToken ct)
    {
        try
        {
            await store.SetCommitResultAsync(id, commitId, commitError, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            ForgeLog.Warn("step-commit", $"could not record the commit result of '{id}': {exception.Message}");
        }
    }

    /// <summary>The tail of git's stderr (a hook prints its verdict last), bounded; falls back to the exit code.</summary>
    private static string FailureText(GitException exception)
    {
        var text = exception.StandardError.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (text.Length == 0)
        {
            return exception.Message.EndsWith("timed out.", StringComparison.Ordinal)
                ? "the command timed out."
                : $"git exited with code {exception.ExitCode} and no message.";
        }

        return text.Length <= MaxFailureCharacters ? text : "…" + text[^MaxFailureCharacters..].TrimStart();
    }

    private static string OperationName(GitOperationKind operation) => operation switch
    {
        GitOperationKind.Rebase => "rebase",
        GitOperationKind.Merge => "merge",
        GitOperationKind.CherryPick => "cherry-pick",
        GitOperationKind.Revert => "revert",
        _ => "git operation",
    };

    /// <summary>Everything except cancellation and process-fatal errors is an expected failure of the environment.</summary>
    private static bool IsExpected(Exception exception) =>
        exception is not (OperationCanceledException or OutOfMemoryException);
}

