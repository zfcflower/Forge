using System.Globalization;
using System.Collections.Concurrent;
using System.Text;
using CushtyUI;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Cushty.Backend;
using Forge.App.Cushty.Models;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;
using Forge.IO;
using Forge.Logging;
using Forge.UI.Cushty;

using Forge.App.Localization;

namespace Forge.App.Cushty.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private sealed record BufferedTurnStart(
        long TurnGeneration,
        ForgeConfiguredModel Model,
        string UserText,
        IReadOnlyList<ContentBlock>? Attachments,
        IReadOnlyList<ContentBlock>? MentionBlocks,
        string PromptHistoryText);

    private long _turnSequence;

    /// <summary>
    /// The sessions a turn is running in that is not the one on screen. Concurrent because the delivery seam reads it from
    /// the worker thread that asks whether a session is busy (<c>ISessionMessageEndpoint.IsBusy</c>); every write still
    /// happens on the UI thread.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _backgroundTurnsRunning = new(StringComparer.Ordinal);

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
        AgentDefinition rootDefinition,
        Action<AgentEvent>? observe = null,
        TaskCompletionSource<DeliveredTurnResult>? completion = null)
    {
        var backend = _backend;
        if (backend is null)
        {
            return;
        }

        var ended = new DeliveredTurnResult(SessionReplyStatus.Completed, null);
        _ = Task.Run(async () =>
        {
            try
            {
                await backend.RunAgentTurnAsync(
                    session,
                    selectedModel,
                    effort,
                    message,
                    ev =>
                    {
                        observe?.Invoke(ev);
                        EnqueueAgentEvent(ev, selectedModel, session.Id, turnGen);
                    },
                    (req, approvalId) => EnqueueUiUpdate(() => HandleLiveApprovalRequest(session.Id, req, approvalId)),
                    rootDefinition: rootDefinition,
                    onQuestionRequested: (request, questionId) => EnqueueUiUpdate(() => HandleLiveQuestionRequest(session.Id, request, questionId)),
                    onSessionEvent: ev => EnqueueAgentEvent(ev, selectedModel, session.Id, turnGen, sessionOwned: true)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                ended = new DeliveredTurnResult(SessionReplyStatus.Stopped, Loc.Instance["settings.mcp.row.stopped"]);
                EnqueueUiUpdate(() =>
                {
                    if (string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal))
                    {
                        if (turnGen == Interlocked.Read(ref _turnGeneration) &&
                            _liveTurn is { Finalized: false } turn && turn.SessionId == session.Id)
                        {
                            FinalizeLiveTurn(turn, ForgeTurnStatus.Stopped, Loc.Instance["settings.mcp.row.stopped"], Loc.Instance["settings.mcp.row.stopped"], null);
                        }

                        _isRunning = false;
                        _statusMessage = "已停止当前生成";
                    }
                    else
                    {
                        BufferInactiveSessionTurnTerminal(session.Id, turnGen, ForgeTurnStatus.Stopped, Loc.Instance["settings.mcp.row.stopped"], Loc.Instance["settings.mcp.row.stopped"], null);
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
                        if (turnGen == Interlocked.Read(ref _turnGeneration) &&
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
                        BufferInactiveSessionTurnTerminal(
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
                    var isFacingSession = string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal);

                    if (isFacingSession)
                    {
                        if (turnGen == Interlocked.Read(ref _turnGeneration))
                        {
                            _isRunning = false;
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
                        if (refreshError is not null)
                        {
                            _statusMessage = "刷新工作区状态失败：" + refreshError;
                        }

                        RefreshTelemetryText();
                        RebuildSessionHistoryEntries();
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
                    completion?.TrySetResult(ended);
                });
            }
        });
    }

    private bool TryDispatchBackgroundQueuedPrompt(string sessionId) =>
        TryDispatchBackgroundQueuedPromptCore(sessionId, launchBackend: true);

    private bool TryDispatchBackgroundQueuedPromptCore(string sessionId, bool launchBackend)
    {
        if (_backend is null || string.IsNullOrEmpty(sessionId) ||
            string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal) ||
            _backgroundTurnsRunning.ContainsKey(sessionId) ||
            !_sessionUiStates.TryGetValue(sessionId, out var uiState) ||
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
        var rootDefinition = BuildLiveRootDefinition(model, effort, composerState.AgentKind, composerState.DiscoveredSkills);
        var turnGen = NextTurnGeneration();
        uiState.TurnGeneration = turnGen;
        uiState.IsRunning = true;
        uiState.RunningLiveSessionId = sessionId;
        EnqueueBufferedSessionEntry(
            sessionId,
            new BufferedTurnStart(
                turnGen,
                model,
                displayText,
                prompt.Attachments.Count > 0 ? prompt.Attachments : null,
                prompt.MentionBlocks.Count > 0 ? prompt.MentionBlocks : null,
                prompt.Text));
        PersistAttachmentsForSessionInBackground(session, prompt.Attachments);
        if (launchBackend)
        {
            _backgroundTurnsRunning.TryAdd(sessionId, 0);
            LaunchLiveTurnBackend(session, model, effort, message, turnGen, rootDefinition);
        }

        return true;
    }

    private void ReplayBufferedTurnStart(string sessionId, BufferedTurnStart start)
    {
        Interlocked.Exchange(ref _turnGeneration, start.TurnGeneration);
        _isRunning = true;
        _runningLiveSessionId = sessionId;
        StartLiveTurn(
            sessionId,
            start.Model,
            start.UserText,
            start.Attachments is { Count: > 0 } ? start.Attachments : null,
            null,
            start.MentionBlocks is { Count: > 0 } ? start.MentionBlocks : null);
        RecordPromptHistory(start.PromptHistoryText);
        _statusMessage = "正在调用 " + start.Model.DisplayName + "…";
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

    private static ComposerPromptState? TakeBackgroundQueuedPrompt(CachedComposerState composerState)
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
