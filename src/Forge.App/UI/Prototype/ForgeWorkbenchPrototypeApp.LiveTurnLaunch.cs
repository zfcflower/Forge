using System.Globalization;
using System.Collections.Concurrent;
using System.Text;
using CushtyUI;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;
using Forge.IO;
using Forge.Logging;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private long _turnSequence;

    /// <summary>
    /// The sessions a turn is running in that is not the one on screen. Concurrent because the delivery seam reads it from
    /// the worker thread that asks whether a session is busy (<c>ISessionMessageEndpoint.IsBusy</c>); every write still
    /// happens on the UI thread.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _backgroundTurnsRunning = new(StringComparer.Ordinal);

    /// <summary>
    /// The sessions this window has launched a turn for whose run has not unwound yet. Only the launch's own teardown
    /// removes an entry, so a stale-busy sweep can tell a mark it may drop from one a launch still stands on: between
    /// the launch and the backend registering its turn, <c>HasActiveTurn</c> is still false.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _turnsInFlight = new(StringComparer.Ordinal);

    private long NextTurnGeneration() => Interlocked.Increment(ref _turnSequence);

    /// <summary>
    /// Runs one live turn's backend call. <paramref name="observe"/> sees every event before the transcript does (a delivery
    /// reads the turn's report off it); <paramref name="completion"/> is answered when the run has ended and the session
    /// reads idle again (a delivered turn waits for that instead of polling).
    /// </summary>
    private void LaunchLiveTurnBackend(
        SessionInfo session,
        ForgeConfiguredModel selectedModel,
        ThinkingEffort effort,
        ChatMessage message,
        long turnGen,
        AgentDefinition? rootDefinition,
        Action<AgentEvent>? observe = null,
        TaskCompletionSource<DeliveredTurnResult>? completion = null,
        bool generateTitle = true,
        bool receiptTurn = false,
        bool unattended = false,
        CancellationToken externalCt = default)
    {
        var backend = _backend;
        if (backend is null)
        {
            return;
        }

        // Every window turn is marked busy from launch until its run finishes, including one that starts on the active
        // tab and later becomes a parked background turn; IsBusy and the sidebar running mark read this table.
        _backgroundTurnsRunning.TryAdd(session.Id, 0);
        _turnsInFlight.TryAdd(session.Id, 0);
        var ended = new DeliveredTurnResult(SessionReplyStatus.Completed, null);
        var pendingMessage = message;
        message = null!;
        _ = Task.Run(async () =>
        {
            // The turn itself observes externalCt through RunAgentTurnAsync; the background task always runs to its
            // finally block so the UI is told the session went idle even when the automation was cancelled.
            try
            {
                var initial = pendingMessage;
                pendingMessage = null!;
                var prepared = await backend.ExternalizeUserMessageAsync(initial, CancellationToken.None).ConfigureAwait(false);
                initial = null!;
                await backend.RunAgentTurnAsync(
                    session,
                    selectedModel,
                    effort,
                    prepared,
                    ev =>
                    {
                        observe?.Invoke(ev);
                        EnqueueAgentEvent(ev, selectedModel, session.Id, turnGen);
                    },
                    unattended
                        ? (_, approvalId) => backend.ResolveApproval(approvalId, allow: false)
                        : (req, approvalId) => EnqueueUiUpdate(() => HandleLiveApprovalRequest(session.Id, req, approvalId)),
                    rootDefinition: rootDefinition,
                    onQuestionRequested: unattended
                        ? (_, questionId) => backend.ResolveQuestionCallback(questionId, UserQuestionResponse.Declined)
                        : (request, questionId) => EnqueueUiUpdate(() => HandleLiveQuestionRequest(session.Id, request, questionId)),
                    onSessionEvent: ev => EnqueueAgentEvent(ev, selectedModel, session.Id, turnGen, sessionOwned: true),
                    generateTitle: generateTitle,
                    receiptTurn: receiptTurn,
                    externalCt: externalCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                ended = new DeliveredTurnResult(SessionReplyStatus.Stopped, Loc.Instance["settings.mcp.row.stopped"]);
                EnqueueUiUpdate(() =>
                {
                    if (string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal))
                    {
                        if (turnGen == KnownTurnGeneration(session.Id) &&
                            _liveTurn is { Finalized: false } turn && turn.SessionId == session.Id)
                        {
                            FinalizeLiveTurn(turn, ForgeTurnStatus.Stopped, Loc.Instance["settings.mcp.row.stopped"], Loc.Instance["settings.mcp.row.stopped"], null);
                        }

                        _isRunning = false;
                        _statusMessage = "已停止当前生成";
                    }
                    else
                    {
                        ApplyParkedSessionTurnTerminal(session.Id, turnGen, ForgeTurnStatus.Stopped, Loc.Instance["settings.mcp.row.stopped"], Loc.Instance["settings.mcp.row.stopped"], null);
                    }
                });
            }
            catch (Exception ex)
            {
                ended = new DeliveredTurnResult(SessionReplyStatus.Failed, ex.Message);
                EnqueueUiUpdate(() =>
                {
                    if (string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal))
                    {
                        if (turnGen == KnownTurnGeneration(session.Id) &&
                            _liveTurn is { Finalized: false } turn && turn.SessionId == session.Id)
                        {
                            FinalizeLiveTurn(turn, ForgeTurnStatus.Failed, Loc.Instance["automations.settings.status.failed"], "本轮无法运行：" + ex.Message, ex.Message);
                        }

                        _isRunning = false;
                        _statusMessage = "调用失败：" + ex.Message;
                        RefreshTelemetryText();
                    }
                    else
                    {
                        ApplyParkedSessionTurnTerminal(
                            session.Id,
                            turnGen,
                            ForgeTurnStatus.Failed,
                            Loc.Instance["automations.settings.status.failed"],
                            "本轮无法运行：" + ex.Message,
                            ex.Message);
                    }
                });
            }
            finally
            {
                IReadOnlyList<TodoItem>? todos = null;
                IReadOnlyList<TodoGroup>? todoGroups = null;
                ForgeGitChangeSnapshot? git = null;
                string? refreshError = null;
                try
                {
                    todos = await backend.LoadTodosAsync(session.Id).ConfigureAwait(false);
                    todoGroups = await backend.LoadTodoGroupsAsync(session.Id).ConfigureAwait(false);
                    git = await backend.LoadGitChangesAsync(session.WorkspacePath).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    refreshError = ex.Message;
                }

                EnqueueUiUpdate(() =>
                {
                    _backgroundTurnsRunning.TryRemove(session.Id, out _);
                    _turnsInFlight.TryRemove(session.Id, out _);
                    var isFacingSession = string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal);

                    if (isFacingSession)
                    {
                        // The round the view follows is over: clear its running mark unless a newer round of this session
                        // is really in flight (the backend holds it). Judging by the generation alone left the mark
                        // standing when another session's turn moved the generation, and a session the window reads
                        // busy takes neither a receipt nor a new turn.
                        if (turnGen == KnownTurnGeneration(session.Id) || !backend.HasActiveTurn(session.Id))
                        {
                            _isRunning = false;
                            if (string.Equals(_runningLiveSessionId, session.Id, StringComparison.Ordinal))
                            {
                                _runningLiveSessionId = null;
                            }
                        }

                        if (todos is not null)
                        {
                            ApplyLiveTodos(todos, todoGroups ?? []);
                        }

                        if (git is not null)
                        {
                            ApplyGitSnapshot(git);
                        }

                        LoadLiveArtifactsTree(session.WorkspacePath);
                        RequestReviewReload();
                        LoadLiveReviewMarks();
                        if (refreshError is not null)
                        {
                            _statusMessage = "刷新工作区状态失败：" + refreshError;
                        }

                        RefreshTelemetryText();
                        RebuildSessionHistoryEntries();
                    }
                    else if (_sessionUiStates.TryGetValue(session.Id, out var bgState) &&
                             (bgState.TurnGeneration == turnGen || !backend.HasActiveTurn(session.Id)))
                    {
                        // Whatever generation the parked snapshot holds, this round is over and no newer one of this
                        // session is running: the parked view's mark must go, or coming back to the session finds it
                        // still reading "running" with nothing to take a receipt.
                        bgState.IsRunning = false;
                        if (string.Equals(bgState.RunningLiveSessionId, session.Id, StringComparison.Ordinal))
                        {
                            bgState.RunningLiveSessionId = null;
                        }
                    }

                    EvictExcessSessionUiStates();

                    if (_activeLiveSession is { } activeForRefresh)
                    {
                        ReloadLiveSidebarAsync(activeForRefresh.Id, openPreferred: false, null);
                    }
                    else
                    {
                        RefreshLiveSidebarTree();
                    }

                    NotifyTodoTurnCompleted(session.Id);
                    if (isFacingSession)
                    {
                        TryDispatchNextQueuedPromptCore();
                    }
                    else
                    {
                        TryDispatchBackgroundQueuedPrompt(session.Id);
                    }

                    // The session reads idle again from here: anyone waiting to hand it a turn looks now, and a delivered
                    // turn's own caller is answered.
                    SignalSessionIdle(session.Id);
                    FlushPendingSessionMessages(session.Id);
                    completion?.TrySetResult(ended);
                });
            }
        }, CancellationToken.None);
    }

    private bool TryDispatchBackgroundQueuedPrompt(string sessionId) =>
        TryDispatchBackgroundQueuedPromptCore(sessionId, launchBackend: true);

    private bool TryDispatchBackgroundQueuedPromptCore(string sessionId, bool launchBackend)
    {
        if (_backend is null || string.IsNullOrEmpty(sessionId) ||
            string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal) ||
            _backgroundTurnsRunning.ContainsKey(sessionId) ||
            !_composerSessionStates.TryGetValue(sessionId, out var composerState))
        {
            return false;
        }

        var session = FindLiveSessionInfoById(sessionId);
        if (session is null || session.Status != SessionStatus.Active || IsBackgroundSessionWorkspaceBlocked(session))
        {
            return false;
        }

        var model = ResolveBackgroundSessionModel(session, composerState);
        if (model is null || !model.IsConfigured)
        {
            return false;
        }

        var prompt = TakeBackgroundQueuedPrompt(composerState);
        if (prompt is null)
        {
            return false;
        }

        var effort = composerState.SelectedEffort;
        var displayText = GetComposerRowDisplayText(prompt);
        var message = BuildComposerChatMessage(prompt);
        var synthetic = ForgeSyntheticNotice.TryCreate(message);
        var rootDefinition = BuildLiveRootDefinition(model, effort, composerState.AgentKind, composerState.DiscoveredSkills);
        var turnGen = NextTurnGeneration();
        _backend.Runtime.EnsureAutomationRuntime().OnUserTurnStarted(sessionId);
        TryStartParkedBackgroundTurn(
            sessionId,
            turnGen,
            model,
            displayText,
            message.Content,
            prompt.MentionBlocks,
            prompt.Text,
            synthetic);
        PersistAttachmentsForSessionInBackground(session, prompt.Attachments);
        if (launchBackend)
        {
            _backgroundTurnsRunning.TryAdd(sessionId, 0);
            LaunchLiveTurnBackend(
                session,
                model,
                effort,
                message,
                turnGen,
                rootDefinition,
                generateTitle: !prompt.Receipt,
                receiptTurn: prompt.Receipt);
        }

        return true;
    }

    /// <summary>
    /// Draws the prompt row of a turn that starts in a session the window is not showing into that session's own view, so
    /// coming back to it finds the turn from its first row instead of an empty transcript.
    /// </summary>
    private bool TryStartParkedBackgroundTurn(
        string sessionId,
        long turnGen,
        ForgeConfiguredModel model,
        string displayText,
        IReadOnlyList<ContentBlock>? attachments,
        IReadOnlyList<ContentBlock>? mentionBlocks,
        string promptHistoryText,
        ForgeSyntheticNoticeContent? synthetic = null,
        string? origin = null)
    {
        if (!EnterParkedSessionView(sessionId))
        {
            return false;
        }

        try
        {
            SetLiveTurnGeneration(sessionId, turnGen);
            _isRunning = true;
            _runningLiveSessionId = sessionId;
            if (!string.IsNullOrEmpty(origin))
            {
                AddComposerNoticeRow(Loc.Instance.Format("automations.session.origin", origin), false);
            }

            StartLiveTurn(
                sessionId,
                model,
                displayText,
                attachments is { Count: > 0 } ? attachments : null,
                null,
                mentionBlocks is { Count: > 0 } ? mentionBlocks : null,
                synthetic);
            if (promptHistoryText.Length > 0)
            {
                RecordPromptHistory(promptHistoryText);
            }

            _statusMessage = "正在调用 " + model.DisplayName + "…";
            return true;
        }
        finally
        {
            ExitParkedSessionView();
        }
    }

    private SessionInfo? FindLiveSessionInfoById(string sessionId)
    {
        for (var i = 0; i < _liveSessions.Count; i++)
        {
            if (string.Equals(_liveSessions[i].Id, sessionId, StringComparison.Ordinal))
            {
                return _liveSessions[i];
            }
        }

        for (var i = 0; i < _regularChats.Count; i++)
        {
            if (_regularChats[i].LiveSession is { } session &&
                string.Equals(session.Id, sessionId, StringComparison.Ordinal))
            {
                return session;
            }
        }

        return null;
    }

    private bool IsBackgroundSessionWorkspaceBlocked(SessionInfo session)
    {
        if (_sidebarHandingOverSessionIds.Contains(session.Id))
        {
            return true;
        }

        var directory = session.WorktreePath is { Length: > 0 } worktree ? worktree : session.WorkspacePath;
        return SidebarDirectoryConflicted(directory) || SidebarOperating(directory);
    }

    private ForgeConfiguredModel? ResolveBackgroundSessionModel(SessionInfo session, CachedComposerState composerState)
    {
        if (composerState.SelectedModelId.Length > 0)
        {
            for (var i = 0; i < _configuredModels.Count; i++)
            {
                var model = _configuredModels[i];
                if (model.IsConfigured &&
                    string.Equals(model.ModelId, composerState.SelectedModelId, StringComparison.Ordinal) &&
                    (composerState.SelectedProviderId.Length == 0 ||
                     string.Equals(model.ProviderId, composerState.SelectedProviderId, StringComparison.Ordinal)))
                {
                    return model;
                }
            }
        }

        if (session.Model is { Model.Length: > 0 } stored)
        {
            for (var i = 0; i < _configuredModels.Count; i++)
            {
                var model = _configuredModels[i];
                if (model.IsConfigured &&
                    string.Equals(model.ModelId, stored.Model, StringComparison.Ordinal) &&
                    (string.IsNullOrWhiteSpace(stored.ProviderId) ||
                     string.Equals(model.ProviderId, stored.ProviderId, StringComparison.Ordinal)))
                {
                    return model;
                }
            }
        }

        return null;
    }

    private ComposerPromptState? TakeBackgroundQueuedPrompt(CachedComposerState composerState)
    {
        if (composerState.RedirectPrompt is { } redirect)
        {
            composerState.RedirectPrompt = null;
            if (composerState.Queue is { } queued)
            {
                queued.Paused = 0;
            }

            return redirect;
        }

        var queue = composerState.Queue;
        if (queue is null)
        {
            return null;
        }

        List<ComposerQueueEntry>? leftover = null;
        for (var i = 0; i < queue.Entries.Count; i++)
        {
            if (queue.Entries[i].IsInterjection)
            {
                (leftover ??= []).Add(queue.Entries[i]);
            }
        }

        if (leftover is { Count: > 0 })
        {
            for (var i = 0; i < leftover.Count; i++)
            {
                queue.Entries.Remove(leftover[i]);
            }

            for (var i = leftover.Count - 1; i >= 0; i--)
            {
                var entry = leftover[i];
                entry.IsInterjection = false;
                entry.InterjectionHandle = null;
                ChangeComposerQueueInboxDelivery(entry, SessionInboxDelivery.Queue);
                queue.Entries.Insert(0, entry);
            }
        }

        if (queue.Paused != 0)
        {
            return null;
        }

        for (var i = 0; i < queue.Entries.Count; i++)
        {
            if (queue.Entries[i].IsInterjection)
            {
                continue;
            }

            var entry = queue.Entries[i];
            entry.OnWithdrawn = null;
            RemoveComposerQueueInbox(entry);
            queue.Entries.RemoveAt(i);
            queue.Paused = 0;
            return PromptFromQueueEntry(entry);
        }

        return null;
    }

    private static void PersistAttachmentsForSessionInBackground(SessionInfo session, IReadOnlyList<ContentBlock> attachments)
    {
        if (attachments.Count == 0)
        {
            return;
        }

        var workspace = string.IsNullOrWhiteSpace(session.WorkingDirectory)
            ? session.WorkspacePath
            : session.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                ForgeAttachmentFiles.Persist(attachments, workspace);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                ForgeLog.Warn("composer", "attachments could not be persisted: " + ex.Message, ex);
            }
        });
    }
}
