using Forge.Abstractions;
using Forge.Core.Tools;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>
/// Answers the step completion gate (<see cref="IStepChangeProbe"/>) from the app's git layer: whether the session's own work -
/// only its own paths for a root session or a session the user opened under it - holds uncommitted changes right now. The
/// session-to-scope resolution is <see cref="ISessionCommitScopeSource"/>, the same one step commits use, so the gate and
/// the commit always agree on which directory a step belongs to and over which paths it reaches.
/// <para>Answers. <see cref="StepChangeState.NotApplicable"/>: nothing of this step's own can be committed there - a general
/// <c>scratch/</c> session (no worktree of its own), a model-spawned sub-agent session (it shares its parent's worktree and
/// never commits into it), a worktree directory that is gone, or a directory that is not a git repository.
/// <see cref="StepChangeState.Clean"/>: <c>git status</c> is empty, untracked files included (for an owned scope: empty over
/// its own paths, so another session's work never counts). <see cref="StepChangeState.Dirty"/>: it is not; both carry the
/// content fingerprint of what they looked at - only the session's own paths (<c>GitCli.SnapshotOwnedFingerprintAsync</c>,
/// covering both existing files and deleted tracked paths) for an owned scope, or the whole worktree under the shared
/// <see cref="GitSnapshotPolicy.ForDirectory"/> policy for an explicit root scope, so a commit or an edit elsewhere in the
/// shared worktree never moves the fingerprint the reviewed verdict is bound to.
/// <see cref="StepChangeState.Unknown"/>: the worktree could not be resolved or git failed; the gate then refuses
/// the step (fail closed). Expected failures are answers, never exceptions; only cancellation throws, and it propagates.</para>
/// </summary>
internal sealed class GitStepChangeProbe : IStepChangeProbe
{
    private readonly GitCli git;
    private readonly ISessionCommitScopeSource scopes;

    /// <param name="git">The git wrapper every command goes through.</param>
    /// <param name="scopes">Session id to the worktree its steps live in and the paths that are its own.</param>
    public GitStepChangeProbe(GitCli git, ISessionCommitScopeSource scopes)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(scopes);
        this.git = git;
        this.scopes = scopes;
    }

    /// <param name="sessionId">The session whose worktree the step belongs to.</param>
    /// <param name="workingDirectory">
    /// The calling session's own directory. Not read here: the worktree comes from the session itself, and a session without one
    /// is not applicable anyway (a general session lives in the shared general repository, which its steps never commit into).
    /// </param>
    /// <param name="ct">Cancels the git call; a cancellation throws instead of answering.</param>
    public async Task<StepChangeProbe> ProbeAsync(string sessionId, string workingDirectory, CancellationToken ct)
    {
        SessionCommitScope scope;
        try
        {
            scope = string.IsNullOrWhiteSpace(sessionId)
                ? SessionCommitScope.None(SessionCommitScopeSource.UnknownSessionReason)
                : await scopes.ResolveAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return new StepChangeProbe(StepChangeState.Unknown, "Could not look up the session's worktree: " + exception.Message);
        }

        if (!scope.IsCommittable)
        {
            return new StepChangeProbe(StepChangeState.NotApplicable, scope.Reason ?? SessionCommitScopeSource.NoWorktreeReason);
        }

        var directory = scope.WorktreePath;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return new StepChangeProbe(StepChangeState.NotApplicable, SessionCommitScopeSource.NoWorktreeReason);
        }

        try
        {
            directory = Path.GetFullPath(directory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new StepChangeProbe(StepChangeState.Unknown, "The session's worktree path is not valid: " + exception.Message);
        }

        if (!Directory.Exists(directory))
        {
            return new StepChangeProbe(StepChangeState.NotApplicable, "The session's worktree no longer exists.");
        }

        var owned = scope.Kind == SessionCommitScopeKind.Own;
        var paths = scope.Paths ?? [];
        try
        {
            // A directory that is not a repository would make `git status` fail with git's own fatal line; it is a session
            // whose steps are never committed, so it answers "not applicable" rather than an unreadable git failure.
            if (!await git.IsRepositoryAsync(directory, ct).ConfigureAwait(false))
            {
                return new StepChangeProbe(StepChangeState.NotApplicable, "The session's worktree is not a git repository.");
            }

            var changes = owned
                ? await git.GetStatusAsync(directory, paths, ct).ConfigureAwait(false)
                : await git.GetStatusAsync(directory, includeUntracked: true, ct).ConfigureAwait(false);

            // The content fingerprint of what this session may commit, from a temporary index: the user's index, HEAD and refs
            // stay untouched.
            string? tree = null;
            try
            {
                tree = owned
                    ? await git.SnapshotOwnedFingerprintAsync(directory, paths, changes, ct).ConfigureAwait(false)
                    : await git.SnapshotTreeAsync(
                        directory,
                        GitSnapshotPolicy.ForDirectory(directory),
                        ct).ConfigureAwait(false);
            }
            catch (Exception snapshotFailure) when (IsExpected(snapshotFailure))
            {
                // A snapshot that fails (a locked or over-long untracked file) leaves the fingerprint out instead of
                // making the whole answer Unknown: a step that needs no fingerprint (nothing changed) must not get stuck
                // on it, and a verdict without one is simply never accepted by the gate.
            }

            var where = owned ? "of the session's own paths" : "in the worktree";
            return changes.Count == 0
                ? new StepChangeProbe(StepChangeState.Clean, Tree: tree)
                : new StepChangeProbe(
                    StepChangeState.Dirty,
                    changes.Count == 1
                        ? "1 uncommitted change " + where + "."
                        : changes.Count + " uncommitted changes " + where + ".",
                    tree);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return new StepChangeProbe(StepChangeState.Unknown, "Could not read the git status of the session's worktree: " + exception.Message);
        }
    }

    /// <summary>Everything except cancellation and process-fatal errors is an expected failure of the environment.</summary>
    private static bool IsExpected(Exception exception) =>
        exception is not (OperationCanceledException or OutOfMemoryException);
}
