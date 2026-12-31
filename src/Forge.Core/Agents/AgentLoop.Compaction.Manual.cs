using Forge.Abstractions;
using Forge.Logging;
using Forge.Core.Providers;

namespace Forge.Core.Agents;

public sealed partial class AgentLoop
{
    internal async Task<ManualCompactionRequest> RequestManualCompactionAsync(
        AgentInstance instance,
        IAgentEventSink sink,
        string? inputId,
        string? delivery,
        CancellationToken ct)
    {
        var normalizedDelivery = string.IsNullOrWhiteSpace(delivery) ? "steer" : delivery.Trim().ToLowerInvariant();
        if (normalizedDelivery is not ("steer" or "queue"))
        {
            throw new ArgumentException("delivery must be 'steer' or 'queue'.", nameof(delivery));
        }

        ObjectDisposedException.ThrowIf(compactionDisposed, typeof(AgentLoop));
        var id = string.IsNullOrWhiteSpace(inputId)
            ? string.Concat("cmp_", Guid.NewGuid().ToString("N"))
            : inputId.Trim();
        await manualAdmissionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(compactionDisposed, typeof(AgentLoop));

            // A live in-memory request wins over its own durable Running row: a repeat must wait on the live completion,
            // never receive a made-up finished outcome from the row the executor has not settled yet.
            lock (manualCompactionGate)
            {
                if (manualCompactionsById.TryGetValue(id, out var byId))
                {
                    if (!string.Equals(byId.SessionId, instance.SessionId, StringComparison.Ordinal))
                    {
                        throw new CompactionConflictException(id);
                    }

                    return PendingRequest(byId, existing: true);
                }
            }

            var store = services.Store;
            if (store is not null)
            {
                if (await store.FindCompactionByInputIdAsync(id, ct).ConfigureAwait(false) is { } existing)
                {
                    return ExistingDurableRequest(existing, instance.SessionId, id, normalizedDelivery);
                }

                if (SessionMessageIds.TryParse(id, out var isCompactionRecord, out var existingSeq)
                    && await DurableRowExistsAsync(store, instance.SessionId, isCompactionRecord, existingSeq, ct).ConfigureAwait(false))
                {
                    throw new CompactionConflictException(id);
                }
            }

            lock (manualCompactionGate)
            {
                ObjectDisposedException.ThrowIf(compactionDisposed, typeof(AgentLoop));
                if (manualCompactionsBySession.TryGetValue(instance.SessionId, out var existingPending))
                {
                    return PendingRequest(existingPending, existing: true);
                }
            }

            var createdAt = CurrentCompaction.Clock.GetUtcNow();
            long? seq = null;
            if (store is not null)
            {
                var reserved = new CompactionRecord(
                    instance.SessionId,
                    0,
                    CompactionStatus.Running,
                    CompactionReason.Manual,
                    string.Empty,
                    At: createdAt)
                {
                    InputId = id,
                    InputDelivery = normalizedDelivery,
                };
                try
                {
                    seq = await store.AppendCompactionAsync(instance.SessionId, reserved, ct).ConfigureAwait(false);
                }
                catch (Microsoft.Data.Sqlite.SqliteException exception) when (exception.SqliteErrorCode == 19)
                {
                    // Another session or host claimed the id first; the unique input_id index is the admission fence.
                    var existing = await store.FindCompactionByInputIdAsync(id, CancellationToken.None).ConfigureAwait(false);
                    if (existing is not null)
                    {
                        return ExistingDurableRequest(existing, instance.SessionId, id, normalizedDelivery);
                    }

                    throw;
                }
            }

            PendingManualCompaction pending;
            bool startDrain;
            var discardedAfterReserve = false;
            lock (manualCompactionGate)
            {
                pending = new PendingManualCompaction(
                    id,
                    instance.SessionId,
                    normalizedDelivery,
                    createdAt,
                    sink,
                    instance,
                    seq);
                discardedAfterReserve = compactionDisposed;
                if (!discardedAfterReserve)
                {
                    manualCompactionsBySession[instance.SessionId] = pending;
                    manualCompactionsById[id] = pending;
                    startDrain = instance.Depth == 0 && Volatile.Read(ref activeRootTurns) == 0;
                    if (startDrain)
                    {
                        pending.Processing = true;
                    }
                }
                else
                {
                    startDrain = false;
                }
            }

            if (discardedAfterReserve)
            {
                await SettleReservedFailureAsync(pending, CompactionErrors.InterruptedMessage, CompactionErrors.Interrupted).ConfigureAwait(false);
                pending.Dispose();
                throw new ObjectDisposedException(typeof(AgentLoop).FullName);
            }

            pending.Bind(ct);

            if (startDrain)
            {
                _ = Task.Run(() => DrainManualCompactionAsync(pending), CancellationToken.None);
            }

            lock (manualCompactionGate)
            {
                return PendingRequest(pending, existing: false);
            }
        }
        finally
        {
            manualAdmissionGate.Release();
        }
    }

    private static ManualCompactionRequest ExistingDurableRequest(
        CompactionRecord existing,
        string sessionId,
        string requestedId,
        string normalizedDelivery)
    {
        if (!string.Equals(existing.SessionId, sessionId, StringComparison.Ordinal))
        {
            throw new CompactionConflictException(requestedId);
        }

        if (existing.Status == CompactionStatus.Running)
        {
            // A running row without a live pending belongs to another host or a crashed process: a retryable conflict,
            // never a fabricated finished task the caller could mistake for success.
            throw new CompactionConflictException(existing.InputId ?? requestedId);
        }

        return new ManualCompactionRequest(
            existing.InputId ?? requestedId,
            existing.SessionId,
            existing.InputDelivery ?? normalizedDelivery,
            existing.At,
            Existing: true,
            existing.Status,
            existing.Seq,
            Task.FromResult(new ManualCompactionOutcome(existing.Status, null, existing.Error) { ErrorType = existing.ErrorType }));
    }

    private static async Task<bool> DurableRowExistsAsync(
        ISessionStore store,
        string sessionId,
        bool compaction,
        long seq,
        CancellationToken ct)
    {
        if (seq <= 0)
        {
            return false;
        }

        if (compaction)
        {
            var end = seq == long.MaxValue ? long.MaxValue : seq + 1;
            var rows = await store.GetCompactionsAsync(sessionId, seq, end, ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                if (row.Seq == seq)
                {
                    return true;
                }
            }

            return false;
        }

        await foreach (var stored in store.ReadAsync(sessionId, seq, seq, ct).ConfigureAwait(false))
        {
            if (stored.Seq == seq)
            {
                return true;
            }
        }

        return false;
    }

    private static ManualCompactionRequest PendingRequest(PendingManualCompaction pending, bool existing) =>
        new(
            pending.Id,
            pending.SessionId,
            pending.Delivery,
            pending.CreatedAt,
            existing,
            pending.Status,
            pending.Seq,
            pending.Completion.Task);

    private void StartManualCompactionDrainIfNeeded(AgentInstance instance, IAgentEventSink sink)
    {
        _ = instance;
        _ = sink;
        if (compactionDisposed)
        {
            return;
        }

        List<PendingManualCompaction>? ready = null;
        lock (manualCompactionGate)
        {
            if (compactionDisposed || Volatile.Read(ref activeRootTurns) != 0)
            {
                return;
            }

            foreach (var current in manualCompactionsBySession.Values)
            {
                if (current.Processing || current.Instance.Depth != 0)
                {
                    continue;
                }

                current.Processing = true;
                (ready ??= []).Add(current);
            }
        }

        if (ready is null)
        {
            return;
        }

        foreach (var item in ready)
        {
            var launch = item;
            _ = Task.Run(() => DrainManualCompactionAsync(launch), CancellationToken.None);
        }
    }

    private async Task DrainManualCompactionAsync(PendingManualCompaction pending)
    {
        var instance = pending.Instance;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            manualDrainCancellation.Token,
            pending.Cancellation);
        var ct = cancellation.Token;
        try
        {
            await rootExecutionGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await ResolveCacheStateAsync(instance, ct).ConfigureAwait(false);
                var tools = CreateToolSelection(instance);
                await RunOneManualCompactionAsync(instance, tools, pending, pending.Sink, ct).ConfigureAwait(false);
            }
            finally
            {
                rootExecutionGate.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await SettleReservedFailureAsync(pending, CompactionErrors.InterruptedMessage, CompactionErrors.Interrupted).ConfigureAwait(false);
            RemovePending(pending);
            SettlePending(pending, CompactionStatus.Failed, CompactionErrors.InterruptedMessage, result: null, CompactionErrors.Interrupted);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Error("compaction", $"manual compaction drain failed for session {instance.SessionId}", exception);
            await SettleReservedFailureAsync(pending, exception.Message, "compaction.failed").ConfigureAwait(false);
            RemovePending(pending);
            SettlePending(pending, CompactionStatus.Failed, exception.Message, result: null, "compaction.failed");
        }
    }

    private async Task ProcessManualCompactionsAsync(
        AgentInstance instance,
        ToolSelection tools,
        string delivery,
        CancellationToken ct)
    {
        while (true)
        {
            PendingManualCompaction pending;
            lock (manualCompactionGate)
            {
                if (!manualCompactionsBySession.TryGetValue(instance.SessionId, out var current)
                    || current.Processing
                    || !string.Equals(current.Delivery, delivery, StringComparison.Ordinal))
                {
                    return;
                }

                current.Processing = true;
                pending = current;
            }

            // The request's own sink owns its compaction events in every case: the turn sink is for the turn's own
            // events, and fanning out to both duplicated manual-compaction events in the app's UI funnel.
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, pending.Cancellation);
            try
            {
                await RunOneManualCompactionAsync(instance, tools, pending, pending.Sink, cancellation.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (pending.Canceled && !ct.IsCancellationRequested)
            {
                // The request was cancelled while the turn continues: RunOneManualCompactionAsync settled it as
                // interrupted, and the turn proceeds to its next model step.
            }
        }
    }

    private void RemovePending(PendingManualCompaction pending)
    {
        lock (manualCompactionGate)
        {
            if (manualCompactionsBySession.TryGetValue(pending.SessionId, out var current)
                && ReferenceEquals(current, pending))
            {
                manualCompactionsBySession.Remove(pending.SessionId);
            }

            if (manualCompactionsById.TryGetValue(pending.Id, out var byId)
                && ReferenceEquals(byId, pending))
            {
                manualCompactionsById.Remove(pending.Id);
            }
        }
    }

    private async Task SettleReservedFailureAsync(PendingManualCompaction pending, string error, string? errorType)
    {
        long? current;
        lock (manualCompactionGate)
        {
            current = pending.Seq;
        }

        if (current is not { } seq || pending.RowSettled || services.Store is not { } store)
        {
            return;
        }

        try
        {
            await store.UpdateCompactionAsync(
                    new CompactionRecord(
                        pending.SessionId,
                        seq,
                        CompactionStatus.Failed,
                        CompactionReason.Manual,
                        string.Empty,
                        Error: error,
                        At: pending.CreatedAt)
                    {
                        ErrorType = errorType,
                        InputId = pending.Id,
                        InputDelivery = pending.Delivery,
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
            pending.RowSettled = true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Error("compaction", $"failed to settle reserved manual compaction row {seq} of session {pending.SessionId}", exception);
        }
    }

    private async Task RunOneManualCompactionAsync(
        AgentInstance instance,
        ToolSelection tools,
        PendingManualCompaction pending,
        IAgentEventSink sink,
        CancellationToken ct)
    {
        CompactionResult? result = null;
        string? error = null;
        string? errorType = null;
        var status = CompactionStatus.Completed;
        try
        {
            // A request cancelled while it awaited a turn boundary or the root gate must not emit Started or call the
            // provider: it settles interrupted at once.
            ct.ThrowIfCancellationRequested();
            if (services.Store is not null)
            {
                await EnsureCompactionStateAsync(instance, ct).ConfigureAwait(false);
            }

            result = await CompactCoreAsync(
                    instance,
                    tools,
                    sink,
                    CompactionTrigger.Manual,
                    null,
                    null,
                    ct,
                    pending)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status = CompactionStatus.Failed;
            error = CompactionErrors.InterruptedMessage;
            errorType = CompactionErrors.Interrupted;
            throw;
        }
        catch (CompactionFailedException exception)
        {
            status = CompactionStatus.Failed;
            error = exception.Message;
            errorType = exception.ErrorType ?? "compaction.failed";
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            status = CompactionStatus.Failed;
            error = exception.Message;
            errorType = "compaction.failed";
        }
        finally
        {
            if (status == CompactionStatus.Failed)
            {
                await SettleReservedFailureAsync(pending, error ?? "Compaction failed", errorType).ConfigureAwait(false);
            }

            RemovePending(pending);
            SettlePending(pending, status, error, result, errorType);
        }
    }
}
