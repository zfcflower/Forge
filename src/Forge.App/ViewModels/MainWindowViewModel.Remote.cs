using System.Text.Json;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Remote;
using Forge.App.Services;
using Forge.Core.Agents;
using Forge.Core.Storage;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed record RemoteLiveState(
    bool Running,
    bool Compacting,
    bool Rewinding,
    bool QueuePaused,
    int Queued,
    string? Draft,
    string? Model,
    string? ProviderId,
    string? Agent,
    double Thinking);

internal sealed record RemoteStopData(
    bool Interrupted,
    int SubAgents,
    int Background,
    bool Compaction,
    bool Running,
    bool IsCompacting,
    bool QueuePaused,
    int Queued);

internal sealed record RemotePendingApproval(
    string Id,
    string SessionId,
    string SessionTitle,
    string Kind,
    DateTimeOffset CreatedAt,
    string Title,
    string? ToolName,
    string? SideEffect,
    string? WorkingDirectory,
    string? ArgumentsJson,
    bool OutsideWorkspace,
    IReadOnlyList<string> Directories,
    bool CanAllowDirectories,
    string? PluginId);

internal sealed record RemoteQuestionOption(
    string Label,
    string Description,
    string? Preview,
    string? PreviewFile,
    string? PreviewBefore,
    string? RecommendedReason);

internal sealed record RemoteQuestionField(
    int Index,
    string Header,
    string Question,
    string? Preview,
    string? PreviewFile,
    string? PreviewBefore,
    bool MultiSelect,
    IReadOnlyList<RemoteQuestionOption> Options);

internal sealed record RemotePendingQuestion(
    string Id,
    string SessionId,
    string SessionTitle,
    string AgentName,
    DateTimeOffset CreatedAt,
    bool Waiting,
    IReadOnlyList<RemoteQuestionField> Questions);

/// <summary>
/// Server-side authority of the desktop-online remote API (#11): all session state and turn driving stay on the UI thread
/// of the app, and the HTTP endpoints call these methods instead of reaching into private view-model internals. The bridge
/// also fans runtime, unread, rename and approval/question events out to the API event hub and the push notification feed.
/// </summary>
internal sealed partial class MainWindowViewModel
{
    private ApiEventHub? remoteEventHub;
    private PushNotificationService? remotePush;
    private bool remoteBridgeAttached;
    private readonly HashSet<string> remoteKnownApprovalIds = new(StringComparer.Ordinal);

    internal AppComposition RemoteComposition => composition;

    internal bool RemoteClosing => disposed || closing;

    internal static Task<T> RemoteUiAsync<T>(Func<Task<T>> work) =>
        Dispatcher.UIThread.CheckAccess() ? work() : Dispatcher.UIThread.InvokeAsync(work);

    internal Task<IDisposable> AttachRemoteBridgeAsync(ApiEventHub hub, PushNotificationService push) =>
        RemoteUiAsync(() =>
        {
            ArgumentNullException.ThrowIfNull(hub);
            ArgumentNullException.ThrowIfNull(push);
            remoteEventHub = hub;
            remotePush = push;
            if (!remoteBridgeAttached)
            {
                remoteBridgeAttached = true;
                remoteKnownApprovalIds.Clear();
                if (composition.Approvals is { } approvals)
                {
                    approvals.Queue.Changed += OnRemoteApprovalQueueChanged;
                }
            }

            return Task.FromResult<IDisposable>(new RemoteBridgeLease(this, hub));
        });

    internal void DetachRemoteBridge(ApiEventHub hub)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => DetachRemoteBridge(hub));
            return;
        }

        if (!ReferenceEquals(remoteEventHub, hub))
        {
            return;
        }

        if (remoteBridgeAttached && composition.Approvals is { } approvals)
        {
            approvals.Queue.Changed -= OnRemoteApprovalQueueChanged;
        }

        remoteBridgeAttached = false;
        remoteEventHub = null;
        remotePush = null;
        remoteKnownApprovalIds.Clear();
    }

    private sealed class RemoteBridgeLease(MainWindowViewModel owner, ApiEventHub hub) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                owner.DetachRemoteBridge(hub);
            }
        }
    }

    internal void PublishRemoteEvent(string type, string? sessionId, Action<Utf8JsonWriter>? writeData = null) =>
        remoteEventHub?.Publish(type, sessionId, writeData);

    private void RemoteNotify(string? sessionId, string kind, string title, string body, string? dedupeKey)
    {
        if (remotePush is { } push)
        {
            _ = NotifyRemoteSafeAsync(push, sessionId, kind, title, body, dedupeKey);
        }
    }

    private static async Task NotifyRemoteSafeAsync(
        PushNotificationService push,
        string? sessionId,
        string kind,
        string title,
        string body,
        string? dedupeKey)
    {
        try
        {
            await push.NotifyAsync(sessionId, kind, title, body, dedupeKey, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"remote notification '{kind}' could not be recorded: {exception.Message}");
        }
    }

    // ---------------------------------------------------------------- event bridge

    private void OnRemoteApprovalQueueChanged()
    {
        if (composition.Approvals?.Queue is not { } queue)
        {
            return;
        }

        var pending = new List<ApprovalCardViewModel>(queue.Items.Count + queue.Questions.Count);
        pending.AddRange(queue.Items);
        pending.AddRange(queue.Questions);
        var currentIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var card in pending)
        {
            currentIds.Add(card.Id);
            if (remoteKnownApprovalIds.Contains(card.Id))
            {
                continue;
            }

            var kind = card is UserQuestionCardViewModel ? "question" : "approval";
            var title = card is UserQuestionCardViewModel ? "Question waiting" : "Approval required";
            var body = card switch
            {
                UserQuestionCardViewModel questionCard => questionCard.Questions.Count > 0
                    ? questionCard.Questions[0].Header + ": " + questionCard.Questions[0].Prompt
                    : card.SessionTitle,
                ToolApprovalCardViewModel tool => tool.ToolName + " - " + card.SessionTitle,
                _ => card.SessionTitle,
            };
            PublishRemoteEvent(kind + ".pending", card.SessionId, writer =>
            {
                writer.WriteString("id", card.Id);
                writer.WriteString("kind", kind);
                writer.WriteString("sessionID", card.SessionId);
            });
            RemoteNotify(card.SessionId, kind, title, body, kind + ":" + card.Id);
        }

        remoteKnownApprovalIds.RemoveWhere(id => !currentIds.Contains(id));
        remoteKnownApprovalIds.UnionWith(currentIds);
        if (remoteEventHub is { } hub)
        {
            hub.Publish("approvals.changed", null, writer =>
            {
                writer.WriteNumber("approvals", queue.Items.Count);
                writer.WriteNumber("questions", queue.Questions.Count);
            });
        }
    }

    /// <summary>Sink installed on a live tab's event funnel: forwards runtime events to the SSE hub (#17).</summary>
    internal void OnRemoteAgentEvent(string sessionId, AgentEvent value)
    {
        if (remoteEventHub is not { } hub || !hub.RecordsEvents)
        {
            return;
        }

        switch (value)
        {
            case AgentTextDelta delta:
                hub.Publish("message.delta", sessionId, writer =>
                {
                    writer.WriteString("agentId", delta.AgentId);
                    writer.WriteString("text", delta.Text);
                });
                break;
            case AgentThinkingDelta thinking:
                hub.Publish("reasoning.delta", sessionId, writer =>
                {
                    writer.WriteString("agentId", thinking.AgentId);
                    writer.WriteString("text", thinking.Text);
                });
                break;
            case AgentToolStarted started:
                hub.Publish("tool.started", sessionId, writer =>
                {
                    writer.WriteString("agentId", started.AgentId);
                    writer.WriteString("callId", started.Call.Id);
                    writer.WriteString("name", started.Call.Name);
                    writer.WriteBoolean("awaitingApproval", started.AwaitingApproval);
                    writer.WriteString("arguments", started.Call.ArgumentsJson);
                });
                break;
            case AgentToolRunning running:
                hub.Publish("tool.running", sessionId, writer =>
                {
                    writer.WriteString("agentId", running.AgentId);
                    writer.WriteString("callId", running.Call.Id);
                });
                break;
            case AgentToolFinished finished:
                hub.Publish("tool.finished", sessionId, writer =>
                {
                    writer.WriteString("agentId", finished.AgentId);
                    writer.WriteString("callId", finished.Call.Id);
                    writer.WriteString("name", finished.Call.Name);
                    writer.WriteBoolean("isError", finished.Result.IsError);
                });
                break;
            case AgentUserMessagePersisted persisted:
                hub.Publish("message.persisted", sessionId, writer =>
                {
                    writer.WriteString("agentId", persisted.AgentId);
                    writer.WriteString("role", "user");
                    writer.WriteNumber("seq", persisted.Seq);
                });
                break;
            case AgentAssistantPersisted persisted:
                hub.Publish("message.persisted", sessionId, writer =>
                {
                    writer.WriteString("agentId", persisted.AgentId);
                    writer.WriteString("role", "assistant");
                    writer.WriteNumber("seq", persisted.Seq);
                });
                break;
            case AgentToolPersisted persisted:
                hub.Publish("message.persisted", sessionId, writer =>
                {
                    writer.WriteString("agentId", persisted.AgentId);
                    writer.WriteString("role", "tool");
                    writer.WriteString("callId", persisted.CallId);
                    writer.WriteNumber("seq", persisted.Seq);
                });
                break;
            case AgentCompactionStarted started:
                hub.Publish("compaction.started", sessionId, writer =>
                {
                    writer.WriteString("agentId", started.AgentId);
                    writer.WriteString("reason", started.Reason.ToString());
                });
                break;
            case AgentCompactionEnded ended:
                hub.Publish("compaction.completed", sessionId, writer =>
                {
                    writer.WriteString("agentId", ended.AgentId);
                    writer.WriteNumber("tokensBefore", ended.TokensBefore);
                    writer.WriteNumber("tokensAfter", ended.TokensAfter);
                });
                break;
            case AgentCompactionFailed failed:
                hub.Publish("compaction.failed", sessionId, writer =>
                {
                    writer.WriteString("agentId", failed.AgentId);
                    writer.WriteString("error", failed.Error);
                });
                break;
            case AgentCompactionInterrupted interrupted:
                hub.Publish("compaction.interrupted", sessionId, writer => writer.WriteString("agentId", interrupted.AgentId));
                break;
            case AgentInterjected interjected:
                hub.Publish("inbox.delivered", sessionId, writer =>
                {
                    writer.WriteString("agentId", interjected.AgentId);
                    writer.WriteString("kind", interjected.Kind.ToString());
                });
                break;
            case AgentSubAgentStarted started:
                hub.Publish("subagent.started", sessionId, writer =>
                {
                    writer.WriteString("agentId", started.AgentId);
                    writer.WriteString("childId", started.ChildId);
                    writer.WriteString("kind", started.Kind);
                    writer.WriteString("childSessionId", started.ChildSessionId);
                });
                break;
            case AgentSubAgentFinished finished:
                hub.Publish("subagent.finished", sessionId, writer =>
                {
                    writer.WriteString("agentId", finished.AgentId);
                    writer.WriteString("status", finished.Status.ToString());
                });
                break;
            case AgentTurnCompleted completed:
                hub.Publish("turn.completed", sessionId, writer =>
                {
                    writer.WriteString("agentId", completed.AgentId);
                    writer.WriteString("stop", completed.Stop.ToString());
                });
                break;
            case AgentFailed failed:
                hub.Publish("turn.failed", sessionId, writer =>
                {
                    writer.WriteString("agentId", failed.AgentId);
                    writer.WriteString("error", failed.Error);
                });
                break;
            case AgentRetryWait retry:
                hub.Publish("turn.retry", sessionId, writer =>
                {
                    writer.WriteString("agentId", retry.AgentId);
                    writer.WriteNumber("attempt", retry.Attempt);
                    writer.WriteNumber("total", retry.Total);
                });
                break;
        }
    }

    internal void PublishTurnStarted(string sessionId) =>
        PublishRemoteEvent("turn.started", sessionId);

    internal void PublishTurnCompletedEvent(SessionWorkspaceViewModel session)
    {
        if (remoteEventHub is null)
        {
            return;
        }

        var outcome = session.LastTurnFailed ? "failed" : "completed";
        PublishRemoteEvent("turn.completed", session.SessionId, writer =>
        {
            writer.WriteString("outcome", outcome);
            writer.WriteBoolean("failed", session.LastTurnFailed);
        });
        PublishRemoteEvent("session.status", session.SessionId, writer =>
        {
            writer.WriteBoolean("running", false);
            writer.WriteBoolean("compacting", false);
        });
    }

    internal void PublishUnreadChanged(string sessionId, bool unread, string deviceId)
    {
        PublishRemoteEvent("unread", sessionId, writer =>
        {
            writer.WriteBoolean("unread", unread);
            writer.WriteString("deviceId", deviceId);
        });
    }

    /// <summary>Persists the unread flag / marks the session read by one client (#4/#25) off the UI thread.</summary>
    internal void PersistUnread(string sessionId, bool unread, string deviceId)
    {
        _ = PersistUnreadCoreAsync(sessionId, unread, deviceId);
    }

    private async Task PersistUnreadCoreAsync(string sessionId, bool unread, string deviceId)
    {
        try
        {
            if (unread)
            {
                await composition.Catalog.SetUnreadAsync(sessionId, true, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await composition.Catalog.MarkReadAsync(sessionId, deviceId, DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
            }

            PublishUnreadChanged(sessionId, unread, deviceId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"unread state of '{sessionId}' could not be persisted: {exception.Message}");
        }
    }

    internal void NotifyRemoteTurnDone(SessionWorkspaceViewModel session)
    {
        RemoteNotify(
            session.SessionId,
            "turn",
            "Turn completed",
            session.Title,
            "turn-done:" + session.SessionId + ":" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    // ---------------------------------------------------------------- UI-thread authority methods

    internal Task<RemoteLiveState?> RemoteLiveStateAsync(string sessionId) =>
        RemoteUiAsync(() =>
        {
            var state = sessions.TryGetValue(sessionId, out var view) ? ToLiveState(view) : null;
            return Task.FromResult(state);
        });

    internal Task<IReadOnlyDictionary<string, RemoteLiveState>> RemoteAllLiveStatesAsync() =>
        RemoteUiAsync(() =>
        {
            var map = new Dictionary<string, RemoteLiveState>(StringComparer.Ordinal);
            foreach (var pair in sessions)
            {
                map[pair.Key] = ToLiveState(pair.Value);
            }

            return Task.FromResult<IReadOnlyDictionary<string, RemoteLiveState>>(map);
        });

    private static RemoteLiveState ToLiveState(SessionWorkspaceViewModel view)
    {
        var snapshot = view.RemoteSnapshot();
        return new RemoteLiveState(
            snapshot.Running,
            snapshot.Compacting,
            snapshot.Rewinding,
            snapshot.QueuePaused,
            snapshot.Queued,
            snapshot.Draft,
            snapshot.Model,
            snapshot.ProviderId,
            snapshot.Agent,
            snapshot.Thinking);
    }

    internal Task<bool> RemoteAcceptInboxItemAsync(SessionInfo info, SessionInboxItem item, CancellationToken ct) =>
        RemoteUiAsync(async () =>
        {
            if (disposed || closing)
            {
                return false;
            }

            var view = await RemoteEnsureViewAsync(info.Id, ct).ConfigureAwait(true);
            return view is not null && view.AcceptRemoteInboxItem(item);
        });

    private async Task<SessionWorkspaceViewModel?> RemoteEnsureViewAsync(string sessionId, CancellationToken ct)
    {
        if (sessions.TryGetValue(sessionId, out var existing))
        {
            return existing;
        }

        await OpenSessionByIdAsync(sessionId, activate: false, ct).ConfigureAwait(true);
        return sessions.TryGetValue(sessionId, out var opened) ? opened : null;
    }

    internal Task<bool> RemoteCancelInboxItemAsync(string sessionId, string itemId) =>
        RemoteUiAsync(() =>
        {
            var removed = sessions.TryGetValue(sessionId, out var view) && view.CancelRemoteInboxItem(itemId);
            return Task.FromResult(removed);
        });

    internal Task<bool> RemoteChangeInboxDeliveryAsync(string sessionId, string itemId, SessionInboxDelivery delivery) =>
        RemoteUiAsync(() =>
        {
            var applied = sessions.TryGetValue(sessionId, out var view) && view.ChangeRemoteInboxDelivery(itemId, delivery);
            return Task.FromResult(applied);
        });

    internal Task<RemoteStopData> RemoteStopAsync(string sessionId, string? scope, bool resume) =>
        RemoteUiAsync(() =>
        {
            if (!sessions.TryGetValue(sessionId, out var view))
            {
                return Task.FromResult(new RemoteStopData(false, 0, 0, false, false, false, false, 0));
            }

            var normalizedScope = string.IsNullOrWhiteSpace(scope) ? "all" : scope;
            var result = view.StopFromRemote(normalizedScope);
            if (resume)
            {
                view.ResumeRemoteQueue();
            }
            else if (normalizedScope is "all" or "turn")
            {
                view.PauseRemoteQueue();
            }

            var state = view.RemoteSnapshot();
            return Task.FromResult(new RemoteStopData(
                result.Interrupted,
                result.Subagents,
                result.Background,
                result.Compaction,
                state.Running,
                state.Compacting,
                state.QueuePaused,
                state.Queued));
        });

    internal Task<RemoteLiveState?> RemoteResumeAsync(SessionInfo info, CancellationToken ct) =>
        RemoteUiAsync(async () =>
        {
            if (disposed || closing)
            {
                return null;
            }

            var view = await RemoteEnsureViewAsync(info.Id, ct).ConfigureAwait(true);
            if (view is null)
            {
                return null;
            }

            view.ResumeRemoteQueue();
            return ToLiveState(view);
        });

    internal Task RemoteMarkReadUiAsync(string sessionId, string deviceId) =>
        RemoteUiAsync(() =>
        {
            if (sessions.TryGetValue(sessionId, out var view))
            {
                view.MarkSeen();
            }

            SetSessionUnread(sessionId, unread: false);
            PublishUnreadChanged(sessionId, unread: false, deviceId);
            return Task.FromResult(true);
        });

    internal Task RemoteApplySelectionAsync(string sessionId, ModelSettings? model, string? agentKind) =>
        RemoteUiAsync(() =>
        {
            if (sessions.TryGetValue(sessionId, out var view))
            {
                view.ApplyRemoteSelection(model, agentKind);
            }

            return Task.FromResult(true);
        });

    internal Task<IReadOnlyList<AgentDefinition>> RemoteAgentsAsync(string? workspace) =>
        Task.Run(() =>
        {
            var templates = composition.PromptTemplates.Resolve(workspace);
            return AgentCatalogue.Resolve(templates, composition.AgentDefaults);
        });

    internal Task<string?> RemoteValidateAgentAsync(string? workspace, string? agentKind) =>
        Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(agentKind) || string.Equals(agentKind, "main", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var templates = composition.PromptTemplates.Resolve(workspace);
            var agents = AgentCatalogue.Resolve(templates, composition.AgentDefaults);
            var found = AgentCatalogue.Find(agents, agentKind);
            if (found is null)
            {
                return $"Unknown agent kind '{agentKind}'.";
            }

            return AgentCatalogue.UnavailableReason(found);
        });

    // ---------------------------------------------------------------- approvals and questions

    internal Task<IReadOnlyList<RemotePendingApproval>> RemoteListApprovalsAsync(string? sessionId, CancellationToken ct) =>
        RemoteUiAsync(async () =>
        {
            if (composition.Approvals?.Queue is not { } queue)
            {
                return (IReadOnlyList<RemotePendingApproval>)[];
            }

            var cards = await queue.SnapshotAsync().ConfigureAwait(true);
            var result = new List<RemotePendingApproval>();
            foreach (var card in cards)
            {
                if (card is UserQuestionCardViewModel || card.IsDecided)
                {
                    continue;
                }

                if (sessionId is not null && !string.Equals(card.SessionId, sessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                switch (card)
                {
                    case ToolApprovalCardViewModel tool:
                        result.Add(new RemotePendingApproval(
                            card.Id,
                            card.SessionId,
                            card.SessionTitle,
                            "tool",
                            card.CreatedAt,
                            tool.ToolName,
                            tool.ToolName,
                            tool.SideEffectText,
                            tool.WorkingDirectory,
                            tool.ArgumentsJson,
                            tool.OutsideWorkspace,
                            tool.OutsideDirectories,
                            tool.CanAllowDirectories,
                            null));
                        break;
                    case ExtensionApprovalCardViewModel extension:
                        result.Add(new RemotePendingApproval(
                            card.Id,
                            card.SessionId,
                            card.SessionTitle,
                            "extension",
                            card.CreatedAt,
                            extension.Title,
                            null,
                            null,
                            null,
                            null,
                            false,
                            [],
                            false,
                            extension.PluginId));
                        break;
                }
            }

            return (IReadOnlyList<RemotePendingApproval>)result;
        });

    internal Task<bool> RemoteCancelSubAgentAsync(string sessionId, string agentId) =>
        RemoteUiAsync(() =>
        {
            var cancelled = sessions.TryGetValue(sessionId, out var view) && view.CancelSubAgentFromRemote(agentId);
            return Task.FromResult(cancelled);
        });

    internal Task<BackgroundJobCancelOutcome> RemoteCancelBackgroundJobAsync(string sessionId, string jobId) =>
        RemoteUiAsync(() =>
        {
            var outcome = sessions.TryGetValue(sessionId, out var view)
                ? view.CancelBackgroundJobFromRemote(sessionId, jobId)
                : BackgroundJobCancelOutcome.Missing;
            return Task.FromResult(outcome);
        });

    internal Task<(bool Found, bool Applied, string? Error)> RemoteDecideApprovalAsync(
        string cardId,
        string? decision,
        string? sessionIdFilter,
        CancellationToken ct) =>
        RemoteUiAsync(async () =>
        {
            if (composition.Approvals?.Queue is not { } queue)
            {
                return (false, false, "Approvals are not available.");
            }

            var card = await queue.FindAnyAsync(cardId).ConfigureAwait(true);
            if (card is null || (sessionIdFilter is not null && !string.Equals(card.SessionId, sessionIdFilter, StringComparison.Ordinal)))
            {
                return (false, false, (string?)null);
            }

            if (card is UserQuestionCardViewModel)
            {
                return (true, false, "Card is a question, not an approval.");
            }

            if (card.IsDecided)
            {
                return (true, false, "The approval is already resolved.");
            }

            var normalized = (decision ?? "once").Trim().ToLowerInvariant();
            switch (normalized)
            {
                case "once":
                case "allow":
                    await queue.WithdrawAsync(card, ApprovalCardOutcome.Allow).ConfigureAwait(true);
                    return (true, true, null);
                case "reject":
                case "deny":
                    await queue.WithdrawAsync(card, ApprovalCardOutcome.Deny).ConfigureAwait(true);
                    return (true, true, null);
                case "reject-all":
                case "deny-all":
                    await queue.WithdrawApprovalsAsync(card.SessionId, ApprovalCardOutcome.Deny).ConfigureAwait(true);
                    return (true, true, null);
                case "allow-directories":
                    if (card is not ToolApprovalCardViewModel { CanAllowDirectories: true })
                    {
                        return (true, false, "The card does not offer a directory grant.");
                    }

                    await queue.WithdrawAsync(card, new ApprovalCardOutcome(ApprovalCardDecision.Allow, AllowDirectories: true))
                        .ConfigureAwait(true);
                    return (true, true, null);
                default:
                    return (true, false, "'decision' must be once, reject, reject-all or allow-directories.");
            }
        });

    internal Task<IReadOnlyList<RemotePendingQuestion>> RemoteListQuestionsAsync(string? sessionId, CancellationToken ct) =>
        RemoteUiAsync(async () =>
        {
            if (composition.Approvals?.Queue is not { } queue)
            {
                return (IReadOnlyList<RemotePendingQuestion>)[];
            }

            var cards = await queue.SnapshotAsync().ConfigureAwait(true);
            var result = new List<RemotePendingQuestion>();
            foreach (var card in cards)
            {
                if (card is not UserQuestionCardViewModel question || question.IsDecided)
                {
                    continue;
                }

                if (sessionId is not null && !string.Equals(question.SessionId, sessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                var fields = new List<RemoteQuestionField>(question.Questions.Count);
                foreach (var item in question.Questions)
                {
                    fields.Add(new RemoteQuestionField(
                        item.Index,
                        item.Header,
                        item.Prompt,
                        item.PreviewText,
                        item.PreviewFile,
                        item.PreviewBefore,
                        item.MultiSelect,
                        item.Options.Select(static option => new RemoteQuestionOption(
                            option.Label,
                            option.Description,
                            option.Option.Preview,
                            option.Option.PreviewFile,
                            option.Option.PreviewBefore,
                            option.Option.RecommendedReason)).ToList()));
                }

                result.Add(new RemotePendingQuestion(
                    question.Id,
                    question.SessionId,
                    question.SessionTitle,
                    question.AgentName,
                    question.CreatedAt,
                    Waiting: false,
                    fields));
            }

            return (IReadOnlyList<RemotePendingQuestion>)result;
        });

    internal Task<(bool Found, bool Applied, string? Error)> RemoteReplyQuestionAsync(
        string cardId,
        string? outcome,
        IReadOnlyList<UserQuestionAnswer>? answers,
        string? sessionIdFilter,
        CancellationToken ct) =>
        RemoteUiAsync(async () =>
        {
            if (composition.Approvals?.Queue is not { } queue)
            {
                return (false, false, "Questions are not available.");
            }

            var card = await queue.FindAnyAsync(cardId).ConfigureAwait(true);
            if (card is null || (sessionIdFilter is not null && !string.Equals(card.SessionId, sessionIdFilter, StringComparison.Ordinal)))
            {
                return (false, false, (string?)null);
            }

            if (card is not UserQuestionCardViewModel question)
            {
                return (true, false, "Card is an approval, not a question.");
            }

            if (question.IsDecided)
            {
                return (true, false, "The question is already resolved.");
            }

            var action = (outcome ?? "answered").Trim().ToLowerInvariant();
            switch (action)
            {
                case "answered":
                case "answer":
                    if (!question.TrySubmitAnswers(answers ?? [], out var error))
                    {
                        return (true, false, error);
                    }

                    await queue.WithdrawAsync(question).ConfigureAwait(true);
                    return (true, true, null);
                case "declined":
                case "decline":
                case "reject":
                    await queue.WithdrawAsync(question, new ApprovalCardOutcome(ApprovalCardDecision.Deny)).ConfigureAwait(true);
                    return (true, true, null);
                case "cancelled":
                case "cancel":
                    await queue.WithdrawAsync(question).ConfigureAwait(true);
                    return (true, true, null);
                default:
                    return (true, false, "'outcome' must be answered, declined or cancelled.");
            }
        });

    // ---------------------------------------------------------------- revert / fork helpers

    internal Task<bool> RemoteApplyExternalRevertAsync(string sessionId, long fromSeq) =>
        RemoteUiAsync(() =>
        {
            if (sessions.TryGetValue(sessionId, out var view))
            {
                view.ApplyExternalRevertOnUi(fromSeq);
            }

            return Task.FromResult(true);
        });

    internal Task RemoteUndoExternalRevertUiAsync(string sessionId) =>
        RemoteUiAsync(() =>
        {
            if (sessions.TryGetValue(sessionId, out var view))
            {
                view.UndoExternalRevertOnUi();
            }

            return Task.FromResult(true);
        });

    internal Task RemoteCommitExternalRevertUiAsync(string sessionId, long fromSeq) =>
        RemoteUiAsync(() =>
        {
            if (sessions.TryGetValue(sessionId, out var view))
            {
                view.ApplyCommittedRevertOnUi(fromSeq);
            }

            return Task.FromResult(true);
        });

    internal Task NotifyRemoteSessionClosedAsync(string sessionId) =>
        RemoteUiAsync(() =>
        {
            OnSessionArchived(sessionId);
            return Task.FromResult(true);
        });

    internal Task RemoteRefreshTreesAsync() =>
        RemoteUiAsync(async () =>
        {
            if (!disposed)
            {
                await RefreshTreesAsync(CancellationToken.None).ConfigureAwait(true);
            }

            return true;
        });

    private void RemoteOnSessionTurnStarted(SessionWorkspaceViewModel session, bool automation)
    {
        PublishTurnStarted(session.SessionId);
        PublishRemoteEvent("session.status", session.SessionId, writer =>
        {
            writer.WriteBoolean("running", true);
            writer.WriteBoolean("compacting", false);
        });
    }

    private void OnRemoteInboxChanged(string sessionId) =>
        PublishRemoteEvent("inbox", sessionId);

    internal void HookRemoteSessionEvents(SessionWorkspaceViewModel session)
    {
        session.RemoteAgentEventSink = OnRemoteAgentEvent;
        session.RemoteInboxChanged = OnRemoteInboxChanged;
        session.TurnStarted += RemoteOnSessionTurnStarted;
    }

    internal void UnhookRemoteSessionEvents(SessionWorkspaceViewModel session)
    {
        session.RemoteAgentEventSink = null;
        session.RemoteInboxChanged = null;
        session.TurnStarted -= RemoteOnSessionTurnStarted;
    }
}
