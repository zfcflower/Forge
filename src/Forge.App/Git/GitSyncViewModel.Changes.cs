using System.Windows.Input;
using Forge.App.Localization;
using Forge.App.Notifications;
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

    /// <summary>
    /// What the open commit form or discard confirmation acts on, fixed when it opened: a status read that lands meanwhile
    /// (the agent reverted a file, a commit appeared) must not change what a confirmed "discard 1 file" discards.
    /// </summary>
    private IReadOnlyList<GitStatusEntry>? frozenScope;

    /// <summary>The repository paths the user picked in the 已改动 tree; empty means "everything".</summary>
    private IReadOnlyCollection<string> picked = [];

    /// <summary>Bumped by every write and every applied full read; a status read that started before the bump is stale.</summary>
    private int changesGeneration;

    /// <summary>When <see cref="changesGeneration"/> last moved: a status read that began earlier may describe the tree before it.</summary>
    private long changesSince;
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

    private RelayCommand[] changeCommands = [];

    private void CreateChangeCommands()
    {
        BeginCommitCommand = new RelayCommand(() => Launch(BeginCommitAsync), () => CanOpenCommitForm());
        CancelDockCommand = new RelayCommand(() => SetDock(DockMode.Idle), () => dockMode != DockMode.Idle);
        CommitCommand = new RelayCommand(() => Launch(() => CommitAsync(push: false), GitAction.Commit), CanCommit);
        CommitAndPushCommand = new RelayCommand(() => Launch(() => CommitAsync(push: true), GitAction.Commit), () => fullWrites && CanCommit() && HasRemote && !IsDetached);
        AmendCommand = new RelayCommand(() => Launch(AmendAsync), CanAmend);
        StashCommand = new RelayCommand(() => Launch(StashAsync), CanStash);
        BeginDiscardCommand = new RelayCommand(() => SetDock(DockMode.ConfirmingDiscard), CanDiscard);
        DiscardCommand = new RelayCommand(() => Launch(DiscardAsync), () => !busy && dockMode == DockMode.ConfirmingDiscard);
        changeCommands =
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
    }

    private RelayCommand[] ChangeCommands => changeCommands;

    // ---------------------------------------------------------------- what the dock shows

    public int ChangedCount => changes.Count;

    public bool HasChanges => changes.Count > 0;

    /// <summary>
    /// The changed files the dock's commit, amend, stash and discard act on: the picked ones, or all of them when nothing (or
    /// everything, or only files that are no longer dirty) is picked.
    /// </summary>
    private IReadOnlyList<GitStatusEntry> Scope
    {
        get
        {
            if (frozenScope is not null)
            {
                return frozenScope;
            }

            if (picked.Count == 0)
            {
                return changes;
            }

            // A pick with nothing dirty left in it is an empty scope, never "everything": the verbs go quiet.
            List<GitStatusEntry>? chosen = null;
            for (var i = 0; i < changes.Count; i++)
            {
                var entry = changes[i];
                if (picked.Contains(entry.Path))
                {
                    (chosen ??= new List<GitStatusEntry>(changes.Count)).Add(entry);
                }
            }

            return chosen is null ? [] : chosen.Count == changes.Count ? changes : chosen;
        }
    }

    /// <summary>True when the dock acts on some of the changed files, not all of them.</summary>
    public bool IsPartial
    {
        get
        {
            var scope = Scope;
            if (ReferenceEquals(scope, changes))
            {
                return false;
            }

            if (scope.Count != changes.Count)
            {
                return true;
            }

            // A frozen scope can be as large as the tree and still be other files.
            var dirty = DirtyPathSet();
            for (var i = 0; i < scope.Count; i++)
            {
                if (!dirty.Contains(scope[i].Path))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private HashSet<string> DirtyPathSet()
    {
        var dirty = new HashSet<string>(changes.Count, StringComparer.Ordinal);
        for (var i = 0; i < changes.Count; i++)
        {
            dirty.Add(changes[i].Path);
        }

        return dirty;
    }

    /// <summary>The scope is empty: the picked files are no longer dirty.</summary>
    private bool HasScope => Scope.Count > 0;

    public int ScopeCount => Scope.Count;

    /// <summary>The tree's pick changed: the dock labels and the verbs follow it.</summary>
    public void SetPicked(IReadOnlyCollection<string> paths)
    {
        picked = paths;
        RaiseTexts();
        NotifyCommands();
    }

    /// <summary>
    /// Whether the verbs act on pathspecs rather than the whole tree: the tree's pick narrowed the scope, or the session owns
    /// only the paths its own turns changed (which is every session the dock serves - see <see cref="ownScoped"/>).
    /// </summary>
    private bool PathScoped => ownScoped || IsPartial;

    /// <summary>
    /// The scope as pathspecs, or null when it is the whole tree: the files themselves, and apart from them the old side of
    /// every rename - already staged, so it can be committed but not added.
    /// </summary>
    private (List<string> Paths, List<string> Renamed)? ScopePaths()
    {
        if (!PathScoped)
        {
            return null;
        }

        var dirty = DirtyPathSet();
        var scope = Scope;
        var paths = new List<string>(scope.Count);
        var renamed = new List<string>();
        for (var i = 0; i < scope.Count; i++)
        {
            var entry = scope[i];
            paths.Add(entry.Path);
            if (RenamedFrom(entry, dirty) is { } old)
            {
                renamed.Add(old);
            }
        }

        return (paths, renamed);
    }

    /// <summary>
    /// The old path of a rename, when it is the rename's own leftover: gone from the tree and staged as deleted. A copy's
    /// source still exists, and an old name that was reused for a new file is a file of its own - neither belongs to the
    /// renamed file, so neither may be committed or restored with it.
    /// </summary>
    private static string? RenamedFrom(GitStatusEntry entry, ISet<string> dirtyPaths) =>
        entry.Kind == GitStatusKind.Renamed && entry.OriginalPath is { } old && !dirtyPaths.Contains(old) ? old : null;

    /// <summary>
    /// A rename cannot be stashed on its own: git rejects the old path ("did not match") after it already started, and the
    /// new path alone would leave the other half behind. The whole tree can always be stashed.
    /// </summary>
    private bool CanStash()
    {
        if (!CanWriteChanges())
        {
            return false;
        }

        if (!PathScoped)
        {
            return true;
        }

        var scope = Scope;
        for (var i = 0; i < scope.Count; i++)
        {
            if (scope[i].Kind == GitStatusKind.Renamed)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Files a reset cannot bring back: untracked, staged as new, intent-to-add, or the target of a rename or copy.</summary>
    private int NewFileCount
    {
        get
        {
            var scope = Scope;
            var count = 0;
            for (var i = 0; i < scope.Count; i++)
            {
                if (IsNewFile(scope[i]))
                {
                    count++;
                }
            }

            return count;
        }
    }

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

    public string CommitButtonText => IsPartial
        ? GitStrings.GitDockCommitSubmitSelected(ScopeCount)
        : GitStrings.GitDockCommitSubmit;

    public string DiscardTitle => GitStrings.GitDockDiscardTitle(ScopeCount);

    /// <summary>Files that go back to HEAD: the tracked ones and the old side of every rename.</summary>
    private int RestoredCount
    {
        get
        {
            var dirty = DirtyPathSet();
            var scope = Scope;
            var count = 0;
            for (var i = 0; i < scope.Count; i++)
            {
                var entry = scope[i];
                if (!IsNewFile(entry))
                {
                    count++;
                }

                if (RenamedFrom(entry, dirty) is not null)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public string DiscardBody => GitStrings.GitDockDiscardBody(RestoredCount, NewFileCount);

    /// <summary>
    /// The line left of the button: why there is no remote to push to. Where the branch stands (ahead, behind) is the branch
    /// row's own numbers, and how many files are dirty the 已改动 tab's badge.
    /// </summary>
    public string IdleReadout => HasRemote && HasUpstream ? string.Empty : RemoteStateText;

    /// <summary>A commit or a push is running: the button shows a dot instead of going quiet.</summary>
    public bool IsPrimaryRunning => Running is GitAction.Push or GitAction.Commit;

    /// <summary>
    /// What the one dock button says right now. It is the same button throughout: the verb of the branch while idle, the
    /// submit of the open form while composing, the confirmation while a discard waits for its answer, and the running verb
    /// while a write is in flight.
    /// </summary>
    public string PrimaryText => dockMode switch
    {
        DockMode.Composing => CommitButtonText,
        DockMode.ConfirmingDiscard => GitStrings.GitDockDiscardConfirmButton(ScopeCount),
        _ => Running switch
        {
            GitAction.Commit => GitStrings.GitDockCommitRunning,
            GitAction.Push => GitStrings.GitDockPushRunning,
            _ => HasPrimary ? PrimaryLabel : IdleReadout.Length > 0 ? IdleReadout : GitStrings.GitDockNothingToDo,
        },
    };

    /// <summary>What a click on the dock button does in the current state; null when there is nothing to do.</summary>
    public ICommand? ActionCommand => dockMode switch
    {
        DockMode.Composing => CommitCommand,
        DockMode.ConfirmingDiscard => DiscardCommand,
        _ => PrimaryCommand,
    };

    public bool HasAction => ActionCommand is not null;

    /// <summary>The button is asking for a destructive yes: it wears the error colours.</summary>
    public bool IsDangerState => dockMode == DockMode.ConfirmingDiscard;

    /// <summary>The caption above the button: the pull request or why there is no remote, while the button offers a verb.</summary>
    public bool ShowsReadout => dockMode == DockMode.Idle && HasPrimary && IdleReadout.Length > 0;

    public GitPrimary PrimaryKind
    {
        get
        {
            if (!HasRepository || HasOperation || HasUnmergedFiles)
            {
                return GitPrimary.None;
            }

            // The commit is the one write an agent-session tab has; everything after it needs the branch and the remote.
            if (HasChanges)
            {
                return commitWrites ? GitPrimary.Commit : GitPrimary.None;
            }

            if (!fullWrites)
            {
                return GitPrimary.None;
            }

            if (HasRemote && !IsDetached && Ahead > 0)
            {
                return GitPrimary.Push;
            }

            return CanComposePullRequest ? GitPrimary.OpenPullRequest : GitPrimary.None;
        }
    }

    public bool HasPrimary => PrimaryKind != GitPrimary.None;

    public string PrimaryLabel => PrimaryKind switch
    {
        GitPrimary.Commit => IsPartial
            ? GitStrings.GitDockCommitSelected(ScopeCount)
            : GitStrings.GitDockCommit,
        GitPrimary.Push => HasUpstream ? GitStrings.GitDockPush(Ahead) : GitStrings.GitShipPublish,
        GitPrimary.OpenPullRequest => GitStrings.GitShipCompose,
        _ => string.Empty,
    };

    /// <summary>The push explains where it lands; the other verbs are their own explanation.</summary>
    public string PrimaryTooltip => dockMode == DockMode.Idle && PrimaryKind == GitPrimary.Push ? PushTooltip : PrimaryText;

    public ICommand? PrimaryCommand => PrimaryKind switch
    {
        GitPrimary.Commit => BeginCommitCommand,
        GitPrimary.Push => PushCommand,
        GitPrimary.OpenPullRequest => ComposePullRequestCommand,
        _ => null,
    };

    private DockMode menuMode;

    /// <summary>
    /// The caret menu shows what applied when it was opened and does not follow the dock while it is open: choosing "取消"
    /// returns the dock to idle at once, and a menu that followed it would flash the idle list (and the rebuilt pull-request
    /// rows) for the moment before it closes.
    /// </summary>
    public void FreezeMenu()
    {
        menuMode = dockMode;
        OnPropertyChanged(nameof(MenuIsIdle));
        OnPropertyChanged(nameof(MenuIsComposing));
        OnPropertyChanged(nameof(MenuIsConfirming));
    }

    public bool MenuIsIdle => menuMode == DockMode.Idle;

    public bool MenuIsComposing => menuMode == DockMode.Composing;

    public bool MenuIsConfirming => menuMode == DockMode.ConfirmingDiscard;

    /// <summary>
    /// The dock exists for a session that may write. An agent-session tab has the commit half only, and shows nothing at all
    /// while its own paths hold no change: there is no verb left for it to offer.
    /// </summary>
    public bool ShowsDock => HasRepository && (fullWrites || (commitWrites && HasChanges));

    private void RaiseDockTexts()
    {
        OnPropertyChanged(nameof(ChangedCount));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(IsComposing));
        OnPropertyChanged(nameof(IsConfirmingDiscard));
        OnPropertyChanged(nameof(IsPartial));
        OnPropertyChanged(nameof(ScopeCount));
        OnPropertyChanged(nameof(CommitButtonText));
        OnPropertyChanged(nameof(DiscardTitle));
        OnPropertyChanged(nameof(DiscardBody));
        OnPropertyChanged(nameof(IdleReadout));
        OnPropertyChanged(nameof(PrimaryKind));
        OnPropertyChanged(nameof(HasPrimary));
        OnPropertyChanged(nameof(PrimaryLabel));
        OnPropertyChanged(nameof(PrimaryTooltip));
        OnPropertyChanged(nameof(PrimaryCommand));
        OnPropertyChanged(nameof(PrimaryText));
        OnPropertyChanged(nameof(ActionCommand));
        OnPropertyChanged(nameof(HasAction));
        OnPropertyChanged(nameof(IsDangerState));
        OnPropertyChanged(nameof(ShowsReadout));
        OnPropertyChanged(nameof(ShowsDock));
    }

    // ---------------------------------------------------------------- reading the tree

    /// <summary>
    /// Called when files under the worktree changed: applies the new status when it differs, with no pull-request read.
    /// Skipped while a write or a full read runs; those end with a full read of their own.
    /// </summary>
    /// <param name="read">
    /// The status the file panel just read for the same change, taken as is; null, a read of another directory, or one that
    /// began before this dock's last write or full read began (it may predate what that wrote) reads it here.
    /// </param>
    public void NotifyWorkingTreeChanged(WorkingTreeStatus? read = null)
    {
        if (disposed || busy || !HasContext || !snapshot.HasRepository)
        {
            return;
        }

        // A read the file panel made is the whole worktree's; an owned scope cannot use it and reads its own paths below.
        if (read is not null && !ownScoped && read.Describes(context.WorkingDirectory) && read.Started > changesSince)
        {
            ApplyChanges(read.Entries);
            return;
        }

        Launch(ReadChangesAsync);
    }

    private async Task ReadChangesAsync()
    {
        var directory = context.WorkingDirectory;
        var generation = changesGeneration;
        var sessionId = context.SessionId;
        var scoped = ownScoped;
        IReadOnlyList<GitStatusEntry> read;
        try
        {
            var own = scoped ? await OwnPathsAsync(sessionId, lifetime.Token).ConfigureAwait(true) : null;
            read = await Task.Run(
                    () => own is null
                        ? git.GetStatusAsync(directory, lifetime.Token)
                        : git.GetStatusAsync(directory, own, lifetime.Token),
                    lifetime.Token)
                .ConfigureAwait(true);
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
            frozenScope = null;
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

    /// <summary>The commit form opens wherever a commit may land, so an agent-session tab can commit the work it made.</summary>
    private bool CanOpenCommitForm() => (fullWrites || commitWrites) && CanOperate() && HasScope && !HasOperation && !HasUnmergedFiles;

    /// <summary>Rewriting the shared worktree (discard, amend, stash) stays with the root session: it owns the tree.</summary>
    private bool CanWriteChanges() => fullWrites && CanOperate() && HasScope && !HasOperation && !HasUnmergedFiles;

    /// <summary>The whole change set of an owned scope as pathspecs: its paths, and the old side of every rename among them.</summary>
    private (List<string> Paths, List<string> Renamed) OwnScopePaths()
    {
        var dirty = changes.Select(static entry => entry.Path).ToHashSet(StringComparer.Ordinal);
        return ([.. changes.Select(static entry => entry.Path)], [.. changes.Select(entry => RenamedFrom(entry, dirty)).OfType<string>()]);
    }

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

        // Entering a form fixes its scope; leaving it (or switching straight between the two) releases or refreshes it.
        frozenScope = null;
        if (mode != DockMode.Idle)
        {
            frozenScope = Scope.ToList();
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

    /// <summary>
    /// Opens the form and, when it is empty, offers the subject of the plan step being worked on: that is what the step's own
    /// commit would have been called. A suggestion that arrives after the user typed or left is dropped.
    /// </summary>
    private async Task BeginCommitAsync()
    {
        SetDock(DockMode.Composing);
        if (commitMessage.Length > 0 || suggestCommitMessage is null || !HasContext)
        {
            return;
        }

        var suggestion = await suggestCommitMessage(context.SessionId).ConfigureAwait(true);
        if (!disposed && dockMode == DockMode.Composing && commitMessage.Length == 0 && !string.IsNullOrWhiteSpace(suggestion))
        {
            CommitMessage = suggestion.Trim();
        }
    }

    /// <summary>
    /// The attached session's own paths while it has an owned scope; null means the whole worktree. A scope that cannot be resolved
    /// leaves the dock with nothing to show rather than with the worktree's other sessions' changes.
    /// </summary>
    private async Task<IReadOnlyList<string>?> OwnPathsAsync(string sessionId, CancellationToken ct)
    {
        if (!ownScoped || commitScopes is null || string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        try
        {
            var scope = await commitScopes.ResolveAsync(sessionId, ct).ConfigureAwait(true);
            var paths = scope.Kind == Forge.Abstractions.SessionCommitScopeKind.Own ? scope.Paths ?? [] : null;
            ownPaths = paths;
            return paths;
        }
        catch (Exception exception) when (IsGitFailure(exception))
        {
            return [];
        }
    }

    private async Task CommitAsync(bool push)
    {
        if (busy)
        {
            return;
        }

        var message = commitMessage.Trim();
        var state = current;
        var paths = ScopePaths();
        // An owned scope never falls back to the whole worktree, even when the path set could not be read (it is then empty, so
        // there is nothing to commit and the commit fails on its own pathspec rather than sweeping another session's work).
        var own = ownScoped ? ownPaths ?? [] : null;
        await RunOperationAsync(async (directory, token) =>
            {
                var root = await RootOfAsync(directory, token).ConfigureAwait(false);
                if (own is not null)
                {
                    // An owned scope always commits by pathspec: everything else staged in this worktree is another session's.
                    var scoped = paths ?? OwnScopePaths();
                    await git.CommitPathsAsync(root, scoped.Paths, message, scoped.Renamed, token).ConfigureAwait(false);
                }
                else if (paths is null)
                {
                    await git.CommitAsync(directory, [], message, token).ConfigureAwait(false);
                }
                else
                {
                    await git.CommitPathsAsync(root, paths.Value.Paths, message, paths.Value.Renamed, token).ConfigureAwait(false);
                }

                // An empty success: the commit speaks for itself in the toast below, with the subject, so the write's own
                // notice stays silent rather than announcing "committed" twice.
                return GitRemoteResult.Ok(string.Empty);
            }, GitAction.Commit)
            .ConfigureAwait(true);

        // Only the worktree that committed continues: if another one was attached meanwhile, its form and its branch are not ours.
        if (state.Outcome.IsFailure)
        {
            return;
        }

        // The commit is easy to miss while the workbench shows something else, and it is the one write the user waits to hear
        // back from: say it with the subject, whichever worktree is attached now.
        notifications.Notify(
            NotificationLevel.Success,
            NotificationsStrings.NotificationsTitleGitCommittedText(),
            LocText.Literal(message.Split('\n', 2)[0].Trim()),
            "git-commit:" + state.Key);
        if (!IsCurrent(state))
        {
            return;
        }

        ResetDock();
        if (push)
        {
            await PushAsync().ConfigureAwait(true);
        }
    }

    /// <summary>The repository root: pathspecs of a partial write are root-relative, a session may live in a subdirectory.</summary>
    private async Task<string> RootOfAsync(string directory, CancellationToken token) =>
        await git.GetRepositoryRootAsync(directory, token).ConfigureAwait(false) ?? directory;

    private async Task AmendAsync()
    {
        var paths = ScopePaths();
        await RunOperationAsync(async (directory, token) =>
            {
                await git.AmendAsync(
                        paths is null ? directory : await RootOfAsync(directory, token).ConfigureAwait(false),
                        paths?.Paths,
                        paths?.Renamed,
                        token)
                    .ConfigureAwait(false);
                return GitRemoteResult.Ok(GitStrings.GitDockResultAmended);
            }, GitAction.Commit)
            .ConfigureAwait(true);
    }

    private async Task StashAsync()
    {
        var paths = ScopePaths();
        await RunOperationAsync(async (directory, token) =>
            {
                await git.StashAsync(paths is null ? directory : await RootOfAsync(directory, token).ConfigureAwait(false), paths?.Paths, token).ConfigureAwait(false);
                return GitRemoteResult.Ok(GitStrings.GitDockResultStashed);
            }, GitAction.None)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// Throws away the scope's changes - every change when nothing narrows it, the session's own paths otherwise. New files
    /// (untracked, or staged as new) go to the trash first because a reset cannot return them; tracked files are reset to HEAD
    /// afterwards. The status is read again here, not taken from the dock, so what is discarded is what is on disk now.
    /// </summary>
    private async Task DiscardAsync()
    {
        if (busy || trash is null)
        {
            return;
        }

        var move = trash;
        var state = current;
        // A session's own scope discards its own paths only: the rest of the worktree may be another session's work.
        var chosen = PathScoped ? Scope.Select(static entry => entry.Path).ToHashSet(StringComparer.Ordinal) : null;
        await RunOperationAsync(async (directory, token) =>
            {
                var root = await RootOfAsync(directory, token).ConfigureAwait(false);
                var fresh = await git.GetStatusAsync(directory, token).ConfigureAwait(false);
                var dirty = fresh.Select(static entry => entry.Path).ToHashSet(StringComparer.Ordinal);
                var entries = fresh.Where(entry => chosen is null || chosen.Contains(entry.Path)).ToList();
                foreach (var entry in entries.Where(IsNewFile))
                {
                    await move(Path.GetFullPath(Path.Combine(root, entry.Path)), token).ConfigureAwait(false);
                }

                if (chosen is null)
                {
                    await git.ResetToHeadAsync(directory, token).ConfigureAwait(false);
                }
                else
                {
                    var forget = entries.Where(IsNewFile).Select(static entry => entry.Path).ToList();
                    var restore = entries.Where(static entry => !IsNewFile(entry)).Select(static entry => entry.Path)
                        .Concat(entries.Select(entry => RenamedFrom(entry, dirty)).OfType<string>())
                        .ToList();
                    await git.DiscardPathsAsync(root, restore, forget, token).ConfigureAwait(false);
                }

                return GitRemoteResult.Ok(GitStrings.GitDockResultDiscarded);
            }, GitAction.None)
            .ConfigureAwait(true);
        if (IsCurrent(state) && !state.Outcome.IsFailure)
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
        || entry.WorkTreeStatus == GitEntryStatus.Added
        || entry.OriginalPath is not null;

    // ---------------------------------------------------------------- the caret menu

    private void AddChangeActions()
    {
        // The primary button is the commit while the tree is dirty; pushing the commits already made must stay reachable.
        ShipActions.Add(new ShipActionViewModel(
            "push",
            PushCommand,
            () => PushCommand.CanExecute(null) && Ahead > 0,
            () => HasUpstream ? GitStrings.GitDockPush(Ahead) : GitStrings.GitShipPublish,
            () => PushTooltip));
        ShipActions.Add(new ShipActionViewModel(
            "amend",
            AmendCommand,
            CanAmend,
            () => GitStrings.GitDockAmend,
            () => !HasChanges ? GitStrings.GitDockNoChanges : Ahead > 0 ? string.Empty : GitStrings.GitDockAmendPublished));
        ShipActions.Add(new ShipActionViewModel(
            "stash",
            StashCommand,
            CanStash,
            () => IsPartial ? GitStrings.GitDockStashSelected(ScopeCount) : GitStrings.GitDockStash,
            () => !HasChanges ? GitStrings.GitDockNoChanges : PathScoped && Scope.Any(static entry => entry.Kind == GitStatusKind.Renamed) ? GitStrings.GitDockStashRename : string.Empty));
        ShipActions.Add(new ShipActionViewModel(
            "discard",
            BeginDiscardCommand,
            CanDiscard,
            () => IsPartial ? GitStrings.GitDockDiscardSelected(ScopeCount) : GitStrings.GitDockDiscard,
            () => !HasChanges ? GitStrings.GitDockNoChanges : trash is null ? GitStrings.GitShipNoDialog : string.Empty));
    }
}
