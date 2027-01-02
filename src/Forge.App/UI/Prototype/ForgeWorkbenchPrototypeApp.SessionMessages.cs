using System.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.Core.Agents;
using Forge.Core.Providers;

namespace Forge.App.UI.Prototype;

/// <summary>
/// The window's half of session delivery (forge-core "会话间投递" / "回程回执"): the receipt of a background job, the report
/// of a sub-agent and the message another session sent all arrive here, because only the window can make them the session's
/// next task - it owns the turn, the transcript, the stop button and the approval cards.
/// <para>Every member may be called from a worker thread (the background job tracker delivers on its own, the
/// <c>message_session</c> tool runs on the target's worker) and marshals itself to the UI thread. The state it reads is
/// either UI-thread-only and touched under <see cref="RunOnUiThreadAsync{T}(Func{T})"/>, or concurrent by construction
/// (<c>_backgroundTurnsRunning</c>, the backend's own turn table).</para>
/// </summary>
public sealed partial class ForgeWorkbenchPrototypeApp : ISessionMessageEndpoint
{
    /// <summary>How one delivered turn ended, before the report text is attached to it.</summary>
    private sealed record DeliveredTurnResult(SessionReplyStatus Status, string? Reason);

    /// <summary>What one look at a session on the UI thread found.</summary>
    private sealed record DeliveredTurnStep(bool HasView, Task<SessionTurnOutcome>? Turn, TaskCompletionSource? Idle);

    /// <summary>UI thread only: one waiter per busy session, completed when that session's turn ends.</summary>
    private readonly Dictionary<string, TaskCompletionSource> _sessionIdleWaiters = new(StringComparer.Ordinal);

    // ---------------------------------------------------------------- ISessionMessageEndpoint

    /// <summary>
    /// Whether <paramref name="sessionId"/> is busy right now, so the tool answers "已排队" instead of "已投递". Read from
    /// any thread: the two sources are concurrent (the UI's own background turns and the backend's turn table), so this
    /// never blocks and never marshals.
    /// </summary>
    public bool IsBusy(string sessionId) =>
        !string.IsNullOrEmpty(sessionId)
        && (_backgroundTurnsRunning.ContainsKey(sessionId) || (_backend?.HasActiveTurn(sessionId) ?? false));

    /// <summary>What keeps a session from taking a turn in the window's live view; UI thread only.</summary>
    private bool IsTurnBusyOnUiThread(string sessionId)
    {
        if (IsBusy(sessionId))
        {
            return true;
        }

        var isActive = string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal);
        if (isActive && (_revertOperationRunning || _forkOperationRunning || _isRunning || _composerCompacting || _composerLocalCommandRunning ||
                         _pendingRevert is not null || _composerRedirectPrompt is not null ||
                         _composerQueue.Count > 0 || HasRunningSubAgents(_liveSubAgentList, sessionId)))
        {
            return true;
        }

        // A parked session's own view keeps its SubAgents rows current; what is counted here is what the window knows for
        // certain: a turn marked running, or a revert waiting to be applied.
        if (_sessionUiStates.TryGetValue(sessionId, out var state) &&
            (state.IsRunning || state.PendingRevert is not null))
        {
            return true;
        }

        return _composerSessionStates.TryGetValue(sessionId, out var composer) &&
               (composer.Compacting || composer.LocalCommandRunning || composer.RedirectPrompt is not null ||
                composer.Queue is { Entries.Count: > 0 });
    }

    private static bool HasRunningSubAgents(IReadOnlyList<ForgeLiveSubAgent> subAgents, string sessionId)
    {
        for (var i = 0; i < subAgents.Count; i++)
        {
            var sub = subAgents[i];
            if (!sub.OutcomeUnknown && sub.IsInFlight &&
                string.Equals(sub.ParentSessionId, sessionId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Automation turns also wait for outstanding backend work (jobs, children, receipts on their way in).</summary>
    private bool IsAutomationBusyOnUiThread(string sessionId) =>
        IsTurnBusyOnUiThread(sessionId) || (_backend?.HasLiveWork(sessionId) ?? false);

    /// <summary>
    /// Runs one turn of <paramref name="request"/>'s session and answers what the target said, so the initiator reads a
    /// receipt. Null means the window has no view of that session at all (the caller then reports that the target has no
    /// open view). A busy session is waited out - the wait is woken by the session's own idle signal, never by a timer -
    /// and only the delivery's stop token ends it early.
    /// </summary>
    public async Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        while (!ct.IsCancellationRequested)
        {
            var step = await RunOnUiThreadAsync(() => TryRunDeliveredTurn(request)).ConfigureAwait(false);
            if (!step.HasView)
            {
                return null;
            }

            if (step.Turn is { } turn)
            {
                return await turn.ConfigureAwait(false);
            }

            try
            {
                await step.Idle!.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Stopped, "cancelled");
            }
        }

        return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Stopped, "cancelled");
    }

    /// <summary>
    /// Hands one receipt (a background job's result, a sub-agent's report, another session's reply) to the session that
    /// asked for it: the message becomes that session's next task - a turn when it is idle, folded into the one in flight
    /// when it is busy - and is kept in its history when nothing can run it. True once it is kept, so the messenger does not
    /// keep a second copy; false only when the window has nothing to keep it with.
    /// </summary>
    public async Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId)
    {
        if (string.IsNullOrEmpty(initiatorSessionId)
            || message is null
            || !message.Content.OfType<TextBlock>().Any(static block => !string.IsNullOrWhiteSpace(block.Text))
            || _backend is not { } backend)
        {
            return false;
        }

        // The window knows the sessions it has loaded; one it has never opened is read from the store, so its receipt still
        // becomes its next turn instead of waiting for the user to come back to it.
        var known = await RunOnUiThreadAsync(() => FindLiveSessionInfoById(initiatorSessionId)).ConfigureAwait(false);
        var session = known ?? await backend.LoadSessionAsync(initiatorSessionId, CancellationToken.None).ConfigureAwait(false);
        var started = await RunOnUiThreadAsync(() => StartReceiptTurn(session, message, fromSessionId)).ConfigureAwait(false);
        if (!started)
        {
            // A session that is busy takes it at its turn's next boundary; an idle one gets it appended to its history so
            // the next turn reads it like a message the person typed. Either way it is kept.
            if (!backend.TryInterjectReply(initiatorSessionId, message, fromSessionId))
            {
                // The turn may have ended between the busy check and the interjection gate (its UI finalizer is still
                // queued). Try to start the receipt's own turn once more. The backend has no turn of this session to take
                // the message, so the window's own running marks are stale whatever they say: refusing here used to park
                // the receipt in the sender's durable outbox, waiting for an idle signal that had already happened and
                // would never come again.
                started = await RunOnUiThreadAsync(() => StartReceiptTurn(session, message, fromSessionId)).ConfigureAwait(false);
                if (!started)
                {
                    // The marks that refused this may be a round that ended without its terminal: drop them and let the
                    // receipt still become the session's next turn, which is what an idle session owes a receipt. Only
                    // when that cannot run either (no model, not Active) does the message stay in the history for the next
                    // turn to read.
                    await RunOnUiThreadAsync(() => ClearStaleSessionBusy(initiatorSessionId)).ConfigureAwait(false);
                    started = await RunOnUiThreadAsync(() => StartReceiptTurn(session, message, fromSessionId)).ConfigureAwait(false);
                    if (!started)
                    {
                        await backend.AppendSessionMessageAsync(initiatorSessionId, message, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }

            // Background-job receipts are still counted as a pending delivery here; their own completion signal covers the
            // wait, so only the other receipts wake waiters now.
            if (!started && message.Source is not (SyntheticSources.Shell or SyntheticSources.CodeMode))
            {
                EnqueueUiUpdate(() => SignalSessionIdle(initiatorSessionId));
            }
        }

        return true;
    }

    /// <summary>
    /// Drops the window's "this session is running" marks after the backend answered that it has no turn to take a
    /// message. Those marks can outlive the round - a turn ending while its session is parked, a terminal event that never
    /// reached the view - and a session the window still believes busy takes neither a receipt nor a new turn. A turn the
    /// backend holds or a launch this window has in flight (<see cref="_turnsInFlight"/>) is real work and stops the sweep
    /// before anything is touched. Revert and composer state are real work and stay. UI thread only.
    /// </summary>
    private void ClearStaleSessionBusy(string sessionId)
    {
        // A turn the backend holds and a launch of this window that has not unwound yet (its busy mark is real: between
        // the launch and the backend registering the turn, HasActiveTurn is still false) are both off limits - only the
        // marks the window can prove stale are dropped here.
        if (_backend is null || _backend.HasActiveTurn(sessionId) || _turnsInFlight.ContainsKey(sessionId))
        {
            return;
        }

        _backgroundTurnsRunning.TryRemove(sessionId, out _);
        if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
        {
            _isRunning = false;
            if (string.Equals(_runningLiveSessionId, sessionId, StringComparison.Ordinal))
            {
                _runningLiveSessionId = null;
            }

            // A round whose terminal never reached the view is a third way the session reads running (the sidebar counts
            // an unfinalized live turn): end it here so the session stops drawing as running and reloading it works.
            if (_liveTurn is { Finalized: false } live && string.Equals(live.SessionId, sessionId, StringComparison.Ordinal))
            {
                FinalizeLiveTurn(live, ForgeTurnStatus.Stopped, Loc.Instance["settings.mcp.row.stopped"], Loc.Instance["settings.mcp.row.stopped"], null);
            }
        }

        if (_sessionUiStates.TryGetValue(sessionId, out var parked))
        {
            parked.IsRunning = false;
            if (string.Equals(parked.RunningLiveSessionId, sessionId, StringComparison.Ordinal))
            {
                parked.RunningLiveSessionId = null;
            }

            if (parked.LiveTurn is { Finalized: false })
            {
                // The parked view's own round never got its terminal either: end it inside that view, the way a stop does.
                ApplyParkedSessionTurnTerminal(
                    sessionId,
                    KnownTurnGeneration(sessionId),
                    ForgeTurnStatus.Stopped,
                    Loc.Instance["settings.mcp.row.stopped"],
                    Loc.Instance["settings.mcp.row.stopped"],
                    null);
            }
        }

        RefreshLiveSidebarTree();
    }

    /// <summary>Replays the session's durable synthetic-message outbox once its turn reads idle.</summary>
    private void FlushPendingSessionMessages(string? sessionId)
    {
        if (_backend is not { } backend || string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await backend.FlushPendingSessionMessagesAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("message-outbox", $"pending messages of session '{sessionId}' could not be flushed: {exception.Message}");
            }
        }, CancellationToken.None);
    }

    // ---------------------------------------------------------------- the receipt's way in

    /// <summary>
    /// Starts the turn a receipt becomes; false when no turn can run it (a session that is not Active, a busy one, no
    /// configured model) and the caller keeps the message in the history instead. UI thread only.
    /// </summary>
    private bool StartReceiptTurn(SessionInfo? session, ChatMessage message, string? fromSessionId)
    {
        if (_backend is null
            || session is null
            || session.Status != SessionStatus.Active
            || session.ParentSessionId is not null
            || IsTurnBusyOnUiThread(session.Id))
        {
            return false;
        }

        if (ResolveReviewFallbackModel(session) is not { } model)
        {
            return false;
        }

        var isActive = string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal);
        if (isActive && _activeLiveSessionReadOnly)
        {
            return false;
        }

        var receiptTurn = fromSessionId is { Length: > 0 };
        var effort = session.Model?.Thinking ?? _selectedThinkingEffort;
        var rootDefinition = BuildLiveRootDefinition(model, effort, null, _discoveredSkills);
        var synthetic = ForgeSyntheticNotice.TryCreate(message);
        var displayText = synthetic is { } notice
            ? notice.Body
            : ForgeTranscriptMapper.CompactText(TextOf(message), 160);

        if (isActive)
        {
            var turnGen = NextTurnGeneration();
            SetLiveTurnGeneration(session.Id, turnGen);
            _isRunning = true;
            _runningLiveSessionId = session.Id;
            StartLiveTurn(session.Id, model, displayText, null, null, null, synthetic);
            LaunchLiveTurnBackend(session, model, effort, message, turnGen, rootDefinition, generateTitle: false, receiptTurn: receiptTurn);
            return true;
        }

        _ = RunDeliveredTurnAsync(session, model, effort, message, rootDefinition, new RootReportText(), receiptTurn);
        return true;
    }

    // ---------------------------------------------------------------- the delivered turn

    /// <summary>One look at the target session on the UI thread: whether it has a view, the turn when it is free, or the signal to wait on when it is not.</summary>
    private DeliveredTurnStep TryRunDeliveredTurn(SessionTurnRequest request)
    {
        if (_backend is null
            || (_activeLiveSessionReadOnly && string.Equals(_activeLiveSession?.Id, request.SessionId, StringComparison.Ordinal)))
        {
            return new DeliveredTurnStep(false, null, null);
        }

        var session = FindLiveSessionInfoById(request.SessionId);
        if (session is null || session.Status != SessionStatus.Active || session.ParentSessionId is not null)
        {
            return new DeliveredTurnStep(false, null, null);
        }

        if (IsTurnBusyOnUiThread(request.SessionId))
        {
            return new DeliveredTurnStep(true, null, SessionIdleWaiter(request.SessionId));
        }

        if (ResolveReviewFallbackModel(session) is not { } model)
        {
            return new DeliveredTurnStep(
                true,
                Task.FromResult(new SessionTurnOutcome(string.Empty, SessionReplyStatus.Failed, Loc.Instance["backend.providerConfig.noModels"])),
                null);
        }

        // The receipt names the session it answers, so the turn that takes it cannot deliver straight back to it.
        var text = request.FromSessionId is { Length: > 0 } from
            ? string.Concat(SessionReplies.OriginNote(from), "\n\n", request.Message)
            : request.Message;
        var effort = session.Model?.Thinking ?? _selectedThinkingEffort;
        var rootDefinition = BuildLiveRootDefinition(model, effort, null, _discoveredSkills);
        var message = ChatMessage.User(text);
        if (string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal))
        {
            return new DeliveredTurnStep(true, RunActiveDeliveredTurnAsync(session, model, effort, message, text, rootDefinition), null);
        }

        return new DeliveredTurnStep(true, RunDeliveredTurnAsync(session, model, effort, message, rootDefinition, new RootReportText()), null);
    }

    /// <summary>
    /// The delivered turn of the session on screen: it opens a live turn like a typed prompt, so its transcript, its stop
    /// button and its numbering are this session's own, and answers when the run ends.
    /// </summary>
    private Task<SessionTurnOutcome> RunActiveDeliveredTurnAsync(
        SessionInfo session,
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        ChatMessage message,
        string displayText,
        AgentDefinition rootDefinition)
    {
        var report = new RootReportText();
        var completion = new TaskCompletionSource<DeliveredTurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnGen = NextTurnGeneration();
        SetLiveTurnGeneration(session.Id, turnGen);
        _isRunning = true;
        _runningLiveSessionId = session.Id;
        StartLiveTurn(session.Id, model, displayText, null);
        _statusMessage = "正在调用 " + model.DisplayName + "…";
        LaunchLiveTurnBackend(session, model, effort, message, turnGen, rootDefinition, report.Observe, completion, generateTitle: false);
        return CompleteDeliveredTurnAsync(completion.Task, report);
    }

    /// <summary>
    /// The delivered turn of a session that is not on screen: it runs through the backend like an automation turn (the
    /// window is not showing it), its approval cards and questions still come to the window, and it answers when the run
    /// ends. The session is marked unread when the run finishes, the same way a background turn does.
    /// </summary>
    private async Task<SessionTurnOutcome> RunDeliveredTurnAsync(
        SessionInfo session,
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        ChatMessage message,
        AgentDefinition rootDefinition,
        RootReportText report,
        bool receiptTurn = false)
    {
        if (_backend is not { } backend)
        {
            return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Failed, "no backend");
        }

        var sessionId = session.Id;
        // The round opens in the session's parked view the way a queued prompt's does: without it the view only attaches
        // at the round's first event, so the receipt's notice - the line naming the background agent or job that started
        // the round - never lands in it, and the previous round's usage and streaming baselines swallow this round's
        // first call. A plain message keeps its whole text the way RunActiveDeliveredTurnAsync opens it on screen.
        var synthetic = ForgeSyntheticNotice.TryCreate(message);
        var displayText = synthetic is { } notice ? notice.Body : TextOf(message);
        TryStartParkedBackgroundTurn(sessionId, NextTurnGeneration(), model, displayText, null, null, string.Empty, synthetic);
        _backgroundTurnsRunning.TryAdd(sessionId, 0);
        _turnsInFlight.TryAdd(sessionId, 0);
        var outcome = new SessionTurnOutcome(report.Report, SessionReplyStatus.Failed, "turn aborted");
        try
        {
            await backend.RunAgentTurnAsync(
                session,
                model,
                effort,
                message,
                ev =>
                {
                    report.Observe(ev);
                    // A turn the window runs in the background - a resume after a restart, a receipt for a session that is
                    // not on screen - still feeds the window, so the session's view draws the round's stage cards, steps and
                    // timing bar as they happen once it is opened (or keeps them for a parked view).
                    EnqueueAgentEvent(ev, model, sessionId, 0, sessionOwned: true);
                },
                (req, approvalId) => EnqueueUiUpdate(() => QueueReviewApprovalForSession(sessionId, req, approvalId)),
                rootDefinition: rootDefinition,
                onQuestionRequested: (request, questionId) => EnqueueUiUpdate(() => HandleLiveQuestionRequest(sessionId, request, questionId)),
                onSessionEvent: ev => EnqueueAgentEvent(ev, model, sessionId, 0, sessionOwned: true),
                generateTitle: false,
                receiptTurn: receiptTurn).ConfigureAwait(false);
            outcome = DeliveredOutcomeOf(report, SessionReplyStatus.Completed, null);
        }
        catch (OperationCanceledException)
        {
            outcome = new SessionTurnOutcome(report.Report, SessionReplyStatus.Stopped, Loc.Instance["settings.mcp.row.stopped"]);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            outcome = new SessionTurnOutcome(report.Report, SessionReplyStatus.Failed, ex.Message);
        }
        finally
        {
            EnqueueUiUpdate(() =>
            {
                // The run is over, so this session's running marks have nothing left to stand for - including the parked
                // view's own, which nothing else clears: a mark left standing keeps the session busy for good, and a
                // session the window reads busy takes neither a receipt nor a new turn.
                _turnsInFlight.TryRemove(sessionId, out _);
                ClearStaleSessionBusy(sessionId);
                SignalSessionIdle(sessionId);
                FinishDeliveredTurnOnUi(sessionId, outcome.Status, outcome.Reason);
                NotifyTodoTurnCompleted(sessionId);
                RefreshLiveSidebarTree();
                FlushPendingSessionMessages(sessionId);
            });
        }

        return outcome;
    }

    private static SessionTurnOutcome DeliveredOutcomeOf(RootReportText report, SessionReplyStatus status, string? reason)
    {
        if (status == SessionReplyStatus.Completed)
        {
            if (report.Quota is { } quota)
            {
                return new SessionTurnOutcome(report.Report, SessionReplyStatus.Failed, report.Failure ?? quota.Message);
            }

            if (report.Failure is { } failure)
            {
                return new SessionTurnOutcome(report.Report, SessionReplyStatus.Failed, failure);
            }
        }

        return new SessionTurnOutcome(report.Report, status, reason);
    }

    private static async Task<SessionTurnOutcome> CompleteDeliveredTurnAsync(
        Task<DeliveredTurnResult> result,
        RootReportText report)
    {
        var ended = await result.ConfigureAwait(false);
        return DeliveredOutcomeOf(report, ended.Status, ended.Reason);
    }

    // ---------------------------------------------------------------- the idle signal

    /// <summary>The waiter for one busy session; UI thread only. The same waiter answers every caller waiting on it.</summary>
    private TaskCompletionSource SessionIdleWaiter(string sessionId)
    {
        if (!_sessionIdleWaiters.TryGetValue(sessionId, out var waiter))
        {
            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _sessionIdleWaiters[sessionId] = waiter;
        }

        return waiter;
    }

    /// <summary>Wakes every waiter of a session whose turn just ended; UI thread only.</summary>
    private void SignalSessionIdle(string? sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId) && _sessionIdleWaiters.Remove(sessionId, out var waiter))
        {
            waiter.TrySetResult();
        }
    }

    /// <summary>Wakes every waiter after the session list changed (archive, removal, archived status). UI thread only.</summary>
    private void SignalAllSessionsIdle()
    {
        if (_sessionIdleWaiters.Count == 0)
        {
            return;
        }

        var waiters = new List<TaskCompletionSource>(_sessionIdleWaiters.Values);
        _sessionIdleWaiters.Clear();
        for (var i = 0; i < waiters.Count; i++)
        {
            waiters[i].TrySetResult();
        }
    }

    /// <summary>The text of one message, for the row a live turn opens with.</summary>
    private static string TextOf(ChatMessage message)
    {
        var builder = new StringBuilder();
        foreach (var block in message.Content)
        {
            if (block is TextBlock text)
            {
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(text.Text);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// The last prose block of one run: the report line of the receipt the initiator reads. A text block ends at the
    /// assistant message that persisted it, so a run that spoke, called tools and spoke again reports only what it said last.
    /// </summary>
    private sealed class RootReportText
    {
        private readonly StringBuilder current = new();
        private string last = string.Empty;

        public ProviderQuotaExhausted? Quota { get; private set; }

        public string? Failure { get; private set; }

        public TokenUsage Usage { get; private set; } = TokenUsage.Empty;

        public void Observe(AgentEvent ev)
        {
            switch (ev)
            {
                case AgentTextDelta { AgentId: "root" } delta:
                    current.Append(delta.Text);
                    break;
                case AgentRetryWait { AgentId: "root", ResetPartial: true }:
                    current.Clear();
                    break;
                case AgentAssistantPersisted { AgentId: "root" }:
                    last = current.ToString();
                    current.Clear();
                    break;
                case AgentQuotaExhausted { AgentId: "root" } quota:
                    Quota = quota.Quota;
                    break;
                case AgentFailed { AgentId: "root" } failed:
                    Failure = failed.Error;
                    break;
                case AgentTurnCompleted { AgentId: "root" } completed:
                    Usage = completed.Usage;
                    break;
            }
        }

        public string Report => last.Length > 0 ? last : current.ToString();
    }
}
