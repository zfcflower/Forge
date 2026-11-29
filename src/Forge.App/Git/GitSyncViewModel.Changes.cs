using System.Windows.Input;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>What the dock's one primary button does right now; the state of the branch picks it, never the user.</summary>
internal enum GitPrimary
{
    None,
    Commit,
    Push,
    OpenPullRequest,
    MergePullRequest,
    MarkReady,
    Checks,
}

/// <summary>
/// The dock under the file list: one status line and one primary button whose verb follows the branch — commit while the tree
/// is dirty, then push, then open the pull request, then merge it. Everything else (commit and push, amend, stash, discard,
/// the pull-request menu) sits behind the button's caret. Committing and discarding open in place instead of in a dialog.
/// </summary>
internal sealed partial class GitSyncViewModel
{
    private enum DockMode
    {
        Idle,
        Composing,
        ConfirmingDiscard,
    }

    private IReadOnlyList<GitStatusEntry> changes = [];

    /// <summary>Bumped by every write and every applied full read; a status read that started before the bump is stale.</summary>
    private int changesGeneration;
    private DockMode dockMode;
    private string commitMessage = string.Empty;

    public RelayCommand BeginCommitCommand { get; private set; } = null!;

    public RelayCommand CancelDockCommand { get; private set; } = null!;

    public RelayCommand CommitCommand { get; private set; } = null!;

    public RelayCommand CommitAndPushCommand { get; private set; } = null!;

    public RelayCommand AmendCommand { get; private set; } = null!;

    public RelayCommand StashCommand { get; private set; } = null!;

    public RelayCommand BeginDiscardCommand { get; private set; } = null!;

    public RelayCommand DiscardCommand { get; private set; } = null!;

    private void CreateChangeCommands()
    {
        BeginCommitCommand = new RelayCommand(() => SetDock(DockMode.Composing), () => CanWriteChanges());
        CancelDockCommand = new RelayCommand(() => SetDock(DockMode.Idle), () => dockMode != DockMode.Idle);
        CommitCommand = new RelayCommand(() => Launch(() => CommitAsync(push: false)), CanCommit);
        CommitAndPushCommand = new RelayCommand(() => Launch(() => CommitAsync(push: true)), () => CanCommit() && HasRemote && !IsDetached);
        AmendCommand = new RelayCommand(() => Launch(AmendAsync), CanAmend);
        StashCommand = new RelayCommand(() => Launch(StashAsync), CanWriteChanges);
        BeginDiscardCommand = new RelayCommand(() => SetDock(DockMode.ConfirmingDiscard), CanDiscard);
        DiscardCommand = new RelayCommand(() => Launch(DiscardAsync), () => !busy && dockMode == DockMode.ConfirmingDiscard);
    }

    private IEnumerable<RelayCommand> ChangeCommands =>
    [
        BeginCommitCommand,
        CancelDockCommand,
        CommitCommand,
        CommitAndPushCommand,
        AmendCommand,
        StashCommand,
        BeginDiscardCommand,
        DiscardCommand,
    ];

    // ---------------------------------------------------------------- what the dock shows

    public int ChangedCount => changes.Count;

    public bool HasChanges => changes.Count > 0;

    /// <summary>Files git does not know yet, plus files staged as new: the ones a reset cannot bring back.</summary>
    private int NewFileCount => changes.Count(IsNewFile);

    public string ChangesText => Loc.Instance.Format(GitStrings.ChangesSummary, ChangedCount);

    public bool IsIdle => dockMode == DockMode.Idle;

    public bool IsComposing => dockMode == DockMode.Composing;

    public bool IsConfirmingDiscard => dockMode == DockMode.ConfirmingDiscard;

    public string CommitMessage
    {
        get => commitMessage;
        set
        {
            if (Set(ref commitMessage, value ?? string.Empty))
            {
                CommitCommand.NotifyCanExecuteChanged();
                CommitAndPushCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string CommitButtonText => Loc.Instance.Format(GitStrings.CommitFiles, ChangedCount);

    public string DiscardTitle => Loc.Instance.Format(GitStrings.DiscardTitle, ChangedCount);

    public string DiscardBody => Loc.Instance.Format(GitStrings.DiscardBody, ChangedCount - NewFileCount, NewFileCount);

    /// <summary>The line left of the button: what is dirty, else the pull request, else where the branch stands on the remote.</summary>
    public string IdleReadout
    {
        get
        {
            if (HasChanges)
            {
                return ChangesText;
            }

            return HasPullRequestState
                ? PullRequestLabel + " " + PullRequestNumberText
                : RemoteStateText;
        }
    }

    public GitPrimary PrimaryKind
    {
        get
        {
            if (!gitWrites || !HasRepository || HasOperation || HasUnmergedFiles)
            {
                return GitPrimary.None;
            }

            if (HasChanges)
            {
                return GitPrimary.Commit;
            }

            if (HasRemote && !IsDetached && (!HasUpstream || Ahead > 0))
            {
                return GitPrimary.Push;
            }

            if (CanComposePullRequest)
            {
                return GitPrimary.OpenPullRequest;
            }

            if (CanMergePullRequest && confirm is not null)
            {
                return GitPrimary.MergePullRequest;
            }

            if (CanMarkPullRequestReady)
            {
                return GitPrimary.MarkReady;
            }

            return pullRequestNumber is not null && openChecks is not null ? GitPrimary.Checks : GitPrimary.None;
        }
    }

    public bool HasPrimary => PrimaryKind != GitPrimary.None;

    public string PrimaryLabel => PrimaryKind switch
    {
        GitPrimary.Commit => Loc.Instance[GitStrings.CommitPrimary],
        GitPrimary.Push => HasUpstream ? Loc.Instance.Format(GitStrings.PushPrimary, Ahead) : Loc.Instance[GitStrings.ShipPublish],
        GitPrimary.OpenPullRequest => Loc.Instance[GitStrings.ShipCompose],
        GitPrimary.MergePullRequest => Loc.Instance[GitStrings.ShipMergePullRequest],
        GitPrimary.MarkReady => Loc.Instance[GitStrings.ShipMarkReady],
        GitPrimary.Checks => Loc.Instance[GitStrings.ShipChecks],
        _ => string.Empty,
    };

    /// <summary>The push explains where it lands; the other verbs are their own explanation.</summary>
    public string PrimaryTooltip => PrimaryKind == GitPrimary.Push ? PushTooltip : PrimaryLabel;

    public ICommand? PrimaryCommand => PrimaryKind switch
    {
        GitPrimary.Commit => BeginCommitCommand,
        GitPrimary.Push => PushCommand,
        GitPrimary.OpenPullRequest => ComposePullRequestCommand,
        GitPrimary.MergePullRequest => MergePullRequestCommand,
        GitPrimary.MarkReady => MarkPullRequestReadyCommand,
        GitPrimary.Checks => OpenChecksCommand,
        _ => null,
    };

    /// <summary>The dock exists only for a session that may write: an agent-session tab keeps the readouts, not the verbs.</summary>
    public bool ShowsDock => gitWrites && HasRepository;

    private void RaiseDockTexts()
    {
        OnPropertyChanged(nameof(ChangedCount));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(ChangesText));
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(IsComposing));
        OnPropertyChanged(nameof(IsConfirmingDiscard));
        OnPropertyChanged(nameof(CommitButtonText));
        OnPropertyChanged(nameof(DiscardTitle));
        OnPropertyChanged(nameof(DiscardBody));
        OnPropertyChanged(nameof(IdleReadout));
        OnPropertyChanged(nameof(PrimaryKind));
        OnPropertyChanged(nameof(HasPrimary));
        OnPropertyChanged(nameof(PrimaryLabel));
        OnPropertyChanged(nameof(PrimaryTooltip));
        OnPropertyChanged(nameof(PrimaryCommand));
        OnPropertyChanged(nameof(ShowsDock));
    }

    // ---------------------------------------------------------------- reading the tree

    /// <summary>
    /// Called when files under the worktree changed: re-reads only the status (one cheap git call, no pull-request read) and
    /// applies it when it differs. Skipped while a write or a full read runs; those end with a full read of their own.
    /// </summary>
    public void NotifyWorkingTreeChanged()
    {
        if (disposed || busy || !HasContext || !snapshot.HasRepository)
        {
            return;
        }

        Launch(ReadChangesAsync);
    }

    private async Task ReadChangesAsync()
    {
        var directory = context.WorkingDirectory;
        var generation = changesGeneration;
        IReadOnlyList<GitStatusEntry> read;
        try
        {
            read = await Task.Run(() => git.GetStatusAsync(directory, lifetime.Token), lifetime.Token).ConfigureAwait(true);
        }
        catch (Exception exception) when (IsGitFailure(exception))
        {
            return;
        }

        // A write or a full read that finished while this one was in flight already has the newer answer.
        if (disposed || busy || generation != changesGeneration || !string.Equals(directory, context.WorkingDirectory, StringComparison.Ordinal))
        {
            return;
        }

        ApplyChanges(read);
    }

    private void ApplyChanges(IReadOnlyList<GitStatusEntry> read)
    {
        if (read.SequenceEqual(changes))
        {
            return;
        }

        changes = read;
        if (changes.Count == 0)
        {
            dockMode = DockMode.Idle;
        }

        RaiseTexts();
        NotifyCommands();
    }

    // ---------------------------------------------------------------- the writes

    /// <summary>
    /// Files left unmerged outside a merge or rebase (a conflicted <c>stash pop</c>): committing would mark the conflict
    /// markers resolved, so the dock offers nothing until they are.
    /// </summary>
    private bool HasUnmergedFiles => changes.Any(static entry => entry.Kind == GitStatusKind.Unmerged);

    private bool CanWriteChanges() => gitWrites && CanOperate() && HasChanges && !HasOperation && !HasUnmergedFiles;

    /// <summary>Throwing changes away is a reset to HEAD: with no commit yet there is nothing to reset to.</summary>
    private bool CanDiscard() => CanWriteChanges() && trash is not null && snapshot.Status?.HeadCommit is not null;

    private bool CanCommit() => CanWriteChanges() && dockMode == DockMode.Composing && commitMessage.Trim().Length > 0;

    /// <summary>
    /// Amending rewrites the last commit, so it is offered only while that commit is still local: with ahead = 0 it is
    /// either published or there is nothing of ours to fold into.
    /// </summary>
    private bool CanAmend() => CanWriteChanges() && Ahead > 0;

    private void SetDock(DockMode mode)
    {
        if (dockMode == mode)
        {
            return;
        }

        dockMode = mode;
        RaiseTexts();
        NotifyCommands();
    }

    private void ResetDock()
    {
        commitMessage = string.Empty;
        OnPropertyChanged(nameof(CommitMessage));
        SetDock(DockMode.Idle);
    }

    private async Task CommitAsync(bool push)
    {
        if (busy)
        {
            return;
        }

        var message = commitMessage.Trim();
        var state = current;
        await RunOperationAsync(async (directory, token) =>
            {
                await git.CommitAsync(directory, [], message, token).ConfigureAwait(false);
                return GitRemoteResult.Ok(Loc.Instance[GitStrings.ResultCommitted]);
            })
            .ConfigureAwait(true);

        // Only the worktree that committed continues: if another one was attached meanwhile, its form and its branch are not ours.
        if (!IsCurrent(state) || state.Result.Failure != GitRemoteFailureKind.None)
        {
            return;
        }

        ResetDock();
        if (push)
        {
            await PushAsync().ConfigureAwait(true);
        }
    }

    private async Task AmendAsync() =>
        await RunOperationAsync(async (directory, token) =>
            {
                await git.AmendAsync(directory, token).ConfigureAwait(false);
                return GitRemoteResult.Ok(Loc.Instance[GitStrings.ResultAmended]);
            })
            .ConfigureAwait(true);

    private async Task StashAsync() =>
        await RunOperationAsync(async (directory, token) =>
            {
                await git.StashAsync(directory, token).ConfigureAwait(false);
                return GitRemoteResult.Ok(Loc.Instance[GitStrings.ResultStashed]);
            })
            .ConfigureAwait(true);

    /// <summary>
    /// Throws away every change. New files (untracked, or staged as new) go to the trash first because a reset cannot return
    /// them; tracked files are reset to HEAD afterwards. The status is read again here, not taken from the dock, so what is
    /// discarded is what is on disk now.
    /// </summary>
    private async Task DiscardAsync()
    {
        if (busy || trash is null)
        {
            return;
        }

        var move = trash;
        var state = current;
        await RunOperationAsync(async (directory, token) =>
            {
                var root = await git.GetRepositoryRootAsync(directory, token).ConfigureAwait(false) ?? directory;
                foreach (var entry in await git.GetStatusAsync(directory, token).ConfigureAwait(false))
                {
                    if (IsNewFile(entry))
                    {
                        await move(Path.Combine(root, entry.Path), token).ConfigureAwait(false);
                    }
                }

                await git.ResetToHeadAsync(directory, token).ConfigureAwait(false);
                return GitRemoteResult.Ok(Loc.Instance[GitStrings.ResultDiscarded]);
            })
            .ConfigureAwait(true);
        if (IsCurrent(state) && state.Result.Failure == GitRemoteFailureKind.None)
        {
            ResetDock();
        }
    }

    /// <summary>
    /// A file a reset cannot bring back: untracked, staged as new, or intent-to-add (<c>git add -N</c>: unmodified on the index
    /// side, added on the working-tree side).
    /// </summary>
    private static bool IsNewFile(GitStatusEntry entry) =>
        entry.Kind == GitStatusKind.Untracked
        || entry.IndexStatus == GitEntryStatus.Added
        || entry.WorkTreeStatus == GitEntryStatus.Added;

    // ---------------------------------------------------------------- the caret menu

    private void AddChangeActions()
    {
        // The primary button is the commit while the tree is dirty; pushing the commits already made must stay reachable.
        ShipActions.Add(new ShipActionViewModel(
            "push",
            PushCommand,
            () => PushCommand.CanExecute(null) && (!HasUpstream || Ahead > 0),
            () => HasUpstream ? Loc.Instance.Format(GitStrings.PushPrimary, Ahead) : Loc.Instance[GitStrings.ShipPublish],
            () => PushTooltip));
        ShipActions.Add(new ShipActionViewModel(
            "amend",
            AmendCommand,
            CanAmend,
            () => Loc.Instance[GitStrings.Amend],
            () => !HasChanges ? Loc.Instance[GitStrings.NoChanges] : Ahead > 0 ? string.Empty : Loc.Instance[GitStrings.AmendPublished]));
        ShipActions.Add(new ShipActionViewModel(
            "stash",
            StashCommand,
            CanWriteChanges,
            () => Loc.Instance[GitStrings.Stash],
            () => HasChanges ? string.Empty : Loc.Instance[GitStrings.NoChanges]));
        ShipActions.Add(new ShipActionViewModel(
            "discard",
            BeginDiscardCommand,
            CanDiscard,
            () => Loc.Instance[GitStrings.Discard],
            () => !HasChanges ? Loc.Instance[GitStrings.NoChanges] : trash is null ? Loc.Instance[GitStrings.ShipNoDialog] : string.Empty));
    }
}
