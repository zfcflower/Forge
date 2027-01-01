using System.Diagnostics;
using System.Globalization;
using Forge.Abstractions;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Logging;

namespace Forge.Core.Agents;

public sealed partial class SubAgentScheduler
{
    /// <summary>One background child's run: drive it, then say how it ended.</summary>
    private async Task CompleteInBackgroundAsync(
        AgentInstance instance,
        string task,
        IAgentEventSink sink,
        string parentId,
        Stopwatch watch,
        bool reused,
        ToolContext context,
        long run,
        Action? onCompleted)
    {
        ChatMessage? continuation = null;
        try
        {
            // A background run's token is nobody's: DriveAsync converts a stop into a Stopped outcome, so the only cancellation
            // that can surface here is a run torn down under it. Every failure still owes the parent a report: log the fault and
            // synthesize a failed outcome instead of losing the receipt with a discarded task.
            SubAgentOutcome outcome;
            var reported = false;
            try
            {
                (outcome, continuation) = await DriveToEndAsync(instance, task, sink, parentId, context.SessionId, watch, reused, reports: true, CancellationToken.None)
                    .ConfigureAwait(false);
                if (!IsClosing)
                {
                    await ReportAsync(instance, outcome, parentId, context).ConfigureAwait(false);
                    reported = true;
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("sub-agent", $"background sub-agent '{instance.Id}' failed while reporting: {exception.Message}");
                if (!reported && !IsClosing)
                {
                    var failed = new SubAgentOutcome(instance.Id, FailedText(instance, exception), IsError: true)
                    {
                        Reason = exception.Message,
                    };
                    try
                    {
                        await ReportAsync(instance, failed, parentId, context).ConfigureAwait(false);
                    }
                    catch (Exception reportException) when (reportException is not OutOfMemoryException)
                    {
                        ForgeLog.Error("sub-agent", $"background sub-agent '{instance.Id}' could not report its failure", reportException);
                    }
                }
            }
        }
        finally
        {
            try
            {
                // Runs on every path, including a cancellation that never shapes a report: a caller holding a "one at a time" slot
                // must not be left waiting on a run that is already over.
                onCompleted?.Invoke();
            }
            finally
            {
                lock (gate)
                {
                    // Its own count goes whatever happened, by its own number: this run's report is over, and no other run can have
                    // taken this entry over.
                    RemoveBackgroundRunLocked(instance, run);
                }

                // The run just left the live set; announce it before the report's continuation decides whether another run
                // starts, so no quiet-append window is mistaken for the end of the work.
                NotifyLiveRunsChanged();

                // Only after this round's report: notices queued while reporting (and a leftover from this run's end) drive the
                // child's next round in arrival order instead of overtaking the report that round is still owed.
                try
                {
                    await FinishReportingAsync(instance, continuation, context.SessionId).ConfigureAwait(false);
                }
                finally
                {
                    NotifyLiveRunsChanged();
                }
            }
        }
    }

    /// <summary>Whether no stop covering <paramref name="instance"/> landed since its last run started. Caller holds <see cref="gate"/>.</summary>
    private bool IsWakeGenerationCurrentLocked(AgentInstance instance, string parentSessionId) =>
        instance.BackgroundGeneration == wakeEpochAll
        && instance.BackgroundSessionGeneration == wakeEpochs.GetValueOrDefault(parentSessionId);

    private static string WakeParentSessionId(string? parentSessionId, AgentInstance instance) =>
        string.IsNullOrEmpty(parentSessionId) ? instance.OwningSession : parentSessionId;

    private void RemoveBackgroundRunLocked(AgentInstance instance, long run)
    {
        liveBackgroundRuns.Remove(run);
        if (backgroundRuns.TryGetValue(instance.Id, out var current) && current.Sequence == run)
        {
            backgroundRuns.Remove(instance.Id);
            backgroundStopPending.Remove(instance.Id);
        }
    }

    private void StartWakeChild(AgentInstance instance, ChatMessage message, string parentSessionId, long run, long? inputSeq)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await CompleteWakeChildAsync(instance, message, parentSessionId, run, inputSeq).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Error("sub-agent", $"background wake task of '{instance.Id}' failed unexpectedly", exception);
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Delivers a synthetic completion notice to the sub-agent session that produced it. A running child takes it as an
    /// interjection at its next tool-batch boundary; an idle child is woken for another round, and when that round ends its
    /// report goes back to the parent session. A child dropped from the roster is rebuilt from its stored state first; a stop
    /// that landed since its last run started makes this a quiet history append instead of a new round. False when no stored or
    /// live child owns the session, so the caller keeps its fallback.
    /// </summary>
    internal async Task<bool> TryDeliverSyntheticToChildAsync(string sessionId, ChatMessage message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(message);

        AgentInstance? target;
        lock (gate)
        {
            if (backgroundClosed)
            {
                return false;
            }

            target = FindInstanceBySessionLocked(sessionId);
            if (target is not null && reporting.Contains(target.Id))
            {
                QueuePendingLocked(target.Id, message);
                return true;
            }
        }

        target ??= await RestoreDroppedChildAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        if (target is null)
        {
            return false;
        }

        var parentSessionId = await ParentSessionOfAsync(target).ConfigureAwait(false);
        var acquired = false;
        var wake = false;
        var run = 0L;
        lock (gate)
        {
            if (backgroundClosed)
            {
                return false;
            }

            var candidate = FindInstanceBySessionLocked(sessionId);
            if (candidate is null)
            {
                return false;
            }

            target = candidate;
            if (reporting.Contains(candidate.Id))
            {
                QueuePendingLocked(candidate.Id, message);
                return true;
            }

            if (candidate.Control is null && candidate.TryAcquire())
            {
                acquired = true;
                if (IsWakeGenerationCurrentLocked(candidate, parentSessionId))
                {
                    wake = true;
                    run = ++backgroundRunSequence;
                    backgroundRuns[candidate.Id] = new BackgroundRun(parentSessionId, run);
                    liveBackgroundRuns.Add(run);
                }
            }
        }

        if (wake)
        {
            NotifyLiveRunsChanged();
        }

        if (!acquired)
        {
            target.Interject(message);
            NotifyLiveRunsChanged();
            return true;
        }

        if (!wake)
        {
            Interlocked.Increment(ref liveSpawns);
            NotifyLiveRunsChanged();
            var stored = false;
            try
            {
                stored = await QuietAppendAsync(target, message).ConfigureAwait(false);
            }
            finally
            {
                target.Release();
                Interlocked.Decrement(ref liveSpawns);
                NotifyLiveRunsChanged();
            }

            return stored;
        }

        // Store the synthetic notice before the wake task is scheduled: a crash between scheduling and the loop's own
        // persist cannot lose it, and the app loop adds this already-stored row to history instead of storing it twice.
        try
        {
            var inputSeq = await PersistWakeInputAsync(target, message).ConfigureAwait(false);
            StartWakeChild(target, message, parentSessionId, run, inputSeq);
        }
        catch
        {
            lock (gate)
            {
                RemoveBackgroundRunLocked(target, run);
            }

            NotifyLiveRunsChanged();
            target.Release();
            throw;
        }

        return true;
    }

    private async Task CompleteWakeChildAsync(AgentInstance instance, ChatMessage message, string parentSessionId, long run, long? inputSeq)
    {
        var driven = false;
        ChatMessage? continuation = null;
        try
        {
            var parentId = ResolveParentAgentId(parentSessionId);
            IAgentEventSink sink = SessionEvents is { } events ? new SessionOwnedSink(DropSink.Instance, events) : DropSink.Instance;
            var watch = Stopwatch.StartNew();
            var context = new ToolContext(parentSessionId, instance.WorkingDirectory, Math.Max(0, instance.Depth - 1));
            var task = TextOf(message);
            SubAgentOutcome outcome;
            try
            {
                driven = true;
                (outcome, continuation) = await DriveMessageToEndAsync(instance, message, task, sink, parentId, parentSessionId, watch, reused: false, reports: true, CancellationToken.None, inputSeq)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                outcome = new SubAgentOutcome(instance.Id, FailedText(instance, exception), IsError: true)
                {
                    Reason = exception.Message,
                };
            }

            await ReportAsync(instance, outcome, parentId, context).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"background wake of '{instance.Id}' failed: {exception.Message}");
        }
        finally
        {
            if (!driven)
            {
                instance.Release();
            }

            lock (gate)
            {
                RemoveBackgroundRunLocked(instance, run);
            }

            NotifyLiveRunsChanged();

            try
            {
                if (driven)
                {
                    await FinishReportingAsync(instance, continuation, parentSessionId).ConfigureAwait(false);
                }
            }
            finally
            {
                NotifyLiveRunsChanged();
            }
        }
    }

    /// <summary>
    /// Clears the report-in-flight marker and drives one continuation round for the notices that arrived while the report
    /// was being delivered (plus any leftover from the run itself), keeping per-child reports in round order. Earlier notices
    /// of a batch are appended to history and the last becomes the continuation's input.
    /// </summary>
    private async Task FinishReportingAsync(AgentInstance instance, ChatMessage? continuation, string parentSessionId)
    {
        if (string.IsNullOrEmpty(parentSessionId))
        {
            parentSessionId = instance.OwningSession;
        }

        List<ChatMessage>? messages = null;
        bool acquired;
        var wake = false;
        var run = 0L;
        lock (gate)
        {
            if (continuation is not null)
            {
                (messages ??= []).Add(continuation);
            }

            if (pendingDuringReport.Remove(instance.Id, out var pending))
            {
                (messages ??= []).AddRange(pending);
            }

            // Taking the gate in the same critical section that drops the reporting marker keeps a notice arriving right
            // now from starting a wake of its own ahead of the messages collected here.
            acquired = messages is not null && instance.TryAcquire();
            if (acquired && !backgroundClosed && IsWakeGenerationCurrentLocked(instance, parentSessionId))
            {
                wake = true;
                run = ++backgroundRunSequence;
                backgroundRuns[instance.Id] = new BackgroundRun(parentSessionId, run);
                liveBackgroundRuns.Add(run);
            }

            // The marker ends in the critical section that settles what comes next - a continuation round registered, or
            // nothing left for this child: HasLiveRuns must never read quiet between a report and the round it wakes.
            reporting.Remove(instance.Id);
        }

        if (messages is null)
        {
            return;
        }

        if (!acquired)
        {
            foreach (var message in messages)
            {
                instance.Interject(message);
            }

            NotifyLiveRunsChanged();
            return;
        }

        if (wake)
        {
            NotifyLiveRunsChanged();
        }

        if (!wake)
        {
            try
            {
                foreach (var message in messages)
                {
                    if (!await QuietAppendAsync(instance, message).ConfigureAwait(false))
                    {
                        instance.Interject(message);
                    }
                }
            }
            finally
            {
                instance.Release();
            }

            NotifyLiveRunsChanged();
            return;
        }

        try
        {
            for (var index = 0; index < messages.Count - 1; index++)
            {
                if (!await QuietAppendAsync(instance, messages[index]).ConfigureAwait(false))
                {
                    instance.Interject(messages[index]);
                }
            }

            var last = messages[^1];
            var inputSeq = await PersistWakeInputAsync(instance, last).ConfigureAwait(false);
            StartWakeChild(instance, last, parentSessionId, run, inputSeq);
        }
        catch
        {
            lock (gate)
            {
                RemoveBackgroundRunLocked(instance, run);
            }

            NotifyLiveRunsChanged();
            instance.Release();
            throw;
        }
    }

    private bool HasOutstandingChildWorkLocked(string sessionId)
    {
        foreach (var (agentId, run) in backgroundRuns)
        {
            if (string.Equals(run.SessionId, sessionId, StringComparison.Ordinal)
                && instances.TryGetValue(agentId, out var instance)
                && (instance.IsAcquired || instance.Control is not null))
            {
                return true;
            }
        }

        return false;
    }

    private void QueuePendingLocked(string instanceId, ChatMessage message)
    {
        if (pendingDuringReport.TryGetValue(instanceId, out var pending))
        {
            pending.Add(message);
        }
        else
        {
            pendingDuringReport[instanceId] = [message];
        }
    }

    /// <summary>Schedules the next automatic round for a child that just finished one and still has a synthetic input.</summary>
    private async Task ScheduleContinuation(AgentInstance instance, ChatMessage message, string parentSessionId)
    {
        if (string.IsNullOrEmpty(parentSessionId))
        {
            parentSessionId = instance.OwningSession;
        }

        if (!instance.TryAcquire())
        {
            instance.Interject(message);
            return;
        }

        var wake = false;
        var run = 0L;
        lock (gate)
        {
            if (!backgroundClosed && IsWakeGenerationCurrentLocked(instance, parentSessionId))
            {
                wake = true;
                run = ++backgroundRunSequence;
                backgroundRuns[instance.Id] = new BackgroundRun(parentSessionId, run);
                liveBackgroundRuns.Add(run);
            }
        }

        if (!wake)
        {
            _ = PersistQuietlyAndReleaseTrackedAsync(instance, message);
            return;
        }

        NotifyLiveRunsChanged();

        try
        {
            var inputSeq = await PersistWakeInputAsync(instance, message).ConfigureAwait(false);
            StartWakeChild(instance, message, parentSessionId, run, inputSeq);
        }
        catch
        {
            lock (gate)
            {
                RemoveBackgroundRunLocked(instance, run);
            }

            NotifyLiveRunsChanged();
            instance.Release();
            throw;
        }
    }

    /// <summary>
    /// The quiet continuation with the live-spawn count held for its lifetime: no background run is registered for it, so
    /// without this the session would read quiet between acquiring the child and its appended notice landing.
    /// </summary>
    private async Task PersistQuietlyAndReleaseTrackedAsync(AgentInstance instance, ChatMessage message)
    {
        Interlocked.Increment(ref liveSpawns);
        NotifyLiveRunsChanged();
        try
        {
            await PersistQuietlyAndReleaseAsync(instance, message).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref liveSpawns);
            NotifyLiveRunsChanged();
        }
    }

    private async Task PersistQuietlyAndReleaseAsync(AgentInstance instance, ChatMessage message)
    {
        try
        {
            if (!await QuietAppendAsync(instance, message).ConfigureAwait(false))
            {
                instance.Interject(message);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"synthetic notice of '{instance.SessionId}' could not be persisted: {exception.Message}");
            instance.Interject(message);
        }
        finally
        {
            instance.Release();
        }
    }

    /// <summary>
    /// Appends one wake notice to the child's stored session and live history before a round starts, so a crash or a
    /// stopped-before-start run cannot leave the store and the instance disagreeing. Answers null when the store refused
    /// it, so the loop falls back to its normal persist; 0 means the scheduler has no store and the notice is memory-only.
    /// </summary>
    private async Task<long?> PersistWakeInputAsync(AgentInstance instance, ChatMessage message)
    {
        if (store is null)
        {
            instance.Add(message, 0);
            return 0;
        }

        try
        {
            message = await ExternalizeForHistoryAsync(message, CancellationToken.None).ConfigureAwait(false);
            var seq = await store.AppendAsync(instance.SessionId, message, null, CancellationToken.None).ConfigureAwait(false);
            instance.Add(message, seq);
            return seq;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"wake notice for '{instance.SessionId}' could not be stored: {exception.Message}");
            return null;
        }
    }

    /// <summary>Appends one synthetic notice to the child's stored and in-memory history without driving a round.</summary>
    private async Task<bool> QuietAppendAsync(AgentInstance instance, ChatMessage message)
    {
        if (store is null)
        {
            instance.Add(message, 0);
            return true;
        }

        try
        {
            message = await ExternalizeForHistoryAsync(message, CancellationToken.None).ConfigureAwait(false);
            var seq = await store.AppendAsync(instance.SessionId, message, null, CancellationToken.None).ConfigureAwait(false);
            instance.Add(message, seq);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"synthetic notice for '{instance.SessionId}' could not be stored: {exception.Message}");
            return false;
        }
    }

    private async Task<ChatMessage> ExternalizeForHistoryAsync(ChatMessage message, CancellationToken ct) =>
        store is IMediaStore mediaStore
            ? await MessageMedia.ExternalizeAsync(mediaStore, message, ct).ConfigureAwait(false)
            : message;

    /// <summary>The direct parent session of <paramref name="instance"/>, or its owning session when the row cannot be read.</summary>
    private async Task<string> ParentSessionOfAsync(AgentInstance instance)
    {
        var parent = instance.OwningSession;
        if (store is null)
        {
            return parent;
        }

        try
        {
            return (await store.GetSessionAsync(instance.SessionId, CancellationToken.None).ConfigureAwait(false))?.ParentSessionId ?? parent;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"parent of background child '{instance.SessionId}' could not be read: {exception.Message}");
            return parent;
        }
    }

    /// <summary>Rebuilds a child dropped by memory pressure, reuse pruning or a restart when its synthetic notice arrives.</summary>
    private async Task<AgentInstance?> RestoreDroppedChildAsync(string sessionId, CancellationToken ct)
    {
        if (stateStore is null || RootSessionId.Length == 0)
        {
            return null;
        }

        RestorableSubAgent? candidate;
        try
        {
            candidate = await stateStore.FindSubAgentStateAsync(RootSessionId, sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("sub-agent", $"state of background child '{sessionId}' could not be read: {exception.Message}");
            return null;
        }

        if (candidate is null || !string.Equals(candidate.State.SessionId, sessionId, StringComparison.Ordinal))
        {
            return null;
        }

        var instance = await BuildRestoredInstanceAsync(candidate, ct).ConfigureAwait(false);
        if (instance is null)
        {
            return null;
        }

        lock (gate)
        {
            if (backgroundClosed)
            {
                return null;
            }

            if (instances.TryGetValue(candidate.State.AgentId, out var present))
            {
                return string.Equals(present.SessionId, sessionId, StringComparison.Ordinal) ? present : null;
            }

            instances[candidate.State.AgentId] = instance;
            Account(candidate.State, instance);
        }

        return instance;
    }

    private AgentInstance? FindInstanceBySessionLocked(string sessionId)
    {
        // Session ids are globally unique and one live instance owns a session, so the first match is the only match.
        foreach (var candidate in instances.Values)
        {
            if (string.Equals(candidate.SessionId, sessionId, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private string ResolveParentAgentId(string parentSessionId)
    {
        if (RootSessionId.Length > 0 && string.Equals(parentSessionId, RootSessionId, StringComparison.Ordinal))
        {
            return RootAgentId;
        }

        lock (gate)
        {
            foreach (var instance in instances.Values)
            {
                if (string.Equals(instance.SessionId, parentSessionId, StringComparison.Ordinal))
                {
                    return instance.Id;
                }
            }
        }

        return string.Empty;
    }

    private sealed class DropSink : IAgentEventSink
    {
        public static readonly DropSink Instance = new();

        public void Emit(AgentEvent value)
        {
        }
    }

    /// <summary>How one finished child is reported to the session that spawned it (see <see cref="BackgroundReports"/>).</summary>
    private async Task ReportAsync(
        AgentInstance instance,
        SubAgentOutcome outcome,
        string parentId,
        ToolContext context)
    {
        // Shaped once per spawn: what the tool records about its child (a review's verdict, the step ledger) is the tool's
        // business, not the delivery's. While the child still has background work of its own the shaper is kept back: the interim
        // still-running report must not record an early verdict, and the wake round that finishes that work uses it instead.
        string? text = outcome.Text;
        Func<SubAgentOutcome, string, ValueTask<string?>>? shapeReport = null;
        bool deferred;
        lock (gate)
        {
            deferred = deferredShapeReports.ContainsKey(instance.Id);
        }

        if (deferred)
        {
            var jobsRunning = HasOutstandingBackgroundWork?.Invoke(instance.SessionId) == true;
            lock (gate)
            {
                if (deferredShapeReports.TryGetValue(instance.Id, out var stored)
                    && (!(jobsRunning || HasOutstandingChildWorkLocked(instance.SessionId)) || outcome.IsError || outcome.Stopped))
                {
                    deferredShapeReports.Remove(instance.Id);
                    shapeReport = stored;
                }
            }
        }

        if (shapeReport is not null)
        {
            try
            {
                text = await shapeReport(outcome, instance.SessionId).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The tool that started this child could not say what its report should read: the child's own text still gets
                // delivered, so a review never disappears because its report block could not be read.
                ForgeLog.Warn("sub-agent", $"the report of background sub-agent '{instance.Id}' could not be shaped: {exception.Message}");
            }
        }

        if (text is null)
        {
            return;
        }

        if (BackgroundReports is not { } reports)
        {
            await NotifyReportDeliveryFailedAsync(instance.SessionId).ConfigureAwait(false);
            return;
        }

        var report = new BackgroundChildReport(
            context.SessionId,
            parentId,
            instance.Id,
            instance.SessionId,
            instance.Definition.Name,
            StatusOf(outcome),
            outcome.Reason,
            text);
        try
        {
            await reports(report).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"background sub-agent report failed: {exception.Message}");
            await NotifyReportDeliveryFailedAsync(instance.SessionId).ConfigureAwait(false);
            return;
        }

        await NotifyReportAcceptedAsync(instance.SessionId).ConfigureAwait(false);
    }

    /// <summary>
    /// Raised after a background child's report has been accepted by the delivery seam (the durable outbox holds it, or the
    /// parent already has it), with the child's session id. The ReviewRunner uses it to turn its findings from drafts into
    /// sent comments only once the report carrying their ids is actually accepted.
    /// </summary>
    public Func<string, ValueTask>? ReportAccepted { get; set; }

    /// <summary>
    /// Raised when a background child's report could not be handed to the delivery seam at all, with the child's session id.
    /// </summary>
    public Func<string, ValueTask>? ReportDeliveryFailed { get; set; }

    private async ValueTask NotifyReportAcceptedAsync(string childSessionId)
    {
        try
        {
            if (ReportAccepted is { } accepted)
            {
                await accepted(childSessionId).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"report-accepted listener of '{childSessionId}' threw: {exception.Message}");
        }
    }

    private async ValueTask NotifyReportDeliveryFailedAsync(string childSessionId)
    {
        try
        {
            if (ReportDeliveryFailed is { } failed)
            {
                await failed(childSessionId).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"report-failed listener of '{childSessionId}' threw: {exception.Message}");
        }
    }

    /// <summary>
    /// Takes the interjections a child run never reached a boundary for. All but the last are persisted into its stored and
    /// in-memory history; the last is handed back to the caller, which stores it once before any continuation wake round
    /// starts (or appends it quietly when no round runs).
    /// </summary>
    private async Task<ChatMessage?> TakeFollowUpAsync(AgentInstance instance)
    {
        var leftovers = instance.TakeInterjections();
        if (leftovers.Count == 0)
        {
            return null;
        }

        if (store is null)
        {
            for (var index = 0; index < leftovers.Count - 1; index++)
            {
                instance.Add(leftovers[index].ToMessage(), 0);
            }

            return leftovers[^1].ToMessage();
        }

        for (var index = 0; index < leftovers.Count - 1; index++)
        {
            var message = leftovers[index].ToMessage();
            try
            {
                message = await ExternalizeForHistoryAsync(message, CancellationToken.None).ConfigureAwait(false);
                var seq = await store.AppendAsync(instance.SessionId, message, null, CancellationToken.None).ConfigureAwait(false);
                instance.Add(message, seq);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                instance.ReturnInterjections(leftovers, index);
                ForgeLog.Warn("sub-agent", $"a leftover interjection could not be stored: {exception.Message}");
                return null;
            }
        }

        return leftovers[^1].ToMessage();
    }

    /// <summary>
    /// Persists the interjections a child's run never reached a boundary for. A child has no tab and no guaranteed next
    /// turn, so an interjected message would otherwise sit in memory and vanish with the instance. The store is the one
    /// place the next turn - or a reopened session - reads it from.
    /// </summary>
    internal async Task PersistLeftoverInterjectionsAsync(AgentInstance instance)
    {
        if (store is null)
        {
            return;
        }

        var leftovers = instance.TakeInterjections();
        for (var index = 0; index < leftovers.Count; index++)
        {
            var interjection = leftovers[index];
            var message = interjection.ToMessage();
            try
            {
                message = await ExternalizeForHistoryAsync(message, CancellationToken.None).ConfigureAwait(false);
                var seq = await store.AppendAsync(instance.SessionId, message, null, CancellationToken.None).ConfigureAwait(false);
                instance.Add(message, seq);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The store could not take it: this one and everything behind it go back to the inbox in their original order, so
                // nothing is dropped and nothing overtakes what was typed before it.
                instance.ReturnInterjections(leftovers, index);

                ForgeLog.Warn("sub-agent", $"a leftover interjection could not be stored: {exception.Message}");
                return;
            }
        }
    }

    /// <summary>How one finished background child ended, in the terms the reply receipt's status line uses.</summary>
    private static SessionReplyStatus StatusOf(SubAgentOutcome outcome) => outcome switch
    {
        { Stopped: true } => SessionReplyStatus.Stopped,
        { IsError: true } => SessionReplyStatus.Failed,
        _ => SessionReplyStatus.Completed,
    };
}
