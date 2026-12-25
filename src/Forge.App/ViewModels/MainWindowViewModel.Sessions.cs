using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.Logging;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Services;
using Forge.App.Settings;
using Forge.App.Terminal;
using Forge.App.Git;
using Forge.App.Workbench;
using Forge.App.Lifecycle;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Editor.Lsp;
using Forge.IO;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed partial class MainWindowViewModel
{
    // ---------------------------------------------------------------- sessions

    internal Task OpenSessionByIdAsync(string sessionId, CancellationToken ct) =>
        OpenSessionByIdAsync(sessionId, activate: true, ct);

    /// <summary>
    /// Opens the session by the role the store holds for it. <paramref name="activate"/> false brings it on screen without
    /// taking the focus: a role that moved behind a background tab is repaired in place, not brought forward.
    /// </summary>
    internal Task OpenSessionByIdAsync(string sessionId, bool activate, CancellationToken ct) =>
        OpenSessionByIdCoreAsync(sessionId, activate, deferHistory: false, index: null, ct);

    private async Task OpenSessionByIdCoreAsync(string sessionId, bool activate, bool deferHistory, int? index, CancellationToken ct)
    {
        var sessions = composition.Sessions;
        var info = await BackgroundRead.RunAsync(token => sessions.GetSessionAsync(sessionId, token), ct)
            .ConfigureAwait(true);
        if (info is null)
        {
            return;
        }

        if (info.ParentSessionId is not null)
        {
            // Only model-spawned sub-agents have a parent; they live inside their main session's sub-agent panel, not a tab.
            return;
        }

        await OpenSessionAsync(info, activate, ct, deferHistory, index).ConfigureAwait(true);
    }

    private async Task OpenSessionAsync(SessionInfo info, CancellationToken ct, bool deferHistory = false, int? index = null) =>
        await OpenSessionAsync(info, activate: true, ct, deferHistory, index).ConfigureAwait(true);

    private async Task OpenSessionAsync(SessionInfo info, bool activate, CancellationToken ct, bool deferHistory = false, int? index = null)
    {
        ComposerCarry? carried = null;
        if (sessions.TryGetValue(info.Id, out var existing))
        {
            var action = existing.HasActiveTurn
                ? SessionRoleAction.Keep
                : SessionRoleRules.ActionFor(info, existing.IsReadOnlyView);
            if (action == SessionRoleAction.Keep)
            {
                ShowSessionTab(existing, activate);
                openTabs.Add(info.Id);
                if (activate)
                {
                    ActiveSession = existing;
                }

                ScheduleLayoutSave();
                return;
            }

            if (action == SessionRoleAction.ReadOnly)
            {
                // The row left Active behind the tab's back: the tab becomes the read-only history view of the row it is now.
                existing.EnterReadOnly(info);
                ShowSessionTab(existing, activate);
                openTabs.Add(info.Id);
                if (activate)
                {
                    ActiveSession = existing;
                }

                ScheduleLayoutSave();
                return;
            }

            if (!TryRetireView(existing, out carried))
            {
                ShowSessionTab(existing, activate);
                openTabs.Add(info.Id);
                ScheduleLayoutSave();
                return;
            }
        }

        var readOnly = info.Status != SessionStatus.Active;
        // A tab built for a new session (or a reopened/restored one) can change what the @ pickers offer.
        InvalidateMentionTargets();
        var session = BuildSession(info, readOnly, carried);

        // A remembered read-only tab keeps its history in the store until it is first shown (SessionWorkspaceViewModel
        // .EnsureHistoryAsync). A tab that can run turns never defers: a live turn would append rows under the replay.
        var deferred = deferHistory && readOnly;

        if (deferred)
        {
            // The tab exists and is titled from its stored row; the transcript stays empty until it is first shown.
            ShowSessionTab(session, activate: false, index);
            openTabs.Add(info.Id);
            if (activeSession is null)
            {
                ActiveSession = session;
            }

            ScheduleLayoutSave();
            return;
        }

        await session.LoadHistoryAsync(ct).ConfigureAwait(true);
        ShowSessionTab(session, activate, index);
        openTabs.Add(info.Id);
        if (activate || activeSession is null)
        {
            ActiveSession = session;
        }

        ScheduleLayoutSave();
    }

    /// <summary>
    /// Takes an open view out of its tab and out of every table this window keeps, and hands back the draft and queue it
    /// held so a view built for the row can take them over. A view is retired when the role, the root or the row's status
    /// moved under it: its runtime, its turn gate and its tool surface were all chosen for the answer that no longer holds.
    /// <para>False when a turn is still running in a root view: a closed root tab stops nothing in flight and is released at
    /// its turn's end, so it is left where that release can find it (the tab it showed is then already showing the new
    /// role, and the old view finishes out of sight).</para>
    /// </summary>
    private bool TryRetireView(SessionWorkspaceViewModel view, out ComposerCarry? carried)
    {
        ArgumentNullException.ThrowIfNull(view);
        carried = null;
        if (view.HasActiveTurn)
        {
            return false;
        }

        carried = view.TakeComposerState();
        var wasActive = ReferenceEquals(activeSession, view);
        sessions.Remove(view.SessionId);
        openTabs.Remove(view.SessionId);
        UnhookRemoteSessionEvents(view);
        view.BecameReadOnly -= OnSessionBecameReadOnly;
        view.TurnCompleted -= OnTurnCompleted;
        view.BecameQuiescent -= OnSessionBecameQuiescent;
        view.SubAgentsChanged -= OnSubAgentsChanged;
        view.AgentTreeChanged -= OnAgentTreeChanged;
        view.TabTitleChanged -= OnSessionTabTitleChanged;
        view.TitleChanged -= OnSessionTitleChanged;
        view.WorkspaceDirectoryChanged -= OnSessionWorkspaceDirectoryChanged;
        view.BackgroundJobsChanged -= OnSessionBackgroundJobsChanged;
        view.ProviderConfigurationRequested -= OnProviderPromptRequested;
        UnhookAutomations(view);
        turnDone.Detach(view);
        turnDone.Clear(view.SessionId);
        deferredReleases.Clear(view.SessionId);
        view.Dispose();
        if (wasActive)
        {
            ActiveSession = null;
        }

        composition.Runtimes.Release(view.SessionId);
        return true;
    }

    /// <summary>
    /// The view model of one session tab plus the handlers the shell owns, registered where every opener needs them. Reading
    /// the history is the caller's business: restore builds every tab in one UI pass and only lets the one on screen replay it.
    /// </summary>
    private SessionWorkspaceViewModel BuildSession(SessionInfo info, bool readOnly, ComposerCarry? carried)
    {
        var catalog = composition.Catalog;
        if (readOnly)
        {
            // A read-only view never owns a runtime: a deferred runtime left by a closed live tab must be cancelled and
            // released instead of being orphaned behind a cleared deferred hook.
            deferredReleases.Clear(info.Id);
            composition.Runtimes.Release(info.Id);
        }

        SessionWorkspaceViewModel? created = null;
        var session = new SessionWorkspaceViewModel(
            info,
            readOnly ? null : composition.Runtimes.Get(info),
            composition.Checkpoints,
            composition.Sessions,
            composition.Providers,
            OnSubAgentToolRequested,
            instrumentSources: instruments,
            preferences: composition.Preferences,
            openInspector: OpenInspector,
            openSession: () => ActivateSessionTab(info.Id),
            sessionMentions: () => created is null ? [] : SessionMentionTargetsFor(created),
            saveAsInstruction: OpenPromptFromMessage,
            catalog: composition.Catalog,
            uiState: composition.UiState,
            sessionReverts: composition.SessionReverts)
        {
            ChildQuery = readOnly
                ? (parent, token) => catalog.QueryAsync(new SessionQuery { ParentSessionId = parent }, token)
                : null,
        };
        created = session;
        if (!readOnly)
        {
            session.TurnGate = token => CheckTurnAsync(session, token);
        }

        turnDone.Attach(session);
        session.BecameReadOnly += OnSessionBecameReadOnly;
        session.TurnCompleted += OnTurnCompleted;
        session.BecameQuiescent += OnSessionBecameQuiescent;
        session.WorkspaceDirectoryChanged += OnSessionWorkspaceDirectoryChanged;
        HookRemoteSessionEvents(session);
        if (!readOnly)
        {
            HookAutomations(session);
        }

        session.SubAgentsChanged += OnSubAgentsChanged;
        session.SubAgentRegionRevealRequested += OnSubAgentRegionReveal;
        session.AgentTreeChanged += OnAgentTreeChanged;
        session.BackgroundJobsChanged += OnSessionBackgroundJobsChanged;
        session.ProviderConfigurationRequested += OnProviderPromptRequested;
        session.OpenForkedSession = OpenForkedSessionAsync;
        sessions[info.Id] = session;
        SyncPendingQuestion(session);
        if (!readOnly)
        {
            // The live view now owns the runtime and its event sink is installed; drop the closed-tab release hook only
            // after that handover so a job settling during construction cannot be lost or release the runtime under it.
            deferredReleases.Clear(info.Id);
        }

        // The constructor's first fill runs before `created` is assigned and can only answer empty: ask again now that the
        // view is registered and can name itself, so a freshly opened (or role-rebuilt) tab starts on the @ picker its role gives it.
        session.RefreshSessionMentions();
        if (carried is { } state)
        {
            session.RestoreComposerState(state);
        }

        // A closed tab can leave an announcement pending while its runtime keeps working; a view rebuilt over it once the
        // session is already quiet announces it here instead of waiting for a pulse that already happened.
        turnDone.Flush(session);
        return session;
    }

    /// <summary>
    /// Restores the remembered root sessions as one batch: every stored row is read first (concurrently, off the dispatcher) and
    /// then every tab is built in a single UI pass with nothing awaited between them, so the strip appears at once instead of
    /// one tab per read. Only the session that ends up on screen replays its history (its activation does it); the rest defer
    /// that to their first activation. Agent-session tabs need their root's row too and keep the single-tab path.
    /// </summary>
    private async Task RestoreSessionTabsAsync(IReadOnlyList<string> order, string? activeId)
    {
        var store = composition.Sessions;
        var rows = await Task.WhenAll(order.Select(id => ReadSessionRowAsync(store, id))).ConfigureAwait(true);

        var lastRestored = (string?)null;
        for (var i = 0; i < order.Count; i++)
        {
            if (rows[i] is not { } info || info.ParentSessionId is not null)
            {
                continue;
            }

            if (sessions.TryGetValue(info.Id, out var existing))
            {
                if (SessionRoleRules.ActionFor(info, existing.IsReadOnlyView) == SessionRoleAction.Keep)
                {
                    ShowSessionTab(existing, activate: false);
                    openTabs.Add(info.Id);
                    lastRestored = info.Id;
                    continue;
                }

                TryRetireView(existing, out _);
            }

            var readOnly = info.Status != SessionStatus.Active;
            var session = BuildSession(info, readOnly, carried: null);
            ShowSessionTab(session, activate: false, index: i);
            openTabs.Add(info.Id);
            lastRestored = info.Id;
        }

        ScheduleLayoutSave();

        if (activeId is { } active && sessions.TryGetValue(active, out var activeSession))
        {
            ActivateSessionTab(activeSession.SessionId);
            ActiveSession = activeSession;
        }
        else if (lastRestored is { } last && sessions.TryGetValue(last, out var fallback))
        {
            // The stored active session is gone (archived, deleted, or its tab failed to open): the last tab restored is what
            // the window used to end up on, so it stays the one on screen.
            ActivateSessionTab(fallback.SessionId);
            ActiveSession = fallback;
        }
    }

    /// <summary>
    /// What this session's assistant messages say: the text the artifacts panel matches a file against to decide whether the
    /// agent pointed at it. Read off the dispatcher, one pass, and a failure answers nothing rather than failing the panel.
    /// </summary>
    private Task<IReadOnlyList<string>> SessionRepliesAsync(string sessionId, CancellationToken ct) =>
        BackgroundRead.RunAsync(
            token => Services.SessionReplyTexts.ReadAsync(composition.Sessions, sessionId, token),
            ct);

    /// <summary>One session row for the batch above; a store failure skips that tab instead of failing the whole restore.</summary>
    private static async Task<SessionInfo?> ReadSessionRowAsync(ISessionStore store, string sessionId)
    {
        try
        {
            return await BackgroundRead
                .RunAsync(token => store.GetSessionAsync(sessionId, token), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Layout.ZLogWarning($"skipped session {sessionId}: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// The turn-start check (6.3), read off the dispatcher: the store must still have the session as Active (a handover
    /// or a restore elsewhere may have replaced it), and its workspace must be neither in an operation (a merge back /
    /// sync running in it: this also covers a tab opened after the operation began) nor in a merge conflict (the snapshot
    /// the tree refresh keeps; no git runs here). A store failure lets the turn start: the check guards against a stale tab,
    /// it is not a second source of truth.
    /// </summary>
    private Task<TurnRejection> CheckTurnAsync(SessionWorkspaceViewModel session, CancellationToken ct) =>
        CheckTurnAsync(session.SessionId, ct);

    /// <summary>
    /// The same check by session id: an agent-session tab gates its turns on the row of its root (the child's own row says
    /// nothing about the root having been taken over or archived).
    /// </summary>
    private async Task<TurnRejection> CheckTurnAsync(string id, CancellationToken ct)
    {
        var store = composition.Sessions;
        SessionInfo? current;
        try
        {
            current = await BackgroundRead.RunAsync(token => store.GetSessionAsync(id, token), ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Turn.ZLogWarning($"status check failed: {exception.Message}");
            Status.SetWorkspaceProblem(LifecycleStrings.LifecycleTurnCheckFailedText(exception.Message));
            return TurnRejection.None;
        }

        if (current is null || current.Status == SessionStatus.Deleted)
        {
            return TurnRejection.Removed;
        }

        if (current.Status != SessionStatus.Active)
        {
            return TurnRejection.TakenOver;
        }

        var directory = current.WorktreePath ?? current.WorkspacePath;
        if (composition.WorkspaceStates.IsOperating(directory))
        {
            return TurnRejection.WorkspaceOperating;
        }

        return composition.WorkspaceStates.IsConflicted(directory)
            ? TurnRejection.MergeConflict
            : TurnRejection.None;
    }

    /// <summary>A live tab found taken over at turn start: its runtime goes, the tab stays as a read-only view.</summary>
    private void OnSessionBecameReadOnly(SessionWorkspaceViewModel session)
    {
        turnDone.Detach(session);
        turnDone.Clear(session.SessionId);
        deferredReleases.Clear(session.SessionId);
        composition.Runtimes.Release(session.SessionId);
        _ = RefreshTreesAfterLifecycleAsync();
    }

    /// <summary>A live tab's <c>/cd</c> moved its working directory: rebind the panels and future terminals for the active tab.</summary>
    private void OnSessionWorkspaceDirectoryChanged(SessionWorkspaceViewModel session)
    {
        if (disposed || !ReferenceEquals(activeSession, session))
        {
            return;
        }

        ApplyPanelContext();
        SyncProblemsWorkspace();
        terminals.OnActiveSessionChanged(session.SessionId, session.WorkDir);
    }

    /// <summary>
    /// Why an existing directory cannot be used again (6.3), or null: it is a repository worktree that git marks prunable
    /// or does not list (a turn there would run git against a broken or an enclosing repository). A folder that is gone
    /// blocks nothing: restore rebuilds it first. A worktree list that cannot be read is unknown and blocks nothing: it is
    /// neither healthy nor stale, and the turn's own git calls report what is wrong. Runs off the dispatcher.
    /// </summary>
    internal Task<string?> RestoreBlockAsync(SessionInfo info, CancellationToken ct)
    {
        var git = composition.Git;
        var projects = composition.Projects;
        return Task.Run(
            async () =>
            {
                var directory = info.WorktreePath ?? info.WorkspacePath;
                if (!Directory.Exists(directory))
                {
                    return null;
                }

                if (info.ProjectId is not { } projectId || string.IsNullOrEmpty(info.WorktreePath))
                {
                    return null;
                }

                var project = (await projects.ListAsync(ct).ConfigureAwait(false))
                    .FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
                if (project is not { Kind: ProjectKind.Repository } || RemovalFlow.SameDirectory(directory, project.RootPath))
                {
                    return null;
                }

                IReadOnlyList<GitWorktree>? list = null;
                try
                {
                    list = await git.ListWorktreesAsync(project.RootPath, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
                {
                    AppLogs.Lifecycle.ZLogWarning($"could not list the worktrees of '{project.RootPath}': {exception.Message}");
                }

                return WorktreeList.Judge(list, directory) switch
                {
                    (WorktreeRegistration.Prunable, var prunableReason) => LifecycleStrings.LifecycleWorktreePrunable(TextFormat.Reason(prunableReason)),
                    (WorktreeRegistration.Unregistered, _) => LifecycleStrings.LifecycleWorktreeUnregistered,
                    _ => (string?)null,
                };
            },
            ct);
    }

    private static void Merge(List<string> reasons, IReadOnlyList<string> extra)
    {
        foreach (var reason in extra)
        {
            if (!reasons.Contains(reason))
            {
                reasons.Add(reason);
            }
        }
    }

    /// <summary>
    /// Why the session is not idle (section 2, "the busy reasons are merged into the root"): the busy sources of its open
    /// tab first, then those of the agent sessions running under it - they run turns and write tools in its worktree whether
    /// or not their tabs, or its own, are open. The tree reads this one list for both the disabled entries and the flyout
    /// text, so the two never disagree; a reason shared with an agent session appears once. In memory only.
    /// </summary>
    private List<string> SessionBusyReasons(string sessionId)
    {
        var reasons = new List<string>(5);
        if (sessions.TryGetValue(sessionId, out var view))
        {
            reasons.AddRange(view.BusyReasons());
        }

        return reasons;
    }

    /// <summary>
    /// Why <paramref name="holder"/> cannot be taken over now (section 2, idle): the busy sources of its open tab, the busy
    /// reasons of the agent sessions running under it (they run turns and write tools in the holder's worktree, and they do so
    /// whether or not the holder's own tab is open), a handover already running for it, and the workspace-level states (an
    /// operation under way, a merge conflict). The holder's own reasons come first; a reason shared with its agent sessions
    /// appears once.
    /// </summary>
    private List<string> HandoverBusyReasons(SessionInfo holder, SessionWorkspaceViewModel? holderView)
    {
        var reasons = new List<string>(holderView?.BusyReasons() ?? []);

        if (handingOver.Contains(holder.Id) && !reasons.Contains(HandoverStrings.LifecycleHandoverBusyHandingOver))
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyHandingOver);
        }

        var directory = holder.WorktreePath ?? holder.WorkspacePath;
        if (composition.WorkspaceStates.IsOperating(directory))
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyWorkspaceOperating);
        }

        if (composition.WorkspaceStates.IsConflicted(directory))
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyMergeConflict);
        }

        return reasons;
    }

    /// <summary>
    /// Archives the fork session and removes its workspace after a merge back (6.6 step 6), through the removal pipeline
    /// (7.3) with <c>baseBranch</c> = the fork's source branch; returns null on success (or a cancel), else the reason.
    /// Wired to <see cref="RemoveForkWorkspaceAsync"/>; settable so it can be substituted.
    /// </summary>
    internal Func<ForkRelation, string, CancellationToken, Task<string?>>? RemoveForkWorkspace { get; set; }

    /// <summary>Hands a tree the lifecycle callbacks (6.5, 6.6) and the in-memory states its menus read (I3).</summary>
    private void WireLifecycle(ProjectTreeViewModel tree)
    {
        var states = composition.WorkspaceStates;
        tree.ForkWorkspace = ForkWorkspaceAsync;
        tree.MergeFork = MergeForkAsync;
        tree.AbortMerge = AbortMergeAsync;
        tree.IsWorkspaceBlocked = directory => states.IsOperating(directory) || states.IsConflicted(directory);
        tree.IsWorkspaceConflicted = states.IsConflicted;
        tree.IsSessionBusy = IsSessionBusy;
        tree.IsWorkspaceBusy = IsWorkspaceBusy;
        WireRemoval(tree);
        WirePairing(tree);
        WireMenu(tree);
        RemoveForkWorkspace ??= RemoveForkWorkspaceAsync;
    }

    /// <summary>
    /// The busy flags of a session's open tab, a handover running for it, and the agent sessions under it (their turns, queue
    /// and interjections live in the same worktree) - the same reasons the tree names when an entry is disabled; in memory only.
    /// </summary>
    private bool IsSessionBusy(string sessionId) =>
        handingOver.Contains(sessionId) || SessionBusyReasons(sessionId).Count > 0;

    /// <summary>True when any live tab of the directory is busy or handing over (several main sessions may share one worktree).</summary>
    private bool IsWorkspaceBusy(string directory)
    {
        var key = OccupancyKey.Compute(null, directory);
        foreach (var session in sessions.Values)
        {
            if (session.IsReadOnlyView
                || OccupancyKey.Compute(null, session.Info.WorktreePath ?? session.Info.WorkspacePath) != key)
            {
                continue;
            }

            if (HandoverBusyReasons(session.Info, session).Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The parallel fork (6.5) of <paramref name="source"/>: reads the live HEAD, changes and sparse config off the UI
    /// thread (detached / unborn / not a repository refuse with a notice), then runs the fork dialog. A busy source only
    /// changes are only warned about - nothing is committed and nothing is carried. A successful fork creates the branch and
    /// its worktree only, so the trees refresh and the status bar names the new workspace; the source session goes on
    /// untouched.
    /// </summary>
    internal async Task ForkWorkspaceAsync(ForkSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(LocText.Literal(ForkStrings.LifecycleForkUnavailable));
            return;
        }

        var flow = composition.Fork;
        var preparation = await Task.Run(() => flow.PrepareAsync(source, ct), ct).ConfigureAwait(true);
        if (!preparation.CanFork)
        {
            await dialogs.NotifyAsync(ForkStrings.LifecycleForkTitle, preparation.Error!).ConfigureAwait(true);
            if (source.Session is not null)
            {
                // A stale source is the tree's: let it show the workspace's current session.
                await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
            }

            return;
        }

        ForkAttempt? done = null;
        var model = new ForkDialogModel(
            preparation.Branch!,
            preparation.StartCommit!,
            preparation.Uncommitted.Count,
            preparation.Sparse is not null,
            ForkFlow.DefaultBranchName(composition.Worktrees.Manager.Options.BranchPrefix),
            async (choice, token) =>
            {
                var attempt = await Task.Run(() => flow.ExecuteAsync(source, choice, token), CancellationToken.None)
                    .ConfigureAwait(true);
                if (!attempt.Succeeded)
                {
                    return attempt.Error;
                }

                done = attempt;
                return null;
            });
        var shown = await dialogs.RunForkAsync(model, ct).ConfigureAwait(true);
        if (shown is null && done is null)
        {
            await dialogs.NotifyAsync(ForkStrings.LifecycleForkTitle, ForkStrings.LifecycleForkUnavailable).ConfigureAwait(true);
            return;
        }

        if (done is not { Succeeded: true })
        {
            return;
        }

        // The fork is the branch and its checkout: no session was created there, so the tree is all there is to refresh.
        await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
        if (done.Workspace is { } workspace)
        {
            Status.SetWorkspaceProblem(LocText.Literal(ForkStrings.LifecycleForkCreated(workspace)));
        }
    }

    /// <summary>
    /// Merge back / sync (6.6): the preview read off the UI thread (an unplannable merge is a notice; a merge back with
    /// no workspace on the source branch degrades to pushing the fork branch; nothing to merge is a notice), the target
    /// workspace's idle check, the confirmation listing the commits, then the merge with the target in the "operation in
    /// progress" state. A conflict marks the target conflicted (its session cannot start a turn) and offers to abort now
    /// or later; a merge back that went through offers to remove the fork when <see cref="RemoveForkWorkspace"/> is set.
    /// </summary>
    internal async Task MergeForkAsync(ForkRelation relation, MergeDirection direction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(relation);
        var title = direction == MergeDirection.MergeBack ? ForkStrings.LifecycleMergeMergeBackTitle : ForkStrings.LifecycleMergeSyncTitle;
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(LocText.Literal(ForkStrings.LifecycleForkUnavailable));
            return;
        }

        var flow = composition.Merge;
        var preview = await Task.Run(() => flow.PreviewAsync(relation, direction, ct), ct).ConfigureAwait(true);
        if (preview.Error is { } error)
        {
            await dialogs.NotifyAsync(title, error).ConfigureAwait(true);
            return;
        }

        if (preview.TargetMissing)
        {
            await OfferPushForkAsync(relation, preview, title, ct).ConfigureAwait(true);
            return;
        }

        if (preview.AlreadyDone)
        {
            await dialogs.NotifyAsync(
                    title,
                    direction == MergeDirection.MergeBack
                        ? ForkStrings.LifecycleMergeAlreadyMerged(preview.ForkBranch, preview.SourceBranch)
                        : ForkStrings.LifecycleMergeUpToDate(preview.ForkBranch, preview.SourceBranch))
                .ConfigureAwait(true);
            return;
        }

        var target = preview.TargetDirectory!;
        if (await ShowTargetBusyAsync(title, target).ConfigureAwait(true))
        {
            return;
        }

        var choice = await dialogs.ChooseAsync(
                title,
                MergeMessage(preview),
                [direction == MergeDirection.MergeBack ? ForkStrings.LifecycleMergeMerge : ForkStrings.LifecycleMergeSync, ShellStrings.DialogCancel])
            .ConfigureAwait(true);
        if (choice != 0)
        {
            return;
        }

        // The confirmation awaited a dialog: the target may have started something meanwhile. The UI thread owns every
        // busy source, so nothing starts between this check and the operation flag.
        var states = composition.WorkspaceStates;
        if (await ShowTargetBusyAsync(title, target).ConfigureAwait(true))
        {
            return;
        }

        if (!states.TryBeginOperation(target))
        {
            await dialogs.NotifyAsync(title, ForkStrings.Busy(target, [HandoverStrings.LifecycleHandoverBusyWorkspaceOperating])).ConfigureAwait(true);
            return;
        }

        // Step 3: the target's live session is held in the handing-over state for the merge (nothing can be sent or
        // queued; what is already queued stays); a tab opened meanwhile is stopped by the turn-start check.
        MergeOutcome outcome;
        var held = HoldWorkspaceSessions(target);
        NotifyTreeCommandStates();
        try
        {
            outcome = await Task.Run(() => flow.ExecuteAsync(preview), CancellationToken.None).ConfigureAwait(true);
            if (outcome.Kind == MergeOutcomeKind.Conflict)
            {
                // Step 5: the conflict state takes over from "operation in progress" and keeps blocking by itself.
                states.SetConflicted(target, true);
            }
        }
        finally
        {
            states.EndOperation(target);
            ReleaseWorkspaceSessions(held);
            NotifyTreeCommandStates();
        }

        await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
        switch (outcome.Kind)
        {
            case MergeOutcomeKind.Conflict:
                if (await dialogs.ChooseAsync(title, outcome.Message, [ForkStrings.LifecycleMergeMenuAbort, ForkStrings.LifecycleMergeLater]).ConfigureAwait(true) == 0)
                {
                    await AbortMergeAsync(target, CancellationToken.None).ConfigureAwait(true);
                }

                break;
            case MergeOutcomeKind.Merged when direction == MergeDirection.MergeBack && RemoveForkWorkspace is { } remove:
                if (await dialogs.ChooseAsync(title, outcome.Message, [ForkStrings.LifecycleMergeOfferRemove, ForkStrings.LifecycleMergeKeepFork]).ConfigureAwait(true) == 0)
                {
                    // baseBranch is the fork's source branch, which the fork was just merged into (6.6 step 6).
                    if (await remove(relation, preview.SourceBranch, CancellationToken.None).ConfigureAwait(true) is { } reason)
                    {
                        await dialogs.NotifyAsync(title, ForkStrings.LifecycleMergeRemoveFailed(reason)).ConfigureAwait(true);
                    }

                    await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
                }

                break;
            default:
                await dialogs.NotifyAsync(title, outcome.Message).ConfigureAwait(true);
                break;
        }
    }

    /// <summary>
    /// <c>merge --abort</c> in a conflicted workspace (6.6 step 5), with the workspace in the "operation in progress" state
    /// while it runs; success clears the conflict flag, a failure keeps it and says why.
    /// </summary>
    internal async Task AbortMergeAsync(string directory, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var states = composition.WorkspaceStates;
        if (!states.TryBeginOperation(directory))
        {
            await NotifyOrReportAsync(ForkStrings.LifecycleMergeMenuAbort, ForkStrings.Busy(directory, [HandoverStrings.LifecycleHandoverBusyWorkspaceOperating]))
                .ConfigureAwait(true);
            return;
        }

        string? error;
        NotifyTreeCommandStates();
        try
        {
            var flow = composition.Merge;
            error = await Task.Run(() => flow.AbortAsync(directory), CancellationToken.None).ConfigureAwait(true);
            if (error is null)
            {
                states.SetConflicted(directory, false);
            }
        }
        finally
        {
            states.EndOperation(directory);
            NotifyTreeCommandStates();
        }

        await NotifyOrReportAsync(ForkStrings.LifecycleMergeMenuAbort, error ?? ForkStrings.LifecycleMergeAborted).ConfigureAwait(true);
        await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
    }

    /// <summary>Puts every live tab of the workspace into the handing-over state; returns the ones this call set.</summary>
    private List<SessionWorkspaceViewModel> HoldWorkspaceSessions(string directory)
    {
        var key = OccupancyKey.Compute(null, directory);
        var held = new List<SessionWorkspaceViewModel>();
        foreach (var session in sessions.Values)
        {
            if (!session.IsReadOnlyView
                && OccupancyKey.Compute(null, session.Info.WorktreePath ?? session.Info.WorkspacePath) == key
                && handingOver.Add(session.SessionId))
            {
                session.IsHandingOver = true;
                held.Add(session);
            }
        }

        return held;
    }

    private void ReleaseWorkspaceSessions(List<SessionWorkspaceViewModel> held)
    {
        foreach (var session in held)
        {
            handingOver.Remove(session.SessionId);
            session.IsHandingOver = false;
        }
    }

    private async Task NotifyOrReportAsync(string title, string message)
    {
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(LocText.Literal(message));
            return;
        }

        await dialogs.NotifyAsync(title, message).ConfigureAwait(true);
    }

    /// <summary>The degraded merge back (6.6): no workspace has the source branch, so only pushing the fork branch is offered.</summary>
    private async Task OfferPushForkAsync(ForkRelation relation, MergePreview preview, string title, CancellationToken ct)
    {
        var choice = await dialogs!.ChooseAsync(
                title,
                ForkStrings.LifecycleMergeTargetMissing(preview.SourceBranch, preview.ForkBranch),
                [ForkStrings.LifecycleMergePushFork(preview.ForkBranch), ShellStrings.DialogCancel])
            .ConfigureAwait(true);
        if (choice != 0)
        {
            return;
        }

        var flow = composition.Merge;
        var forkBranch = preview.ForkBranch;
        var failure = await Task.Run(() => flow.PushForkAsync(relation, forkBranch, ct), CancellationToken.None).ConfigureAwait(true);
        await dialogs.NotifyAsync(title, failure ?? ForkStrings.LifecycleMergePushed(forkBranch)).ConfigureAwait(true);
    }

    /// <summary>
    /// The idle check of the merge target (section 2): the busy sources of a session open in that workspace, the busy
    /// reasons of the agent sessions working in it (their tabs, and their roots' tabs, may all be closed while their turns go
    /// on), and the workspace's own states. When busy, lists the reasons and returns true; nothing is queued or forced. With
    /// no session of that workspace on screen the dialog names the target itself - a path, not a session title.
    /// </summary>
    private async Task<bool> ShowTargetBusyAsync(string title, string target)
    {
        var key = OccupancyKey.Compute(null, target);
        var reasons = new List<string>(5);
        var titleName = target;
        foreach (var session in sessions.Values)
        {
            if (session.IsReadOnlyView
                || OccupancyKey.Compute(null, session.Info.WorktreePath ?? session.Info.WorkspacePath) != key)
            {
                continue;
            }

            if (reasons.Count == 0)
            {
                titleName = session.Info.Title;
            }

            foreach (var reason in HandoverBusyReasons(session.Info, session))
            {
                if (!reasons.Contains(reason))
                {
                    reasons.Add(reason);
                }
            }
        }

        var states = composition.WorkspaceStates;
        if (states.IsOperating(target) && !reasons.Contains(HandoverStrings.LifecycleHandoverBusyWorkspaceOperating))
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyWorkspaceOperating);
        }

        if (states.IsConflicted(target) && !reasons.Contains(HandoverStrings.LifecycleHandoverBusyMergeConflict))
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyMergeConflict);
        }

        if (reasons.Count == 0)
        {
            return false;
        }

        await dialogs!.NotifyAsync(title, ForkStrings.Busy(titleName, reasons)).ConfigureAwait(true);
        return true;
    }

    /// <summary>The confirmation text: what merges where, and the commits it brings in (the newest listed, the rest counted).</summary>
    internal static string MergeMessage(MergePreview preview)
    {
        var builder = new System.Text.StringBuilder(512);
        builder.Append(preview.Direction == MergeDirection.MergeBack
            ? ForkStrings.LifecycleMergeMergeBackIntro(preview.ForkBranch, preview.SourceBranch, preview.TargetDirectory ?? string.Empty)
            : ForkStrings.LifecycleMergeSyncIntro(preview.SourceBranch, preview.ForkBranch));
        if (preview.CommitCount > 0)
        {
            builder.Append("\n\n").Append(ForkStrings.LifecycleMergeCommits(preview.CommitCount));
            foreach (var commit in preview.Commits)
            {
                builder.Append('\n').Append(commit.ShortId).Append("  ").Append(commit.Subject);
            }

            if (preview.CommitCount > preview.Commits.Count)
            {
                builder.Append('\n').Append(ForkStrings.LifecycleMergeMoreCommits(preview.CommitCount - preview.Commits.Count));
            }
        }

        return builder.ToString();
    }

    /// <summary>The repository's own checkout: a project session with no worktree of its own, or whose worktree is the project root.</summary>
    private bool IsRootCheckout(SessionInfo session)
    {
        if (session.ProjectId is null)
        {
            return false;
        }

        if (session.WorktreePath is null)
        {
            return true;
        }

        return projectRoots.TryGetValue(session.ProjectId, out var root)
               && string.Equals(
                   OccupancyKey.Compute(null, root),
                   OccupancyKey.Compute(session.WorktreePath, session.WorkspacePath),
                   StringComparison.Ordinal);
    }

    /// <param name="gitChanged">
    /// The flow moved a branch, a checkout, a worktree or a merge, so the menus' cached git reads are stale now. A flow
    /// that only changed session rows (a restore into an existing directory, an archive, a session removal) passes false:
    /// the rebuild then serves the cached reads even past their lifetime so the rows move at once, and a fresh rebuild
    /// follows in the background to pick up whatever changed outside Forge. The conflict snapshot is workspace git state
    /// too, so only a changed checkout refreshes it here; the next turn end or manual refresh reads it anyway.
    /// </param>
    private async Task RefreshTreesAfterLifecycleAsync(bool gitChanged = true)
    {
        if (gitChanged)
        {
            Projects.InvalidateGitState();
            GeneralChats.InvalidateGitState();
        }

        try
        {
            await RefreshTreesAsync(CancellationToken.None, reuseStaleGitReads: !gitChanged, refreshConflicts: gitChanged).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            AppLogs.Lifecycle.ZLogWarning($"refresh failed: {exception.Message}");
        }
    }

    /// <summary>
    /// The files an earlier permanent delete could not clean up (7.5) are cleaned up now; what still fails is a status-bar
    /// problem and is tried again at the next start.
    /// </summary>
    internal async Task RetryPurgeCleanupAsync()
    {
        var cleanup = composition.PurgeCleanup;
        if (cleanup is null)
        {
            return;
        }

        IReadOnlyList<string> failures;
        try
        {
            failures = await BackgroundRead.RunAsync(token => cleanup.RetryPendingAsync(token), CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            AppLogs.Lifecycle.ZLogWarning($"the purge cleanup retry failed: {exception.Message}");
            failures = [exception.Message];
        }

        if (failures.Count > 0)
        {
            var problem = LocText.Literal(RemovalStrings.LifecyclePurgeRetryFailed(string.Join("; ", failures.Distinct(StringComparer.Ordinal))));
            Status.SetWorkspaceProblem(problem);
            composition.Notifications.Notify(
                NotificationLevel.Warning,
                NotificationsStrings.NotificationsTitleStartupProblemText(),
                problem,
                "purge-cleanup");
        }
    }

    /// <summary>
    /// Startup, after the migration and before the trees load (7.6, R6): heal sessions whose workspace folder is gone,
    /// then show every unacknowledged storage notice (the v5 de-duplication, the heal) once and acknowledge it. A shell
    /// without dialogs acknowledges nothing, so the notices wait for a window that can show them, and only notice kinds
    /// this build shows are acknowledged. A heal or notice failure is a status-bar problem (R6); the tidy-up never stops
    /// the window from opening.
    /// </summary>
    private async Task RunStartupLifecycleAsync()
    {
        var lifecycle = composition.SessionLifecycle;
        try
        {
            await BackgroundRead.RunAsync(
                    token => lifecycle.HealMissingDirectoriesAsync(Directory.Exists, Directory.Exists, token),
                    CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Lifecycle.ZLogWarning($"self-heal failed: {exception.Message}");
            Status.SetWorkspaceProblem(LifecycleStrings.LifecycleStartupFailedText(exception.Message));
        }

        await RetryPurgeCleanupAsync().ConfigureAwait(true);

        // Feature #2: staged rewinds left by a crash are restored to their pre-rewind files and cleared before any tab reads them.
        await BackgroundRead.RunAsync(
                token => composition.SessionReverts.RecoverStagedAsync(token),
                CancellationToken.None)
            .ConfigureAwait(true);

        IReadOnlyList<StorageNotice> notices;
        try
        {
            notices = await BackgroundRead.RunAsync(token => lifecycle.ReadNoticesAsync(token), CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Lifecycle.ZLogWarning($"notices failed: {exception.Message}");
            Status.SetWorkspaceProblem(LifecycleStrings.LifecycleStartupFailedText(exception.Message));
            return;
        }

        if (notices.Count == 0 || dialogs is null)
        {
            return;
        }

        // Only the kinds this build can show are acknowledged; a kind it does not know waits for a build that does.
        var lines = new List<string>();
        var shown = new List<long>();
        foreach (var notice in notices)
        {
            switch (notice.Kind)
            {
                case StorageNoticeKinds.DedupeArchived:
                    lines.Add(LifecycleStrings.LifecycleNoticeDedupeArchived(notice.SessionIds.Count));
                    shown.Add(notice.Id);
                    break;
                case StorageNoticeKinds.HealDeleted:
                    lines.Add(LifecycleStrings.LifecycleNoticeHealDeleted(notice.SessionIds.Count));
                    shown.Add(notice.Id);
                    break;
            }
        }

        if (lines.Count > 0)
        {
            await dialogs.NotifyAsync(LifecycleStrings.LifecycleNoticeTitle, string.Join(Environment.NewLine, lines)).ConfigureAwait(true);
        }

        if (shown.Count == 0)
        {
            return;
        }

        var ids = shown.ToArray();
        try
        {
            await BackgroundRead.RunAsync(
                    async token =>
                    {
                        await lifecycle.AcknowledgeNoticesAsync(ids, token).ConfigureAwait(false);
                        return true;
                    },
                    CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Lifecycle.ZLogWarning($"acknowledge failed: {exception.Message}");
            Status.SetWorkspaceProblem(LifecycleStrings.LifecycleStartupFailedText(exception.Message));
        }
    }

    /// <summary>
    /// Shows the tab of one session. A session has at most one tab: the match is by session id, so a tab left over from an
    /// earlier view model of the same session is re-bound instead of a second <c>session:</c> tab being added.
    /// </summary>
    private void ShowSessionTab(SessionWorkspaceViewModel session, bool activate = true, int? index = null)
    {
        var id = WorkbenchIds.SessionTab(session.SessionId);
        if (Workbench.FindTab(id) is { } existing)
        {
            if (!ReferenceEquals(existing.Content, session))
            {
                if (existing.Content is SessionWorkspaceViewModel previous)
                {
                    previous.TabTitleChanged -= OnSessionTabTitleChanged;
                    previous.TitleChanged -= OnSessionTitleChanged;
                }

                existing.Content = session;
                session.TabTitleChanged += OnSessionTabTitleChanged;
                session.TitleChanged += OnSessionTitleChanged;
            }

            existing.Title = session.TabTitle;
            if (activate)
            {
                WorkbenchLayout.ActivateTab(existing);
            }

            return;
        }

        Workbench.OpenTab(
            Workbench.MainTabs, id, TabKind.Session, session, session.TabTitle, activate: activate, index: index);
        session.TabTitleChanged += OnSessionTabTitleChanged;
        session.TitleChanged += OnSessionTitleChanged;
    }

    private void ActivateSessionTab(string sessionId)
    {
        if (Workbench.FindTab(WorkbenchIds.SessionTab(sessionId)) is { } tab)
        {
            WorkbenchLayout.ActivateTab(tab);
        }
    }

    private void CloseSessionTab(string sessionId)
    {
        if (Workbench.FindTab(WorkbenchIds.SessionTab(sessionId)) is { } tab)
        {
            Workbench.CloseTab(tab);
        }
    }

    private void OnSessionTabTitleChanged(object? sender, EventArgs e)
    {
        if (sender is SessionWorkspaceViewModel session
            && Workbench.FindTab(WorkbenchIds.SessionTab(session.SessionId)) is { } tab)
        {
            tab.Title = session.TabTitle;
        }
    }

    private void OnSessionTitleChanged(object? sender, EventArgs e)
    {
        if (sender is not SessionWorkspaceViewModel session)
        {
            return;
        }

        // A generated or typed title lands here as the store accepted it: the tree row and the @ picker's names follow.
        Retitle(session.SessionId, session.Info.Title, session.Info.TitleSource);
    }

    private void Retitle(string sessionId, string title, string? titleSource)
    {
        GeneralChats.RenameSession(sessionId, title);
        Projects.RenameSession(sessionId, title);
        if (sessions.TryGetValue(sessionId, out var view)
            && (!string.Equals(view.Info.Title, title, StringComparison.Ordinal)
                || (titleSource is not null && view.Info.TitleSource != titleSource)))
        {
            view.ApplyStoredTitle(title, titleSource);
        }

        RenameMentionTarget(sessionId, title);
        RefreshSessionMentionsOf(sessionId);
        PublishRemoteEvent("session.updated", sessionId, writer =>
        {
            writer.WriteString("title", title);
            if (titleSource is not null)
            {
                writer.WriteString("titleSource", titleSource);
            }
        });
    }

    private void OnSessionRenamed(string sessionId, string title) => Retitle(sessionId, title, SessionTitleSource.User);

    private bool IsSessionUnread(string sessionId) =>
        sessions.TryGetValue(sessionId, out var view) && view.HasUnread;

    private void OnTurnCompleted(SessionWorkspaceViewModel session)
    {
        // A turn end is only the row's "running" while the turn was the last of it: a job or child outliving the turn
        // keeps the row lit, and the quietness edge (see OnSessionBecameQuiescent) dims it once the work is really over.
        SetTreeRunning(session.SessionId, session.HasRunningWork);
        PublishTurnCompletedEvent(session);

        GitSync.NotifyTurnCompleted(session.SessionId);
        Todos.NotifyTurnCompleted(session.SessionId);
        HeapReadout.Row("turn-completed");
        var turnMemoryLevel = MemoryGovernor.LevelFor(GC.GetGCMemoryInfo().TotalCommittedBytes);
        if (turnMemoryLevel != MemoryPressureLevel.Normal)
        {
            RelieveMemoryPressure(turnMemoryLevel);
        }

        HeapSettle.OnQuietMoment("turn-completed");
        _ = RefreshAfterTurnAsync(session);
    }

    /// <summary>
    /// Says the answer is waiting: unread mark (tab, tree row, stored flag), remote push and the turn-done toast. The live
    /// view is null when the announcement outlived a closed tab whose runtime kept running for its last work; the
    /// <see cref="TurnDoneNotifier"/> has already checked the turn outcome and whether the user is facing the session.
    /// </summary>
    private void AnnounceTurnDone(string sessionId, string title, SessionWorkspaceViewModel? session)
    {
        // A transcript on screen gets the toast alone: its tab is already the one in front, so an unread dot would only
        // wait for a tab switch that never comes. Anywhere else the mark says which row to look at.
        if (session is null || !IsOnScreen(session))
        {
            if (session is not null)
            {
                session.HasUnread = true;
            }

            SetSessionUnread(sessionId, unread: true);
            PersistUnread(sessionId, unread: true, "turn");
        }

        NotifyRemoteTurnDone(sessionId, title);
        composition.Notifications.Notify(
            NotificationLevel.Success,
            NotificationsStrings.NotificationsTitleTurnDoneText(),
            NotificationsStrings.NotificationsBodyTurnDoneText(title),
            "turn-done:" + sessionId,
            sound: true);
    }

    /// <summary>
    /// The session's last piece of work is over: its row stops running, and a view whose tab is already closed is released
    /// here - a closed tab keeps running until its turn, jobs and children are all gone.
    /// </summary>
    private void OnSessionBecameQuiescent(SessionWorkspaceViewModel session)
    {
        SetTreeRunning(session.SessionId, false);
        if (!openTabs.Contains(session.SessionId))
        {
            ReleaseClosedSession(session);
        }
    }

    /// <summary>A tab closed while its turn ran keeps running; once the turn ends nothing references it any more.</summary>
    private void ReleaseClosedSession(SessionWorkspaceViewModel session)
    {
        if (session.HasActiveTurn || !sessions.Remove(session.SessionId))
        {
            return;
        }

        lastTreeRunning.Remove(session.SessionId);
        // A persisted unread flag survives the closed tab: the row keeps its dot from the stored session row.
        UnhookRemoteSessionEvents(session);
        UnhookAutomations(session);
        session.BackgroundJobsChanged -= OnSessionBackgroundJobsChanged;
        session.ProviderConfigurationRequested -= OnProviderPromptRequested;
        session.BecameQuiescent -= OnSessionBecameQuiescent;
        turnDone.Detach(session);
        session.Dispose();
        var sessionId = session.SessionId;
        var runtime = session.Runtime;
        if (runtime is not null && DeferredRuntimeRelease.IsWorking(runtime))
        {
            // Work outlives the view: keep its runtime alive until the last job or child settles, then release it if the
            // session still has no open tab - and only then settle the held turn-done announcement.
            deferredReleases.Defer(sessionId, runtime);
            SyncBackgroundJobsTab();
            return;
        }

        // Nothing is left that could keep the work going: a held announcement goes with the released runtime.
        SetTreeRunning(sessionId, false);
        lastTreeRunning.Remove(sessionId);
        turnDone.Clear(sessionId);
        composition.Runtimes.Release(sessionId);
        SyncBackgroundJobsTab();
    }

    /// <summary>
    /// Whether an open agent-session tab <em>runs</em> under this root. A read-only history tab of one of its agent sessions
    /// keeps no runtime: it runs nothing, and its root's runtime may go when that root's own tab closes.
    /// </summary>
    /// <summary>
    /// An archived session leaves the tree together with its tab: the tab is closed first, so no dead tab survives the
    /// view model it shows, and a later reopen finds no duplicate <c>session:</c> tab. Archiving a root takes its agent
    /// sessions with it: their tabs close too, and the root's runtime is released once they are gone.
    /// </summary>
    /// <summary>An archived session leaves the tree together with its tab.</summary>
    private void OnSessionArchived(string sessionId)
    {
        var workspace = sessions.TryGetValue(sessionId, out var archived) ? archived.WorkDir : null;
        OnMessageTargetClosed(sessionId);
        terminals.OnSessionArchived(sessionId);
        CloseSessionTab(sessionId);
        openTabs.Remove(sessionId);

        if (sessions.TryGetValue(sessionId, out var session) && !session.HasActiveTurn)
        {
            sessions.Remove(sessionId);
            UnhookRemoteSessionEvents(session);
            UnhookAutomations(session);
            session.BackgroundJobsChanged -= OnSessionBackgroundJobsChanged;
            session.ProviderConfigurationRequested -= OnProviderPromptRequested;
            turnDone.Detach(session);
            session.Dispose();
        }

        turnDone.Clear(sessionId);
        deferredReleases.Clear(sessionId);
        composition.Runtimes.Release(sessionId);
        _ = ReleaseWorkspaceServerIfUnusedAsync(workspace);
    }

    /// <summary>
    /// Releases the language server of a workspace no session tab and no open file tab uses any more: a session leaving the
    /// tree is not the workspace closing, and cutting the server while another session of the same directory is open would
    /// make its next edit pay a cold start.
    /// </summary>
    private async Task ReleaseWorkspaceServerIfUnusedAsync(string? workspace)
    {
        if (string.IsNullOrEmpty(workspace) || composition.Editor is not { } editor)
        {
            return;
        }

        foreach (var open in sessions.Values)
        {
            if (open.WorkDir is { Length: > 0 } directory && WorkspacePath.SamePath(directory, workspace))
            {
                return;
            }
        }

        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (tab.Content is FileDocumentViewModel { Workspace: { Length: > 0 } tabWorkspace } &&
                WorkspacePath.SamePath(tabWorkspace, workspace))
            {
                return;
            }
        }

        try
        {
            await editor.Sessions.CloseWorkspaceAsync(workspace).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Editor.ZLogWarning($"releasing the language server of '{workspace}' failed: {exception.Message}");
        }
    }
    private async Task RefreshAfterTurnAsync(SessionWorkspaceViewModel session)
    {
        try
        {
            await Files.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
            if (ReferenceEquals(session, activeSession))
            {
                await Reviews.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
            }

            await RefreshTreesAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            AppLogs.Turn.ZLogWarning($"refresh failed: {exception.Message}");
        }
    }

    private void OnSubAgentsChanged()
    {
        SyncSubAgentRegion();
        RefreshTreeAgents();
    }

    private void OnSessionBackgroundJobsChanged()
    {
        SyncBackgroundJobsTab();
        UpdateBottomGroupContent();
    }

    /// <summary>
    /// Mirrors the active session's job list onto the bottom group's one background-jobs tab: docked without stealing the
    /// active tab while the session has running or retained jobs, removed when none remain. The transcript segment stays
    /// the primary entry; this singleton tab is the panel-level one.
    /// </summary>
    private void SyncBackgroundJobsTab()
    {
        var session = activeSession;
        var panel = session?.BackgroundJobsPanel;
        var existing = Workbench.FindTab(WorkbenchIds.BackgroundJobsTab);
        if (session is null || panel is null || !session.HasBackgroundJobs)
        {
            if (existing is not null)
            {
                Workbench.CloseTab(existing);
            }

            return;
        }

        var title = panel.Title;
        if (existing is not null && ReferenceEquals(existing.Content, panel) && string.Equals(existing.Title, title, StringComparison.Ordinal))
        {
            return;
        }

        Workbench.OpenTab(
            Workbench.BottomTabs,
            WorkbenchIds.BackgroundJobsTab,
            TabKind.BackgroundJobs,
            panel,
            title,
            activate: false,
            closable: false);
    }

    /// <summary>
    /// The composer's chip asked for the region. The session's wish is recorded first, then - only when that session is
    /// the one on screen, since a floated view's chip is not the group's to move - the body opens the way the title bar's
    /// own restore opens it, the empty state included.
    /// </summary>
    private void OnSubAgentRegionReveal(SessionWorkspaceViewModel session)
    {
        session.SubAgentsCollapsed = false;
        if (ReferenceEquals(activeSession, session))
        {
            Workbench.RevealBottomBody();
        }
    }

    /// <summary>
    /// Reveals the bottom group for <paramref name="session"/> - the one door every "show me this" entry uses (a sub-agent
    /// row in the tree, the new-terminal tool). It writes the session's flag and lets <see cref="SyncSubAgentRegion"/> push
    /// it onto the layout, so the panel never has a second writer; only the title bar's own restore button reports back the
    /// other way, because that button lives in the panel.
    /// </summary>
    private static void RevealBottomGroup(SessionWorkspaceViewModel? session)
    {
        if (session is { SubAgentsCollapsed: true })
        {
            session.SubAgentsCollapsed = false;
        }
    }

    private void OnAgentTreeChanged() => Dispatcher.UIThread.Post(RefreshTreeAgents);

    private void OnSubAgentToolRequested(SubAgentViewModel agent)
    {
        // A child belongs to the session that spawned it. The bottom group can only ever show the active session's
        // children, so a background session's spawning agent may not dock a tab there: it would surface under an
        // unrelated session and stay until that session's own sync pruned it. Nothing is lost - the tab is docked the
        // moment the user switches to the session it belongs to, because SyncSubAgentRegion docks everything on the
        // roster. A child of the session on screen docks as it always has.
        if (OwnsSubAgentTab(activeSession, agent))
        {
            OpenSubAgentTab(agent);
        }
    }

    /// <summary>
    /// Whether the bottom group is this child's to enter right now: the group serves the session on screen, so only that
    /// session's own sub-agents may open a tab in it. A child of any other session waits for the switch instead of
    /// appearing under a session it does not belong to.
    /// </summary>
    internal static bool OwnsSubAgentTab(SessionWorkspaceViewModel? active, SubAgentViewModel agent) =>
        active is not null && string.Equals(agent.SessionId, active.SessionId, StringComparison.Ordinal);

    /// <summary>Opens (or re-binds) the bottom-group tab of one sub-agent.</summary>
    private void OpenSubAgentTab(SubAgentViewModel agent, bool activate = true)
    {
        Workbench.OpenTab(
            Workbench.BottomTabs,
            WorkbenchIds.SubAgentTab(agent.SessionId, agent.AgentId),
            TabKind.SubAgent,
            agent,
            agent.TabTitle,
            activate);
    }

    /// <summary>
    /// Brings the bottom group in line with the active session: the finished dropdown, the manual collapse state (which
    /// belongs to the session, so it survives a switch), and one tab per live sub-agent. Tabs of another session and tabs
    /// whose sub-agent is gone leave the group; a read-only tab chosen from the dropdown stays until it is closed. A
    /// minimized group keeps its whole title bar - tabs, the finished menu and the new-terminal tool included.
    /// </summary>
    private void SyncSubAgentRegion()
    {
        var session = activeSession;
        if (!ReferenceEquals(bottomPointedAt, session))
        {
            // The group is being pointed at a (possibly another) session: its wish takes over, and a hand-opened empty
            // body from the session before is a moment that does not travel along.
            bottomPointedAt = session;
            Workbench.DropBottomHandOpen();
        }

        SyncFinishedMenu(session);
        if (session is null)
        {
            PruneSubAgentTabs(null, []);
            SyncTreeActiveAgent();
            return;
        }

        // The restored layout owns each session's first attach: a session stores no collapse of its own, so without this the
        // bottom group would pop open on every start no matter what the snapshot said. Every session adopts once so merely
        // visiting another one cannot push its default minimized wish over a restored manual expansion; after adoption this
        // session's own choice wins, which is what keeps a hand-minimized area minimized when the user switches back to it.
        AdoptBottomGroupState(session, Workbench.IsBottomMinimized);

        Workbench.IsBottomMinimized = session.SubAgentsCollapsed;

        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in session.SubAgents)
        {
            live.Add(agent.AgentId);
        }

        PruneSubAgentTabs(session, live);

        foreach (var agent in session.SubAgents)
        {
            // Docking a child never activates it: the roster holds finished children too now, and syncing on every
            // member change would otherwise drag the user's selection onto the last one in the list. A tab that just
            // started announces itself through OpenSubAgentTabAsync instead.
            OpenSubAgentTab(agent, activate: false);
        }

        // The chip's accent reads the real thing, not the wish: a session whose sub-agents have all left the roster docks
        // no tab, so the group folds to its title bar (its finished menu stays) and the accent rests until a tab lands
        // again - while the click stays live either way. A child that finished a moment ago is still on the roster, so
        // its tab is still there.
        session.SubAgentRegionOpen = Workbench.IsBottomBodyOpen;
        SyncTreeActiveAgent();
    }

    /// <summary>
    /// Re-reads the tree's current sub-agent row from the bottom group once the tab set has settled. Pruning closes tabs, and
    /// closing the active one activates a neighbour - which re-announces that neighbour as "on screen" while it still belongs
    /// to the session that just left; an emptied group reports nothing at all, because a null active tab raises no change.
    /// Taking the group's real state last is what keeps the tree free of a row the user cannot see.
    /// </summary>
    private void SyncTreeActiveAgent()
    {
        if (Workbench.BottomTabs.ActiveTab?.Content is SubAgentViewModel agent)
        {
            SetTreesActiveAgent(agent.SessionId, agent.AgentId);
            return;
        }

        SetTreesActiveAgent(null, null);
    }

    private void PruneSubAgentTabs(SessionWorkspaceViewModel? session, HashSet<string> live)
    {
        var tabs = Workbench.BottomTabs.Tabs;
        for (var i = tabs.Count - 1; i >= 0; i--)
        {
            if (tabs[i].Content is not SubAgentViewModel agent)
            {
                continue;
            }

            var sameSession = session is not null &&
                              string.Equals(agent.SessionId, session.SessionId, StringComparison.Ordinal);
            if (!sameSession || (!live.Contains(agent.AgentId) && !agent.IsReadOnly))
            {
                // A close the shell decided on says nothing about the topic: only the user's own close retires a child.
                prunedSubAgentTabs.Add(agent);
                Workbench.CloseTab(tabs[i]);
            }
        }
    }

    /// <summary>Points the bottom group's finished dropdown at the active session; without one it shows an empty menu.</summary>
    private void SyncFinishedMenu(SessionWorkspaceViewModel? session)
    {
        var menu = session?.FinishedMenu ?? emptyFinishedMenu;
        var tools = Workbench.BottomTabs.HeaderTools;
        if (tools.Count != 2 || !ReferenceEquals(tools[0], menu) || !ReferenceEquals(tools[1], newTerminalButton))
        {
            tools.Clear();
            tools.Add(menu);
            tools.Add(newTerminalButton);
        }

        WatchFinishedMenu(session, menu);
    }

    /// <summary>The bottom group's "new terminal" tool; rebuilt on a language switch so its tooltip follows.</summary>
    private PanelToolButton CreateNewTerminalButton() =>
        new(NewTerminalToolId, TerminalStrings.TerminalNew, "IconPlus", NewTerminalCommand);

    /// <summary>
    /// The project panel's primary tool: adding a project. It is the only way to add one - the button that used to sit at the
    /// top of the panel body repeated this action a few pixels below it - so it is the one icon of the bar drawn in the accent
    /// colour. Its size is the bar's own: a hero icon beside 14 px ones reads as a second, larger bar.
    /// </summary>
    private PanelToolButton CreateAddProjectTool() =>
        new(AddProjectToolId, ProjectStrings.ProjectAddProjectTooltip, "IconProjectNew", Projects.AddProjectCommand)
        {
            IsAccent = true,
        };

    /// <summary>The project panel's refresh tool; rebuilt on a language switch so its tooltip follows.</summary>
    private PanelToolButton CreateRefreshProjectsTool() =>
        new(RefreshProjectsToolId, ProjectStrings.ProjectRefreshProjectsName, "IconRefresh", Projects.RefreshCommand);

    /// <summary>
    /// The general-chats panel's "new chat" tool. It is the panel's primary action, so it wears the same accent colour as the
    /// projects panel's add-project tool; rebuilt on a language switch so its tooltip follows.
    /// </summary>
    private PanelToolButton CreateNewGeneralSessionTool() =>
        new(NewGeneralSessionToolId, ProjectStrings.ProjectNewGeneralSession, "IconPlus", GeneralChats.GeneralSessionCommand)
        {
            IsAccent = true,
        };

    /// <summary>
    /// Replaces the left column's header tools in place, keeping their positions in the two title bars: a language switch
    /// rebuilds each tool because its tooltip is a resolved string.
    /// </summary>
    private void RefreshProjectTools()
    {
        var tools = Workbench.ProjectPanel.HeaderTools;
        if (addProjectTool is { } projectTool && tools.IndexOf(projectTool) is var projectIndex && projectIndex >= 0)
        {
            addProjectTool = CreateAddProjectTool();
            tools[projectIndex] = addProjectTool;
        }

        if (refreshProjectsTool is { } refreshTool && tools.IndexOf(refreshTool) is var refreshIndex && refreshIndex >= 0)
        {
            refreshProjectsTool = CreateRefreshProjectsTool();
            tools[refreshIndex] = refreshProjectsTool;
        }

        if (Workbench.GeneralPanel is not { } generalPanel)
        {
            return;
        }

        var generalTools = generalPanel.HeaderTools;
        if (newGeneralSessionTool is { } sessionTool && generalTools.IndexOf(sessionTool) is var sessionIndex && sessionIndex >= 0)
        {
            newGeneralSessionTool = CreateNewGeneralSessionTool();
            generalTools[sessionIndex] = newGeneralSessionTool;
        }
    }

    /// <summary>
    /// Runs <paramref name="program"/> (the executable, then its arguments) as its own terminal tab in the active session,
    /// so the user can answer its questions there; no shell parses it. <paramref name="ended"/> runs on the UI thread once the
    /// program has exited or could not start. False when there is no active session.
    /// </summary>
    /// <summary>Runs <paramref name="program"/> in a new terminal tab without environment overrides.</summary>
    private bool RunInNewTerminal(IReadOnlyList<string> program, Action ended) =>
        OpenProgramTerminal(program, environment: null, ended);

    /// <summary>Runs <paramref name="program"/> in a new terminal tab with sign-in environment overrides.</summary>
    private bool RunInNewTerminal(
        IReadOnlyList<string> program,
        IReadOnlyDictionary<string, string> environment,
        Action ended) =>
        OpenProgramTerminal(program, environment, ended);

    private bool OpenProgramTerminal(
        IReadOnlyList<string> program,
        IReadOnlyDictionary<string, string>? environment,
        Action ended)
    {
        if (terminals.OpenTerminal(program, environment) is not { } terminal)
        {
            return false;
        }

        void OnStatus(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TerminalViewModel.Status) && terminal.Status is TerminalStatus.Exited or TerminalStatus.Failed)
            {
                terminal.PropertyChanged -= OnStatus;
                ended();
            }
        }

        terminal.PropertyChanged += OnStatus;
        return true;
    }

    /// <summary>Opens a terminal in the active session, or says in the status bar why it cannot.</summary>
    private void OpenTerminal()
    {
        if (terminals.OpenTerminal() is null)
        {
            Status.SetWorkspaceProblem(TerminalStrings.TerminalFailureNoSessionText());
        }
    }

    /// <summary>
    /// Follows the watched menu and its session into <see cref="TabGroupModel.KeepsVisibleWhenEmpty"/>: the bottom group
    /// stays in the layout while the session has any sub-agent activity at all, so its title bar - with the restore button
    /// that opens even an empty body - never leaves with it.
    /// </summary>
    private void WatchFinishedMenu(SessionWorkspaceViewModel? session, FinishedSubAgentsViewModel menu)
    {
        if (!ReferenceEquals(watchedFinishedMenu, menu))
        {
            if (watchedFinishedMenu is not null)
            {
                watchedFinishedMenu.Items.CollectionChanged -= OnFinishedItemsChanged;
            }

            watchedFinishedMenu = menu;
            menu.Items.CollectionChanged += OnFinishedItemsChanged;
        }

        watchedMenuSession = session;
        UpdateBottomGroupContent();
    }

    private void OnFinishedItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateBottomGroupContent();

    private void UpdateBottomGroupContent() =>
        Workbench.BottomTabs.KeepsVisibleWhenEmpty = KeepsBottomGroupVisible(watchedFinishedMenu, watchedMenuSession);

    /// <summary>
    /// Whether the bottom group must stay in the layout with no tab docked: a finished sub-agent the title bar can still
    /// open, a live-roster child whose tab the user closed or floated while it runs, or an active background job whose
    /// tab was floated - its tab comes back when the run ends, and until then the group folds to its title bar instead of
    /// taking the restore button with it. A session without any background-task activity gives the group nothing to carry,
    /// so it leaves the layout as before.
    /// </summary>
    internal static bool KeepsBottomGroupVisible(FinishedSubAgentsViewModel? menu, SessionWorkspaceViewModel? session) =>
        menu is { Items.Count: > 0 } || session is { HasSubAgents: true } || session is { HasBackgroundJobs: true };

    /// <summary>
    /// The bottom group's own restore button minimizes it; the session keeps that state so it is not popped up again. Its
    /// body coming and going (a tab docks, the last one leaves) is mirrored too, for the composer's chip: the accent follows
    /// whether the body is on screen - the click itself is always live, so it needs no gate.
    /// </summary>
    private void OnWorkbenchPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkbenchLayout.IsBottomBodyOpen))
        {
            if (activeSession is { } open)
            {
                open.SubAgentRegionOpen = Workbench.IsBottomBodyOpen;
            }

            return;
        }

        if (e.PropertyName != nameof(WorkbenchLayout.IsBottomMinimized) || activeSession is not { } session)
        {
            // The restored layout announces its own state before any session is attached; each session adopts that state
            // on its first sync, so an announcement without a session must not count as the session having chosen.
            return;
        }

        session.BottomMinimizeAdopted = true;
        if (session.SubAgentsCollapsed != Workbench.IsBottomMinimized)
        {
            session.SubAgentsCollapsed = Workbench.IsBottomMinimized;
        }
    }

    /// <summary>
    /// Hands the restored layout's bottom-group state to <paramref name="session"/> once; afterwards the session's own
    /// wish wins. Trying to adopt again leaves a manual choice unchanged.
    /// </summary>
    internal static void AdoptBottomGroupState(SessionWorkspaceViewModel session, bool layoutMinimized)
    {
        if (session.BottomMinimizeAdopted)
        {
            return;
        }

        session.BottomMinimizeAdopted = true;
        session.SubAgentsCollapsed = layoutMinimized;
    }

    private void OnTabClosed(object? sender, TabModel tab)
    {
        if (tab.Content is FileDocumentViewModel file)
        {
            file.PropertyChanged -= OnFileDocumentChanged;
            file.PinPreviewTabRequested -= OnFileDocumentPinRequested;
            DetachEditorNavigation(file);
            file.DisposeReview();
            _ = file.ReleaseDocumentAsync();
        }

        if (tab.Kind == TabKind.Session && tab.Content is SessionWorkspaceViewModel session)
        {
            session.TabTitleChanged -= OnSessionTabTitleChanged;
            session.TitleChanged -= OnSessionTitleChanged;
            openTabs.Remove(session.SessionId);

            if (!session.HasActiveTurn)
            {
                ReleaseClosedSession(session);
            }
        }

        if (tab.Kind == TabKind.SubAgent && tab.Content is SubAgentViewModel agent)
        {
            // Closing a child's own tab is the user ending that topic: it leaves the roster now instead of when its reuse
            // window closes, and its report moves to the finished menu. Core still holds the instance, so the scheduler may
            // hand it the next task of the same kind - that pulls it back out of the menu and re-docks the tab.
            // Remove() consumes the marker of a bookkeeping close; a read-only tab is already retired.
            var pruned = prunedSubAgentTabs.Remove(agent);
            if (!pruned && !agent.IsReadOnly && sessions.TryGetValue(agent.SessionId, out var owner))
            {
                owner.RetireSubAgent(agent);
            }
            else if (agent.IsReadOnly)
            {
                // A history tab that was opened from the finished menu is closed: its replayed transcript goes unless the
                // scheduler may still resume this child (a resumed run must continue the same transcript and round counter).
                if (sessions.TryGetValue(agent.SessionId, out var historyOwner))
                {
                    historyOwner.OnReadOnlySubAgentTabClosed(agent);
                }
                else
                {
                    agent.UnloadTranscript();
                }
            }
        }

        ScheduleLayoutSave();
    }

    private void OnLayoutChanged(object? sender, EventArgs e) => ScheduleLayoutSave();

    private void OnActiveTabChanged(object? sender, TabModel tab)
    {
        ScheduleLayoutSave();

        // The tree mirrors what is on screen: a sub-agent tab marks its row, anything else clears the mark.
        var subAgent = tab.Content as SubAgentViewModel;
        SetTreesActiveAgent(subAgent?.SessionId, subAgent?.AgentId);

        if (tab.Content is not SessionWorkspaceViewModel session)
        {
            return;
        }

        // The tab that is on screen has nothing unread: the mark it may carry goes now - an agent session's ended turn and a
        // receipt another session delivered to this one both raise the same one - and its tree row with it. The row is cleared
        // unconditionally, not by the flag: a tab closed before it was ever looked at took the flag with it, and the row the
        // direct write left behind would otherwise outlive the view that explains it.
        session.MarkSeen();
        SetSessionUnread(session.SessionId, unread: false);
        PersistUnread(session.SessionId, unread: false, "desktop");

        if (!ReferenceEquals(session, activeSession))
        {
            ActiveSession = session;
        }
    }
}
