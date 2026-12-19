using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Storage;

using Forge.Abstractions.Logging;

namespace Forge.Core.Agents;

/// <summary>
/// The app's side of a delivery (forge-core "会话间投递" / "回程回执"): everything Core cannot do itself. The app owns the
/// session views, the transcript, the git checkpoints and the root's own turns, so Core asks through this seam instead of
/// growing a second copy of any of them.
/// <para>Implemented by the window; every member may be called from a worker thread and must marshal itself.</para>
/// </summary>
public interface ISessionMessageEndpoint
{
    /// <summary>
    /// Whether <paramref name="sessionId"/> is busy right now (a turn running, queued work): the tool then answers
    /// "已排队" instead of "已投递". Cheap and lock-free enough to call from the tool.
    /// </summary>
    bool IsBusy(string sessionId);

    /// <summary>
    /// Runs one turn of <paramref name="request"/>'s session through the app's live view of it - its transcript, its stop
    /// button and its own checkpoint numbering - waiting until that session is free instead of refusing, however long it
    /// stays busy: the wait is woken by the session's own idle signal (every busy source raises it), never by a timer, and it
    /// never expires - the queue ceiling refused at send time, so only the delivery's stop token ends it. Null means the app
    /// has no live view of that session. Whatever this returns - an outcome, or null for no view - the caller still owes the
    /// initiator a receipt.
    /// </summary>
    Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct);

    /// <summary>
    /// Hands one receipt to the session that asked for it and answers whether it was kept: true once the receipt is that
    /// session's next task (a turn when it is idle, folded into the one in flight) or a row in its history. False means
    /// nothing was kept - no view of that session, a window already closing, or a write that failed - and the messenger keeps
    /// it itself, so a receipt is never lost by a seam that answered yes and did nothing.
    /// </summary>
    /// <param name="initiatorSessionId">The session the receipt is written to.</param>
    /// <param name="message">The typed message itself: a user-role synthetic receipt or report, never the person's words.</param>
    /// <param name="fromSessionId">The session whose turn produced it, so the turn that takes it can refuse to deliver straight
    /// back to it; null for a spawned child's report, which is no session's receipt.</param>
    Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId);
}

/// <summary>One message handed to a target session.</summary>
public sealed record SessionTurnRequest(string SessionId, string Message, string FromSessionId, string FromName);

/// <summary>How a target's turn ended, with the text the receipt's report line carries.</summary>
public sealed record SessionTurnOutcome(string Report, SessionReplyStatus Status, string? Reason);

/// <summary>
/// The mailbox of one session's delivery channel (forge-core "会话间投递"): the per-target dispatch queues and
/// the reply receipts. <c>message_session</c> is pure async - <see cref="SendAsync"/> only enqueues and returns the dispatch
/// number - and a delivery's receipt is written back to the initiator when the target's turn ended, whatever its outcome.
/// <para>The tool and the receipt producer live here; running the target's turn is
/// <see cref="ISessionMessageEndpoint"/>'s (the app starts those).</para>
/// </summary>
public sealed class SessionMessenger : IDisposable
{
    /// <summary>Why a delivery ended when this root's sessions were stopped before its turn started.</summary>
    private const string StoppedReason = "会话已停止";

    /// <summary>Why a delivery ended when its sender's row could not be read: a store failure, never a sender that left.</summary>
    private const string UnreadableInitiatorReason = "发起会话无法读取";

    /// <summary>
    /// How many deliveries one target may have waiting. Each waiting delivery is a whole turn of that session - its own model
    /// calls - and a batch of <c>message_session</c> calls arrives at once, so the queue needs a ceiling: past it the tool refuses
    /// and says so, leaving the decision to send again to the model instead of letting one batch spend without bound.
    /// </summary>
    internal const int MaxQueuedDeliveries = 8;

    private readonly Func<SessionAnchor?> anchor;
    private readonly ISessionStore? store;
    private readonly IArtifactStore? artifacts;
    private readonly Func<ISessionMessageEndpoint?> endpoint;
    private readonly Func<string, ChatMessage, CancellationToken, Task> keepReceipt;
    private readonly Dictionary<string, Mailbox> mailboxes = new(StringComparer.Ordinal);
    private readonly Lock gate = new();
    private long dispatchSequence;

    /// <summary>
    /// The stop gate the deliveries being dispatched right now share. <see cref="CancelPending"/> and <see cref="Dispose"/>
    /// swap a retired generation in for a fresh one; a retired generation is cancelled (a stop) or simply handed over (the
    /// disposal) and then disposed by whichever of its holders leaves last, so a delivery worker never touches a disposed
    /// token source. Guarded by <see cref="gate"/>.
    /// </summary>
    private StopGate stopGate = new();

    /// <summary>Whether <see cref="Dispose"/> already ran; guarded by <see cref="gate"/>.</summary>
    private bool disposed;

    internal SessionMessenger(
        Func<SessionAnchor?> anchor,
        ISessionStore? store,
        IArtifactStore? artifacts,
        Func<ISessionMessageEndpoint?> endpoint,
        Func<string, ChatMessage, CancellationToken, Task> keepReceipt)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(keepReceipt);
        this.anchor = anchor;
        this.store = store;
        this.artifacts = artifacts;
        this.endpoint = endpoint;
        this.keepReceipt = keepReceipt;
    }

    /// <summary>
    /// Stops every delivery this root's mailboxes still owe (forge-core "会话间投递": the root's stop takes the sessions under it
    /// and the messages already handed to them together): the queued deliveries are dropped and the one a mailbox is running
    /// right now ends with it, each one answered by a <see cref="SessionReplyStatus.Stopped"/> receipt, and the turns in flight
    /// get a stop token, so a mailbox whose target is busy returns to the next delivery instead of holding a wait the stop
    /// has already answered. A delivery whose turn already ended is left alone: <see cref="DeliverAsync"/> recorded its
    /// outcome and is only assembling its receipt, which the stop must not replace. Thread-safe, and it may be called from the
    /// UI thread: it takes <see cref="gate"/> for a moment and never calls the seam while holding it.
    /// </summary>
    /// <returns>How many deliveries were stopped.</returns>
    public int CancelPending(string? reason)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? StoppedReason : reason.Trim();
        List<PendingDelivery> stopped = [];
        StopGate previous;
        lock (gate)
        {
            previous = stopGate;
            previous.Retired = true;
            stopGate = new StopGate();
            foreach (var box in mailboxes.Values)
            {
                while (box.Queue.Count > 0)
                {
                    stopped.Add(box.Queue.Dequeue());
                }

                // Only a delivery whose turn is still running is stopped here. One that already recorded its outcome is
                // past the turn: it is building its receipt right now, so its answer is the
                // one the initiator must read - a "已停止" thrown in here would be it, because AnswerAsync hands out the first
                // receipt only and the real one would be dropped.
                if (box.Current is { Outcome: null } running)
                {
                    stopped.Add(running);
                }
            }
        }

        try
        {
            previous.Source.Cancel();
        }
        catch (AggregateException exception)
        {
            ForgeLog.Warn("message-session", $"a cancellation callback threw while stopping deliveries: {exception.Message}");
        }

        // Retired only after the cancel returned: a worker that leaves while the cancel is still signalling would otherwise
        // hand the source to disposal while this stop is still about to touch it.
        MarkCancelled(previous);
        foreach (var delivery in stopped)
        {
            // Not awaited: this runs on the UI thread (the stop button), and the answer's own bookkeeping - handing it to the
            // seam or keeping it in the initiator's history - must not hold the window. AnswerAsync catches everything.
            _ = AnswerAsync(delivery, Receipt(delivery, new SessionTurnOutcome(string.Empty, SessionReplyStatus.Stopped, text)));
        }

        return stopped.Count;
    }

    /// <summary>
    /// Releases the messenger's one owned primitive: the stop gate of the deliveries running now. The gate is swapped
    /// out - deliberately not cancelled, so a delivery that is still unwinding keeps its token and finishes exactly as
    /// before - and disposed once its last worker leaves, so nobody ever touches a disposed token source. Deliveries
    /// that start afterwards run on the fresh gate, like the deliveries after a stop. Idempotent; the host calls it
    /// when its own owner is being torn down, after the stop paths have run.
    /// </summary>
    public void Dispose()
    {
        StopGate retired;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            retired = stopGate;
            // No cancel here, unlike CancelPending: the disposal owns the messenger, not the turns, and a receipt a
            // stop has not asked for would drop a finished turn's answer.
            retired.Retired = true;
            retired.Cancelled = true;
            stopGate = new StopGate();
        }

        Retire(retired);
    }

    /// <summary>
    /// <c>message_session</c>'s body: resolve the target among the other Active main sessions of the same workspace, make sure
    /// the target is still there, then enqueue. Never waits for the target: the answer says "已投递" (it starts now) or
    /// "已排队" (it waits behind work the target already has), and in both cases that there is no result yet.
    /// <para>An active target takes the message whether or not this process has run a turn for it: the app opens the
    /// session's own tab and runs it there (<see cref="ISessionMessageEndpoint.RunSessionTurnAsync"/>).</para>
    /// </summary>
    public async Task<ToolResult> SendAsync(ToolContext context, string? targetName, string? message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var text = message ?? string.Empty;
        if (string.IsNullOrWhiteSpace(targetName))
        {
            return Error("message_session needs a target: the session's name as the tree and the @ picker show it.");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return Error("message_session needs a message: what the target should read as its next user message.");
        }

        var current = anchor();
        if (current is null)
        {
            return Error("This host has no root session yet, so there is no session to deliver to.");
        }

        var initiator = context.SessionId;
        if (!string.Equals(initiator, current.SessionId, StringComparison.Ordinal))
        {
            return Error("Only the session's own root agent can deliver messages.");
        }

        SessionInfo? root;
        if (store is not null)
        {
            try
            {
                root = await store.GetSessionAsync(current.SessionId, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                return Error($"The session could not be read, so it cannot deliver messages: {exception.Message}");
            }
        }
        else
        {
            root = null;
        }

        if (root is { Status: not SessionStatus.Active })
        {
            return Error("The session is no longer active, so it cannot deliver messages.");
        }

        var initiatorName = NameOf(root, initiator);
        var resolved = await ResolveAsync(current.SessionId, root?.WorkspacePath ?? string.Empty, targetName.Trim(), ct).ConfigureAwait(false);
        if (resolved.Error is { } problem)
        {
            return Error(problem);
        }

        var target = resolved.Target!;

        // A receipt this turn already took off its inbox is answered here: delivering straight back to that session is what
        // lets two sessions ping-pong with nobody reading in between. Only that target is refused - the fan-out to the other
        // sessions of the batch stays available.
        if (context.AnsweredSessionIds?.Contains(target.SessionId) == true)
        {
            return Error(
                $"This turn already took '{target.Name}'s receipt, so it cannot deliver back to that session: answer it here "
                + "instead of sending it on.");
        }
        var endpointNow = endpoint();
        if (endpointNow is null)
        {
            return Error("This host is not connected to the app's sessions, so nothing can be delivered.");
        }

        // Read the busy state before taking the gate, never inside it: IsBusy marshals to the UI thread (the app's
        // implementation does) and the UI thread itself takes that same gate when the user presses stop, so a call made
        // under the lock would wedge the tool thread against the stop button. It only decides the wording below.
        var targetBusy = endpointNow.IsBusy(target.SessionId);
        var id = Interlocked.Increment(ref dispatchSequence);
        var delivery = new PendingDelivery(
            id,
            initiator,
            initiatorName,
            target.SessionId,
            target.Name,
            text,
            context.MessageSeq);
        bool queued;
        bool start;
        Mailbox box;
        lock (gate)
        {
            box = mailboxFor(target.SessionId);
            if (box.Queue.Count >= MaxQueuedDeliveries)
            {
                return Error(
                    $"The session '{target.Name}' already has {MaxQueuedDeliveries} deliveries waiting, so this one was not queued: "
                    + "each of them runs a whole turn there. Send it again once it has worked through them.");
            }

            // What the target already owes: the mailbox work read under the gate here, plus the busy reading taken above
            // (its own run or a turn this host does not queue - the user's turn on the root, or one in the session's tab).
            queued = box.Running || box.Queue.Count > 0 || targetBusy;
            box.Queue.Enqueue(delivery);
            start = !box.Draining;
            if (start)
            {
                box.Running = true;
                box.Draining = true;
            }
        }

        if (start)
        {
            _ = Task.Run(() => DrainAsync(target.SessionId, box), CancellationToken.None);
        }

        return new ToolResult(
            queued
                ? string.Format(CultureInfo.InvariantCulture, "已排队 #{0}（未完成，你现在没有结果）", id)
                : string.Format(CultureInfo.InvariantCulture, "已投递 #{0}（未完成，你现在没有结果）", id));
    }

    /// <summary>Resolves a target name to another active main session of the same workspace; errors are model text.</summary>
    private async Task<Resolved> ResolveAsync(
        string rootSessionId,
        string workspacePath,
        string name,
        CancellationToken ct)
    {
        var catalog = SessionCatalogs.From(store);
        if (catalog is null || store is null)
        {
            return new Resolved(null, "This session's store cannot list sessions, so no target can be resolved.");
        }

        var sessions = await catalog
            .QueryAsync(
                new SessionQuery
                {
                    ParentSessionId = string.Empty,
                    WorkspacePath = string.IsNullOrWhiteSpace(workspacePath) ? null : workspacePath,
                },
                ct)
            .ConfigureAwait(false);
        List<Target> matches = [];
        var invalidated = false;
        foreach (var session in sessions)
        {
            if (session.ParentSessionId is not null
                || string.Equals(session.Id, rootSessionId, StringComparison.Ordinal)
                || !OccupancyKey.Same(session.WorkspacePath, workspacePath))
            {
                continue;
            }

            var sessionName = NameOf(session, session.Id);
            if (!string.Equals(sessionName, name, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(session.Id, name, StringComparison.Ordinal))
            {
                continue;
            }

            if (session.Status != SessionStatus.Active)
            {
                // The target was archived or closed: that name is not answered for by a dead session.
                invalidated = true;
                continue;
            }

            matches.Add(new Target(session.Id, sessionName));
        }

        return matches.Count switch
        {
            1 => new Resolved(matches[0], null),
            0 => invalidated
                ? new Resolved(null, $"The session '{name}' is no longer active, so it cannot take a message.")
                : new Resolved(null, $"There is no other active session named '{name}' in this workspace."),
            _ => new Resolved(
                null,
                $"More than one session is named '{name}' in this workspace, so the target is ambiguous; the user has to rename one of them."),
        };
    }

    private static string NameOf(SessionInfo? session, string fallback) =>
        string.IsNullOrWhiteSpace(session?.Title) ? fallback : session!.Title;

    private Mailbox mailboxFor(string targetSessionId) =>
        mailboxes.TryGetValue(targetSessionId, out var box) ? box : mailboxes[targetSessionId] = new Mailbox();

    /// <summary>
    /// One generation of the stop gate: the token source the deliveries dispatched together share, and how many workers
    /// still hold its token. A gate retired by a stop (cancelled) or by the disposal (handed over untouched) is disposed
    /// only once its last holder leaves - a worker inside a delivery registers cancellation callbacks on that very token,
    /// and a token whose source is disposed refuses them.
    /// </summary>
    private sealed class StopGate
    {
        /// <summary>The stop token handed to every delivery of this generation.</summary>
        public CancellationTokenSource Source { get; } = new();

        /// <summary>Workers holding <see cref="Source"/>'s token right now; guarded by the messenger's gate.</summary>
        public int Users;

        /// <summary>Whether this generation was swapped out by a stop or by the disposal; guarded by the messenger's gate.</summary>
        public bool Retired;

        /// <summary>
        /// Whether the party that retired this gate is done with it: a stop sets this once its cancel returned, the
        /// disposal sets it up front because it cancels nothing. Guarded by the messenger's gate.
        /// </summary>
        public bool Cancelled;

        /// <summary>Whether <see cref="Source"/> was disposed; guarded by the messenger's gate.</summary>
        public bool Disposed;
    }

    /// <summary>One target's queue: deliveries run one at a time, in arrival order, so a target never runs two of them at once.</summary>
    private sealed class Mailbox
    {
        public Queue<PendingDelivery> Queue { get; } = new();

        /// <summary>The worker has not drained the queue to empty yet (a delivery is waiting or running).</summary>
        public bool Running { get; set; }

        /// <summary>A worker task was started for this mailbox; exactly one runs at a time.</summary>
        public bool Draining { get; set; }

        /// <summary>The delivery the worker took out of the queue and has not finished yet; <see cref="CancelPending"/> stops it.</summary>
        public PendingDelivery? Current { get; set; }
    }

    private sealed record Target(string SessionId, string Name);

    private sealed record Resolved(Target? Target, string? Error);

    /// <summary>One delivery waiting in a mailbox: what it says, who asked for it (id and name, as the target's card shows it)
    /// and the dispatch call the receipt points back at.</summary>
    private sealed record PendingDelivery(
        long DispatchId,
        string InitiatorSessionId,
        string InitiatorName,
        string TargetSessionId,
        string TargetName,
        string Message,
        long PromptSeq)
    {
        /// <summary>
        /// Whether this delivery was answered; read and written under the messenger's gate, because <see cref="CancelPending"/> and
        /// the worker that runs the delivery can both reach <see cref="AnswerAsync"/> for it. "Answered" is not "handed to the
        /// seam": the answer also counts when the receipt went into the initiator's own history instead.
        /// </summary>
        public bool Replied { get; set; }

        /// <summary>
        /// How the delivery's turn ended, recorded under the messenger's gate the moment the turn returned and before the
        /// receipt is worked out. <see cref="CancelPending"/> reads it to tell a delivery that is still
        /// running (a stop owns that one) from one that already ended and is only assembling its answer: rewriting the second
        /// one as "已停止" would drop the finished turn's receipt for good, because <see cref="Replied"/> lets the stop's line win.
        /// </summary>
        public SessionTurnOutcome? Outcome { get; set; }
    }

    /// <summary>Records how a delivery's turn ended, so <see cref="CancelPending"/> leaves a finished delivery to its worker.</summary>
    private void MarkEnded(PendingDelivery delivery, SessionTurnOutcome outcome)
    {
        lock (gate)
        {
            delivery.Outcome = outcome;
        }
    }

    /// <summary>
    /// Records that the stop which retired <paramref name="retired"/> has finished cancelling it, and hands it to disposal
    /// when no worker holds its token any more. Called only after <see cref="CancelPending"/>'s cancel returned, so the
    /// source is never disposed while a stop is still about to signal it.
    /// </summary>
    private void MarkCancelled(StopGate retired)
    {
        CancellationTokenSource? source = null;
        lock (gate)
        {
            retired.Cancelled = true;
            if (!retired.Disposed && retired.Users == 0)
            {
                retired.Disposed = true;
                source = retired.Source;
            }
        }

        // Outside the lock: nothing can reach the source any more (no worker, no pending cancel), and the lock stays cheap.
        source?.Dispose();
    }

    /// <summary>
    /// Hands a retired gate to disposal once - and only once - its last worker has left and the party that retired it is
    /// done with it (a stop has finished cancelling, or the disposal never cancels at all). Called by every worker that
    /// leaves a delivery and by the party that retires; whoever sees the gate idle disposes it, the flag makes it exactly one.
    /// </summary>
    private void Retire(StopGate retired)
    {
        CancellationTokenSource? source = null;
        lock (gate)
        {
            if (!retired.Retired || retired.Disposed || !retired.Cancelled || retired.Users > 0)
            {
                return;
            }

            retired.Disposed = true;
            source = retired.Source;
        }

        source?.Dispose();
    }

    /// <summary>Takes deliveries one at a time until the queue is empty, then releases the mailbox and drops it: a target that is
    /// idle again holds no state here, so a long-lived host does not accumulate one empty <see cref="Mailbox"/> per target it
    /// ever delivered to.</summary>
    private async Task DrainAsync(string targetSessionId, Mailbox box)
    {
        try
        {
            while (true)
            {
                PendingDelivery delivery;
                CancellationToken stop;
                StopGate held;
                lock (gate)
                {
                    if (box.Queue.Count == 0)
                    {
                        box.Running = false;
                        box.Draining = false;
                        if (mailboxes.TryGetValue(targetSessionId, out var current) && ReferenceEquals(current, box))
                        {
                            mailboxes.Remove(targetSessionId);
                        }

                        return;
                    }

                    delivery = box.Queue.Dequeue();
                    box.Current = delivery;
                    held = stopGate;
                    held.Users++;
                    stop = held.Source.Token;
                }

                try
                {
                    await DeliverAsync(delivery, stop).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // A delivery that blew up still owes the initiator a receipt: the catch above only covers the turn itself,
                    // so a broken seam ends in the same place as a failed turn instead of a silent hole. Recording the outcome
                    // first keeps a stop that arrives in this moment from taking the answer away from the worker.
                    var failed = new SessionTurnOutcome(string.Empty, SessionReplyStatus.Failed, exception.Message);
                    MarkEnded(delivery, failed);
                    try
                    {
                        await AnswerAsync(delivery, Receipt(delivery, failed)).ConfigureAwait(false);
                    }
                    catch (Exception answerException) when (answerException is not OutOfMemoryException)
                    {
                        ForgeLog.Error(
                            "message-session",
                            $"message_session: failed delivery #{delivery.DispatchId} could not be answered: {answerException.Message}\n{Receipt(delivery, failed)}",
                            answerException);
                    }
                }
                finally
                {
                    lock (gate)
                    {
                        if (ReferenceEquals(box.Current, delivery))
                        {
                            box.Current = null;
                        }

                        // The delivery is done with the token, so this worker no longer counts against its generation: a
                        // retired gate can now be handed to disposal, by this worker or by the party that retired it.
                        held.Users--;
                    }

                    Retire(held);
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // An unexpected fault must not leave Draining set forever: release the mailbox and give any queued delivery a
            // fresh worker instead of stranding every later send behind a dead drain task.
            var restart = false;
            lock (gate)
            {
                box.Running = false;
                box.Draining = false;
                box.Current = null;
                if (box.Queue.Count > 0 && !disposed)
                {
                    box.Running = true;
                    box.Draining = true;
                    restart = true;
                }
                else if (mailboxes.TryGetValue(targetSessionId, out var current) && ReferenceEquals(current, box))
                {
                    mailboxes.Remove(targetSessionId);
                }
            }

            ForgeLog.Error("message-session", $"message_session: drain of '{targetSessionId}' failed", exception);
            if (restart)
            {
                _ = Task.Run(() => DrainAsync(targetSessionId, box), CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Runs the delivery's turn and answers it: the outcome is recorded before the receipt is built, because everything
    /// after the turn is bookkeeping on an answer that already exists - a stop that arrives while it runs
    /// must not throw that answer away (it would be the only line the initiator ever reads).
    /// </summary>
    private async Task DeliverAsync(PendingDelivery delivery, CancellationToken stop)
    {
        switch (await InitiatorStateAsync(delivery).ConfigureAwait(false))
        {
            case InitiatorState.Gone:
                // The sender left Active while this delivery sat in the queue (its tab closed, it was archived): a turn whose
                // only reader is gone must not run, and a receipt nobody can read any more must not be written. Dropped exactly
                // here, at the moment its turn came up - never eagerly, so the queue ahead of it kept its order and the dequeue
                // itself released the slot. Still logged: an intended silence has to be findable.
                ForgeLog.Warn("message-session", $"message_session: delivery dropped, initiator '{delivery.InitiatorSessionId}' is no longer active");
                return;

            case InitiatorState.Unreadable:
                // The store failed, the sender did not leave: skip the turn (nothing proves a reader) but keep the promise
                // that every delivery ends in a receipt unless its sender is gone.
                var unreadable = new SessionTurnOutcome(string.Empty, SessionReplyStatus.Failed, UnreadableInitiatorReason);
                MarkEnded(delivery, unreadable);
                await AnswerAsync(delivery, Receipt(delivery, unreadable)).ConfigureAwait(false);
                return;
        }

        var outcome = await RunTurnAsync(delivery, stop).ConfigureAwait(false);
        MarkEnded(delivery, outcome);
        await AnswerAsync(delivery, await BuildReceiptAsync(delivery, outcome).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the target's turn through the app's live view. A session the app cannot open or run has nowhere to execute,
    /// so the delivery fails with a clear reason instead of inventing a turn.
    /// </summary>
    private async Task<SessionTurnOutcome> RunTurnAsync(PendingDelivery delivery, CancellationToken stop)
    {
        var seam = endpoint();
        if (seam is null)
        {
            return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Failed, "the app's sessions are not connected");
        }

        var request = new SessionTurnRequest(delivery.TargetSessionId, delivery.Message, delivery.InitiatorSessionId, delivery.InitiatorName);
        try
        {
            if (await seam.RunSessionTurnAsync(request, stop).ConfigureAwait(false) is { } throughTheView)
            {
                return throughTheView;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The session was stopped while the delivery waited for the target: the receipt says so instead of reporting the
            // cancellation as a failure of the turn.
            return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Stopped, StoppedReason);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Failed, exception.Message);
        }

        if (await ClosedAsync(delivery.TargetSessionId).ConfigureAwait(false) is { } closed)
        {
            return closed;
        }

        return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Failed, "the session has no open view");
    }
    /// <summary>
    /// The one definition of "the other session is closed": its stored row left <see cref="SessionStatus.Active"/> (archived,
    /// deleted) or is not there at all. The app's views and this host's instances never enter it - a session whose tab is closed
    /// but whose row is still Active can still take the delivery - so only the store answers. Null while the session is Active,
    /// which leaves the reason to the caller: a host that cannot run an active session is a failure, never "closed".
    /// </summary>
    private async Task<SessionTurnOutcome?> ClosedAsync(string sessionId)
    {
        if (store is null)
        {
            // Nothing to read the row from: that is not a closed session.
            return null;
        }

        try
        {
            return await store.GetSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false) is { Status: SessionStatus.Active }
                ? null
                : new SessionTurnOutcome(string.Empty, SessionReplyStatus.Failed, ClosedReason());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Unreadable is not closed: report the failure instead of claiming the session was archived or missing.
            ForgeLog.Warn("message-session", $"message_session: the target '{sessionId}' could not be read: {exception.Message}");
            return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Failed, $"The target session could not be read: {exception.Message}");
        }
    }

    /// <summary>The receipt's reason for a session that is closed - the wire text of "已关", one definition for both directions.</summary>
    internal static string ClosedReason() => "会话已归档或不存在（目标会话）";

    /// <summary>
    /// Reads the sender's row again at the moment the delivery's turn comes up: the mailbox may have held the message for as
    /// long as the target needed, and the session that asked for it may have closed or been archived meanwhile. Such a
    /// delivery is dropped without a turn and without a receipt (forge-core "会话间投递"): the asker is gone, so there is no
    /// reader left for either — and the drop is logged, because an intentional silence is still something an operator has
    /// to be able to see. A store that cannot answer is **not** a sender that left: that delivery keeps its receipt, so a
    /// transient read failure can never make a message disappear.
    /// </summary>
    private async Task<InitiatorState> InitiatorStateAsync(PendingDelivery delivery)
    {
        if (store is null)
        {
            // Nothing to read the sender's state from: that is not a reason to drop the delivery.
            return InitiatorState.Active;
        }

        try
        {
            var initiator = await store.GetSessionAsync(delivery.InitiatorSessionId, CancellationToken.None).ConfigureAwait(false);
            return initiator is { Status: SessionStatus.Active } ? InitiatorState.Active : InitiatorState.Gone;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("message-session", $"message_session: the initiator '{delivery.InitiatorSessionId}' could not be read: {exception.Message}");
            return InitiatorState.Unreadable;
        }
    }

    /// <summary>Where the sender of a queued delivery stands when its turn comes up.</summary>
    private enum InitiatorState
    {
        /// <summary>Still <see cref="SessionStatus.Active"/>: the turn runs and the receipt is owed.</summary>
        Active,

        /// <summary>Gone (archived, closed, removed): no turn, no receipt, one log line.</summary>
        Gone,

        /// <summary>The store could not answer. Not gone: the turn is skipped but the failure receipt is still written.</summary>
        Unreadable,
    }

    private async Task<string> BuildReceiptAsync(PendingDelivery delivery, SessionTurnOutcome outcome)
    {
        var report = outcome.Report ?? string.Empty;
        try
        {
            return SessionReplies.Build(
                delivery.DispatchId.ToString(CultureInfo.InvariantCulture),
                delivery.TargetName,
                outcome.Status,
                outcome.Reason,
                delivery.PromptSeq,
                report);
        }
        catch (ArgumentException)
        {
            // The report is past the caps: the copy has to exist first, so the part that was cut stays readable. Without an
            // artifact store there is nowhere to put it, and a receipt without the pointer still beats no receipt at all.
            var artifactId = await StoreReportAsync(delivery, report).ConfigureAwait(false);
            return artifactId is { Length: > 0 }
                ? SessionReplies.Build(
                    delivery.DispatchId.ToString(CultureInfo.InvariantCulture),
                    delivery.TargetName,
                    outcome.Status,
                    outcome.Reason,
                    delivery.PromptSeq,
                    report,
                    artifactId)
                : SessionReplies.Build(
                    delivery.DispatchId.ToString(CultureInfo.InvariantCulture),
                    delivery.TargetName,
                    outcome.Status,
                    outcome.Reason,
                    delivery.PromptSeq,
                    SessionReplies.Cut(report));
        }
    }

    /// <summary>
    /// Hands one receipt to the app's delivery seam, which owns what this host cannot do: running the receipt as that session's
    /// next task, or storing it when no tab can take it. False when no endpoint is installed (a script, a test), when the seam
    /// answered that it kept nothing (a window closing, a write that failed), or when it threw - the caller keeps it then.
    /// </summary>
    internal async Task<bool> TryDeliverReceiptAsync(string sessionId, ChatMessage message, string? fromSessionId)
    {
        if (endpoint() is not { } seam)
        {
            return false;
        }

        try
        {
            return await seam.DeliverReceiptAsync(sessionId, message, fromSessionId).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("message-session", $"the receipt for '{sessionId}' was not taken by the app: {exception.Message}");
            return false;
        }
    }

    /// <summary>Whether an app is behind this host at all; false means the host itself has to keep the message.</summary>
    internal bool HasEndpoint => endpoint() is not null;

    /// <summary>
    /// The receipt text of one background child. Composing stays here (the receipt's shape and its artifact fallback live in this
    /// class); which conversation it lands in is the host's call, because only the host knows which instances it holds.
    /// </summary>
    internal Task<string> BuildBackgroundReportAsync(BackgroundChildReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return BuildBackgroundReportTextAsync(report);
    }

    /// <summary>The receipt of one background child, with the report stored as an artifact when the caps would have cut it.</summary>
    private async Task<string> BuildBackgroundReportTextAsync(BackgroundChildReport report)
    {
        var reportText = report.Report ?? string.Empty;
        var line = reportText;
        try
        {
            return SessionReplies.BuildChildReport(
                report.ChildSessionId,
                report.Kind,
                report.Status,
                report.Reason,
                line,
                running: report.Running);
        }
        catch (ArgumentException)
        {
            // Past the caps: the copy has to exist first, so the part that was cut stays readable. Without an artifact store
            // the receipt is cut instead - an incomplete receipt still beats a report nobody ever sees.
            var artifactId = await StoreChildReportAsync(report).ConfigureAwait(false);
            return SessionReplies.BuildChildReport(
                report.ChildSessionId,
                report.Kind,
                report.Status,
                report.Reason,
                artifactId is { Length: > 0 } ? line : SessionReplies.Cut(line),
                artifactId,
                running: report.Running);
        }
    }

    private async Task<string?> StoreChildReportAsync(BackgroundChildReport report)
    {
        if (artifacts is null || string.IsNullOrWhiteSpace(report.Report))
        {
            return null;
        }

        try
        {
            var bytes = Encoding.UTF8.GetBytes(report.Report);
            // The report is stored under the session that will read it back, not the child's: the receipt naming this artifact
            // arrives in the parent's transcript, and `read_artifact` refuses another session's id by design.
            var info = await artifacts.PutAsync(
                    report.ParentSessionId,
                    "sub-agent-report.md",
                    bytes,
                    CancellationToken.None)
                .ConfigureAwait(false);
            return info.Id;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("message-session", $"background sub-agent report could not be stored: {exception.Message}");
            return null;
        }
    }

    private async Task<string?> StoreReportAsync(PendingDelivery delivery, string report)
    {
        if (artifacts is null || string.IsNullOrWhiteSpace(report))
        {
            return null;
        }

        try
        {
            var bytes = Encoding.UTF8.GetBytes(report);
            var info = await artifacts.PutAsync(
                    delivery.InitiatorSessionId,
                    string.Concat("session-reply-", delivery.DispatchId.ToString(CultureInfo.InvariantCulture), ".md"),
                    bytes,
                    CancellationToken.None)
                .ConfigureAwait(false);
            return info.Id;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("message-session", $"message_session: the report of #{delivery.DispatchId} was not stored: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// The report cut to the caps by hand, for the one case the artifact store cannot serve: the last line says the rest is
    /// gone, because a receipt that silently lost half its report reads like a short answer.
    /// </summary>
    /// <summary>
    /// Writes one delivery's receipt exactly once. Two callers can get here for the same delivery - the worker that ran its
    /// turn and <see cref="CancelPending"/> - and the initiator must read one answer per dispatch number, whichever came first:
    /// a turn that ended before the stop counts (<see cref="CancelPending"/> no longer answers for a delivery that recorded its
    /// <see cref="PendingDelivery.Outcome"/>, and this first-wins check is the belt to that suspender), a stopped delivery does
    /// not owe a second line.
    /// <para>The answer has two routes and no third: the app's seam when it answers that it kept the receipt, its own history
    /// otherwise. A receipt nobody kept would leave the initiator reading "no message yet" as success - the one outcome the state
    /// line must never produce - so the fallback is not optional and not fire-and-forget from where the turn ended.</para>
    /// </summary>
    private async Task AnswerAsync(PendingDelivery delivery, string receipt)
    {
        lock (gate)
        {
            if (delivery.Replied)
            {
                return;
            }

            delivery.Replied = true;
        }

        if (await TryDeliverReceiptAsync(
                delivery.InitiatorSessionId,
                ChatMessage.Synthetic(receipt, description: delivery.TargetName, source: SyntheticSources.Session),
                delivery.TargetSessionId).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await keepReceipt(
                    delivery.InitiatorSessionId,
                    ChatMessage.Synthetic(receipt, description: delivery.TargetName, source: SyntheticSources.Session),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The last route, and the only place a receipt can end up nowhere: neither the app nor this host's own store kept it.
            // The text itself goes into the log with the failure - a line naming the number and nothing else leaves nothing to
            // recover, and this is the one outcome the initiator can never read.
            ForgeLog.Error(
                "message-session",
                $"message_session: receipt of #{delivery.DispatchId} kept nowhere: {exception.Message}\n{receipt}",
                exception);
        }
    }

    /// <summary>The receipt for a delivery whose turn could not even be reported; shares the shape of a real one.</summary>
    private static string Receipt(PendingDelivery delivery, SessionTurnOutcome outcome)
    {
        var report = outcome.Report ?? string.Empty;
        if (report.Length > 0
            && (report.Length > SessionReplies.ReportCharLimit || report.Split('\n').Length > SessionReplies.ReportLineLimit))
        {
            report = SessionReplies.Cut(report);
        }

        return SessionReplies.Build(
            delivery.DispatchId.ToString(CultureInfo.InvariantCulture),
            delivery.TargetName,
            outcome.Status,
            outcome.Reason,
            delivery.PromptSeq,
            report);
    }

    private static ToolResult Error(string text) => new(text, IsError: true);
}

/// <summary>
/// <c>message_session</c>: pure async delivery from one main session to another Active main session of the same workspace.
/// The tool is always in the root agent's surface - it costs a constant number of prefix bytes and its answer depends on the
/// workspace's sessions, not on the array's shape - and it never runs the target inline: it enqueues, says
/// "已投递"/"已排队" and the reply arrives as a receipt.
/// </summary>
public sealed class MessageSessionTool : ITool, ITurnRepeatableTool
{
    public const string Name = SessionReplies.ToolName;

    private const string Description =
        "Send an async message to another active main session in this workspace. Returns a dispatch number immediately; target runs one turn and posts a receipt (`status`, `report`) later (at next tool boundary or by waking you when idle).\n"
        + "- Guards: duplicate `target`+`message` in one turn is deduplicated; forbidden during a receipt-started turn or back to a session whose receipt arrived this turn.\n"
        + "- `@`-mentions: call before replying with a self-contained task from your own understanding (never copy raw user prompt verbatim; keep your own work), then reply in one short line with dispatch number/status and stop.";

    private readonly SessionMessenger messenger;

    public MessageSessionTool(SessionMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(messenger);
        this.messenger = messenger;
        Definition = new ToolDefinition(Name, Description, SessionReplies.InputSchemaJson);
    }

    public ToolDefinition Definition { get; }

    /// <summary>
    /// It makes another session work, so it is declared a write; the app's approval rules let the delivery itself pass without
    /// a card (the user's @ pick only decided that this turn would deliver), while the target turn's own tool calls keep asking as usual.
    /// </summary>
    public ToolSideEffect SideEffect => ToolSideEffect.Write;

    /// <summary>
    /// The same target and the same words are one delivery, however the model spelled the JSON: the argument text can change
    /// (key order, whitespace, escapes) while the intent does not, so the loop keys the repeat on this instead of the raw text.
    /// </summary>
    public string RepeatKey(ToolCall call)
    {
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var target = String(document.RootElement, "target");
                var message = String(document.RootElement, "message");
                if (target is not null && message is not null)
                {
                    return string.Concat(target, "\u0000", message);
                }
            }
        }
        catch (JsonException)
        {
            // Unreadable arguments are not a delivery either: the raw text keeps them apart and the tool answers with an error.
        }

        return call.ArgumentsJson;
    }

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        string? target;
        string? message;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ToolResult("message_session takes an object with 'target' and 'message'.", IsError: true);
            }

            target = String(document.RootElement, "target");
            message = String(document.RootElement, "message");
        }
        catch (JsonException exception)
        {
            return new ToolResult($"message_session could not read its arguments: {exception.Message}", IsError: true);
        }

        if (target is null || message is null)
        {
            return new ToolResult("message_session needs both 'target' and 'message', as strings.", IsError: true);
        }

        if (context.ReceiptTurn)
        {
            // This turn is an answer to another session's receipt: delivering again would let two sessions ping-pong without a
            // reader. The tool stays declared (its absence would rewrite the cached prefix), so the refusal lives here.
            return new ToolResult(
                "This turn answers another session's receipt, so it cannot deliver: answer it here instead of sending it on.",
                IsError: true);
        }

        return await messenger.SendAsync(context, target, message, ct).ConfigureAwait(false);
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>What the messenger needs from the host's root: the session it belongs to and the directory it works in.</summary>
internal sealed record SessionAnchor(string SessionId, string WorkingDirectory);
