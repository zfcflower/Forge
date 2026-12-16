using Forge.App.Workbench;
using Forge.Workspace;

namespace Forge.App.ViewModels;

/// <summary>
/// The half of the changes document that outlives the window (<c>forge-app-ui/R11</c>): which comparison base and which range it
/// was showing in a worktree, kept in <c>ui_state</c> per worktree.
/// <para>Why the range is part of it: the panel is one surface showing different comparisons, and a reader who was reviewing one
/// commit against another base finds the working tree again on every restart otherwise. Why the state names what it needs to
/// rebuild the scope rather than an index into a list: the commit list is only read when the picker opens, and a turn number
/// only means something to the session that recorded it.</para>
/// </summary>
internal sealed partial class ChangesViewModel
{
    private ChangesStateStore? states;
    private int stateGeneration;

    /// <summary>
    /// Set once the reader picked a range or a base: coming back to a saved state must never overrule a choice made while that
    /// state was still being read, whichever half of the comparison the choice touched.
    /// </summary>
    private bool readerMoved;

    /// <summary>True only while a saved state is being applied, so applying it does not read as the reader moving.</summary>
    private bool applyingState;

    /// <summary>
    /// Reads what this worktree was left showing and applies it. A state naming a commit that no longer exists is not an error
    /// here: the commit scope goes through the ordinary load, which answers a vanished commit the same way it answers one that was
    /// rebased away while the panel was open (<c>forge-app-ui/R6</c>).
    /// </summary>
    private void RestoreState(string workDirectory)
    {
        if (states is null || workDirectory.Length == 0)
        {
            return;
        }

        readerMoved = false;
        var generation = Interlocked.Increment(ref stateGeneration);
        _ = RestoreStateAsync(workDirectory, generation);
    }

    private async Task RestoreStateAsync(string workDirectory, int generation)
    {
        if (states is not { } store)
        {
            return;
        }

        var state = await store.ReadAsync(workDirectory, CancellationToken.None).ConfigureAwait(true);
        if (state is null || generation != Volatile.Read(ref stateGeneration) || readerMoved)
        {
            return;
        }

        if (!MayApplyState(readerMoved, scope, Volatile.Read(ref selectedCommit)))
        {
            return;
        }

        picker.Preselect(state.BaseRef);

        // The base has to exist before a scope is applied: a scope load does not read the branch list, and cancelling the load
        // that would have read it (the one an attach starts) leaves the comparison with no base at all.
        await picker.LoadAsync(workDirectory, skipCurrentBranch: true, CancellationToken.None).ConfigureAwait(true);
        if (generation != Volatile.Read(ref stateGeneration) || readerMoved)
        {
            return;
        }

        applyingState = true;
        try
        {
            await ApplyStateAsync(state).ConfigureAwait(true);
        }
        finally
        {
            applyingState = false;
        }

        // A branch read that was in flight when this state arrived can land after it and put the default base back: the base the
        // worktree was left on is the one to show, so it is stated once more, after everything this restore started.
        if (!readerMoved)
        {
            picker.Preselect(state.BaseRef);
        }
    }

    /// <summary>
    /// Whether a saved state may still fill the document in: nothing has been chosen, so a document still on the panel's
    /// own default range (uncommitted or the clean-tree fallback) with no commit and no base move of the reader's own is
    /// the untouched document. Anything else means the reader got there first, and a state read in the background must
    /// not take their choice back.
    /// </summary>
    internal static bool MayApplyState(bool readerMoved, ChangeScope scope, CommitChoiceViewModel? commit) =>
        !readerMoved && scope is ChangeScope.Uncommitted or ChangeScope.All && commit is null;

    /// <summary>Applies the range half of a saved state; the base is already selected by then.</summary>
    private async Task ApplyStateAsync(ChangesState state)
    {
        switch (state.Scope)
        {
            case ChangesState.ScopeUncommitted:
                SetScope(ChangeScope.Uncommitted);
                break;
            case ChangesState.ScopeCommit when state.Commit is { } commit:
                SelectCommit(new CommitChoiceViewModel(
                    new GitCommitInfo(
                        commit.Sha,
                        commit.Sha[..Math.Min(7, commit.Sha.Length)],
                        commit.Subject,
                        DateTimeOffset.MinValue,
                        commit.ParentSha is { } parent ? [parent] : []),
                    SelectCommit));
                break;
            case ChangesState.ScopeTurn when state.TurnSession is { Length: > 0 } session
                && string.Equals(session, context.SessionId, StringComparison.Ordinal):
                // The turn list is read by the load itself, so the row to select exists only after one.
                await LoadAsync(CancellationToken.None).ConfigureAwait(true);
                if (Turns.FirstOrDefault(turn => turn.Turn == state.Turn) is { } restored)
                {
                    SelectTurn(restored);
                }

                break;
            case ChangesState.ScopeAll:
                SetScope(ChangeScope.All);
                break;
        }
    }

    /// <summary>Marks that the reader touched the comparison, unless a saved state is doing the touching.</summary>
    private void MarkReaderMoved()
    {
        if (!applyingState)
        {
            readerMoved = true;
        }
    }

    /// <summary>Writes what the document is showing now, for the worktree it is showing it in.</summary>
    private void SaveState()
    {
        if (states is null || context.WorkingDirectory.Length == 0)
        {
            return;
        }

        _ = states.WriteAsync(context.WorkingDirectory, CurrentState(), CancellationToken.None);
    }

    /// <summary>
    /// The state a restart would come back to: the base, and — when the range is the reader's own — the range with
    /// whatever it needs to be rebuilt. A document still on the panel's default range records no range
    /// (<see cref="ChangesState.ScopeAuto"/>): which default that is depends on the tree it comes back to.
    /// </summary>
    private ChangesState CurrentState()
    {
        var state = new ChangesState { BaseRef = picker.SelectedBranch?.RefName };
        if (!scopeChosen)
        {
            state.Scope = ChangesState.ScopeAuto;
            return state;
        }

        switch (scope)
        {
            case ChangeScope.All:
                state.Scope = ChangesState.ScopeAll;
                break;
            case ChangeScope.Uncommitted:
                state.Scope = ChangesState.ScopeUncommitted;
                break;
            case ChangeScope.Commit when Volatile.Read(ref selectedCommit) is { } commit:
                state.Scope = ChangesState.ScopeCommit;
                state.Commit = new ChangesState.StoredCommit(commit.Sha, commit.Subject, commit.ParentSha);
                break;
            case ChangeScope.ByTurn when selectedTurn is { } turn:
                state.Scope = ChangesState.ScopeTurn;
                state.TurnSession = context.SessionId;
                state.Turn = turn.Turn;
                break;
            default:
                state.Scope = ChangesState.ScopeUncommitted;
                break;
        }

        return state;
    }
}
