using System.Text.Json.Nodes;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Core.Providers;

namespace Forge.Core.Agents;

public sealed partial class AgentLoop
{
    private async Task PrecomputeAfterTurnAsync(
        AgentInstance instance,
        ToolSelection tools,
        long startedMs,
        string? ttl)
    {
        if (services.Store is null)
        {
            return;
        }

        var policy = CurrentCompaction;
        if (!policy.Auto || !policy.Background || IsNativeCompaction(instance.Definition.Model))
        {
            return;
        }

        IReadOnlyList<CompactionEntry> entries;
        if (instance.CompactionState is { } state)
        {
            entries = state.Snapshot();
        }
        else
        {
            try
            {
                state = await EnsureCompactionStateAsync(instance, CancellationToken.None).ConfigureAwait(false);
                entries = state.Snapshot();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("compaction", $"precompute context load failed for session {instance.SessionId}: {exception.Message}");
                return;
            }
        }

        try
        {
            await PrecomputeAsync(instance, tools, entries, null, new IdlePreparation(startedMs, ttl), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("compaction", $"precompute failed after the turn for session {instance.SessionId}: {exception.Message}");
        }
    }

    private async Task PrecomputeAsync(
        AgentInstance instance,
        ToolSelection tools,
        IReadOnlyList<CompactionEntry> entries,
        CompactionEstimate? givenEstimate,
        IdlePreparation? idle,
        CancellationToken ct)
    {
        var policy = CurrentCompaction;
        if (services.Store is null || !policy.Background || !policy.Auto || IsNativeCompaction(instance.Definition.Model))
        {
            return;
        }

        var estimate = givenEstimate ?? EstimatePrompt(instance, tools, entries);
        var ceiling = policy.Ceiling(instance.Definition.Model);
        var firstIndex = FirstMeasuredAssistantIndex(entries, instance.Definition.Model);
        var currentPrefix = instance.Prompt.StablePrefix;
        var cycleStart = firstIndex >= 0
            ? Math.Max(0, CompactionTokens.PromptTokens(entries[firstIndex].Usage!.Value) - entries[firstIndex].InjectedTokens
                          + PrefixDelta(entries[firstIndex], currentPrefix)
                          + ToolDelta(entries[firstIndex], tools))
            : 0;
        var window = idle is { } preparation
            ? await ComputeIdleWindowAsync(instance, entries, policy, preparation, ct).ConfigureAwait(false)
            : null;
        var lead = Math.Min(PrecomputeLead, (ceiling - cycleStart) / 2);
        if (estimate.Total >= ceiling - lead)
        {
            StartSummary(instance, tools, entries, policy, window, idle: false);
            return;
        }

        if (window is not null)
        {
            ScheduleIdleSummary(instance, tools, window, policy);
        }
    }

    private static long? CachedLifetimeMs(AgentInstance instance, CompactionPolicy policy)
    {
        var ttl = policy.CacheTtlFor(instance.Definition.Model);
        return ttl is null ? null : CompactionPolicy.CacheLifetimeMs(ttl);
    }

    private bool CanUseIdleCompaction(AgentInstance instance, CompactionPolicy policy) =>
        policy.IdleCompaction
        && policy.Auto
        && policy.Background
        && !IsNativeCompaction(instance.Definition.Model)
        && instance.Depth == 0
        && HasOutstandingBackground?.Invoke(instance.SessionId) != true;

    private bool IsNativeCompaction(ModelSettings model) =>
        services.Options.NativeCompaction?.Invoke(model) == true;

    internal Func<string, bool>? HasOutstandingBackground { get; set; }

    internal Func<string, CancellationToken, Task<string?>>? CompactionMetadata { get; set; }

    /// <summary>The background summary task currently held for a session, or null; lets callers await a scheduled idle summary.</summary>
    internal Task? BackgroundSummaryTask(string sessionId)
    {
        lock (compactionGate)
        {
            return heldCompactions.TryGetValue(sessionId, out var held) ? held.Task : null;
        }
    }

    /// <summary>The idle timer task currently awaiting its point for a session, or null; lets callers await its decision.</summary>
    internal Task? IdleTimerTask(string sessionId)
    {
        lock (compactionGate)
        {
            return idleCompactionTimers.TryGetValue(sessionId, out var timer) ? timer.Completion.Task : null;
        }
    }

    private async Task<IdleCompactionWindow?> ComputeIdleWindowAsync(
        AgentInstance instance,
        IReadOnlyList<CompactionEntry> entries,
        CompactionPolicy policy,
        IdlePreparation idle,
        CancellationToken ct)
    {
        if (!CanUseIdleCompaction(instance, policy) || services.Store is null)
        {
            return null;
        }

        var anchorKey = ModelVariantKey(instance.Definition.Model);
        var anchorIndex = IdleAnchorIndex(entries, instance.Definition.Model);
        if (anchorIndex < 0)
        {
            return null;
        }

        var session = await services.Store.GetSessionAsync(instance.SessionId, ct).ConfigureAwait(false);
        if (session is null || session.Status != SessionStatus.Active)
        {
            return null;
        }

        var anchor = entries[anchorIndex];
        var configuredTtl = idle.CacheTtl ?? policy.CacheTtlFor(instance.Definition.Model);
        var ttlMs = CompactionPolicy.CacheLifetimeMs(configuredTtl ?? "1h");
        if (ttlMs < IdleMinTtlMs)
        {
            return null;
        }

        var now = policy.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        var start = configuredTtl is not null ? idle.StartedMs : now;
        return new IdleCompactionWindow(
            anchor.Seq,
            (long)(start + ttlMs * 0.9),
            start + ttlMs,
            anchorKey,
            session.WorkspacePath,
            session.WorktreePath,
            session.ProjectId);
    }

    private static bool SameLocation(SessionInfo session, IdleCompactionWindow window) =>
        string.Equals(session.WorkspacePath, window.WorkspacePath, StringComparison.Ordinal)
        && string.Equals(session.WorktreePath, window.WorktreePath, StringComparison.Ordinal)
        && string.Equals(session.ProjectId, window.ProjectId, StringComparison.Ordinal);

    private static int IdleAnchorIndex(IReadOnlyList<CompactionEntry> entries, ModelSettings model)
    {
        for (var index = entries.Count - 1; index >= 0; index--)
        {
            var entry = entries[index];
            if (entry.Message?.Role != MessageRole.Assistant)
            {
                continue;
            }

            return entry.Usage is { } usage
                   && CompactionTokens.PromptTokens(usage) >= IdleAnchorMinTokens
                   && ModelVariantMatches(entry.ModelKey, model)
                ? index
                : -1;
        }

        return -1;
    }

    private void ScheduleIdleSummary(
        AgentInstance instance,
        ToolSelection tools,
        IdleCompactionWindow window,
        CompactionPolicy policy)
    {
        var sessionId = instance.SessionId;
        var cancellation = new CancellationTokenSource();
        var timer = new IdleTimerState(cancellation);
        CancellationTokenSource? previous = null;
        lock (compactionGate)
        {
            if (compactionDisposed)
            {
                cancellation.Dispose();
                return;
            }

            if (idleCompactionTimers.Remove(sessionId, out var previousTimer))
            {
                previous = previousTimer.Cancellation;
            }

            idleCompactionTimers[sessionId] = timer;
        }

        if (previous is not null)
        {
            CancelTimer(previous);
        }

        var anchorKey = window.AnchorKey;
        var delay = Math.Max(0, window.StartMs - policy.Clock.GetUtcNow().ToUnixTimeMilliseconds());
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(delay), policy.Clock, cancellation.Token).ConfigureAwait(false);
                var currentPolicy = CurrentCompaction;
                if (services.Store is not { } store
                    || !ModelVariantMatches(anchorKey, instance.Definition.Model)
                    || !CanUseIdleCompaction(instance, currentPolicy))
                {
                    return;
                }

                var session = await store.GetSessionAsync(sessionId, cancellation.Token).ConfigureAwait(false);
                if (session is null || session.Status != SessionStatus.Active || !SameLocation(session, window))
                {
                    return;
                }

                var entries = await SessionHistory.LoadEntriesAsync(
                        store,
                        sessionId,
                        instance.Definition.Model,
                        cancellation.Token,
                        CredentialIdFor(instance.Definition.Model))
                    .ConfigureAwait(false);
                var anchor = IdleAnchorIndex(entries, instance.Definition.Model);
                if (anchor < 0 || entries[anchor].Seq != window.AnchorSeq)
                {
                    return;
                }

                StartSummary(instance, tools, entries, currentPolicy, window, idle: true);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("compaction", $"idle summary failed for session {sessionId}: {exception.Message}");
            }
            finally
            {
                lock (compactionGate)
                {
                    if (idleCompactionTimers.TryGetValue(sessionId, out var current) && ReferenceEquals(current, timer))
                    {
                        idleCompactionTimers.Remove(sessionId);
                    }
                }

                cancellation.Dispose();
                timer.Completion.TrySetResult();
            }
        }, CancellationToken.None);
    }

    private void StartSummary(
        AgentInstance instance,
        ToolSelection tools,
        IReadOnlyList<CompactionEntry> entries,
        CompactionPolicy policy,
        IdleCompactionWindow? window,
        bool idle)
    {
        var anchorIndex = LastMeasuredAssistantIndex(entries, instance.Definition.Model);
        if (anchorIndex <= 0)
        {
            return;
        }

        var anchor = entries[anchorIndex];
        if (anchor.Message?.Role != MessageRole.Assistant || anchor.Usage is null)
        {
            return;
        }

        var sessionId = instance.SessionId;
        HeldCompaction? replaced = null;
        string? replaceReason = null;
        lock (compactionGate)
        {
            if (compactionDisposed)
            {
                return;
            }

            heldCompactions.TryGetValue(sessionId, out var existing);
            var failed = existing is not null && IsFailed(existing.Task);
            var failures = (existing?.Failures ?? 0) + (failed ? 1 : 0);
            if (existing is not null)
            {
                var index = HeldIndex(existing, entries);
                if (index >= 0 && !failed && TailTokens(entries, index) <= existing.TailLimit)
                {
                    if (window is not null)
                    {
                        existing.Idle = window;
                    }

                    return;
                }

                if (index >= 0 && (existing.KeepSeq == anchor.Seq || failures >= PrecomputeMaxFailures))
                {
                    return;
                }

                replaceReason = index < 0 ? "history changed" : failed ? "failed" : "fell behind";
                replaced = existing;
                heldCompactions.Remove(sessionId);
            }

            // After a model switch nothing is cached for the new model yet; wait until its own first response is recorded.
            var nowMs = policy.Clock.GetUtcNow().ToUnixTimeMilliseconds();
            var cacheTtlMs = CachedLifetimeMs(instance, policy) ?? CompactionPolicy.CacheLifetimeDefaultMs;
            var expires = window?.ExpiresMs ?? anchor.At.ToUnixTimeMilliseconds() + cacheTtlMs;
            if (ModelVariantMatches(anchor.ModelKey, instance.Definition.Model)
                && nowMs <= expires - CacheMarginMs)
            {
                var summaryModel = SelectCompactionModel(instance.Definition.Model, policy);
                var cap = CapFor(summaryModel, policy);
                var prefix = entries.Take(anchorIndex).ToList();
                var cancellation = new CancellationTokenSource();
                var payloadTask = Task.Run(
                    () => SummarizeAsync(
                        instance,
                        tools,
                        policy,
                        summaryModel,
                        prefix,
                        cap,
                        policy.KeepTokens,
                        CompactionTrigger.Auto,
                        background: true,
                        idle,
                        sink: null,
                        new CompactionSpend(instance),
                        cancellation.Token),
                    CancellationToken.None);
                _ = payloadTask.ContinueWith(
                    task => ForgeLog.Warn(
                        "compaction",
                        $"background summary failed for session {sessionId}: {task.Exception?.GetBaseException().Message}"),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                heldCompactions[sessionId] = new HeldCompaction
                {
                    SessionId = sessionId,
                    FirstSeq = entries.Count > 0 ? entries[0].Seq : null,
                    KeepSeq = anchor.Seq,
                    TailLimit = (int)Math.Floor(cap * PrecomputedTailShare),
                    Failures = failures,
                    Task = payloadTask,
                    Cancellation = cancellation,
                    Idle = window,
                };
            }
        }

        if (replaced is not null)
        {
            ReleaseHeld(replaced, cancel: true);
            ForgeLog.Info(
                "compaction",
                $"background summary replaced session={sessionId} keepSeq={replaced.KeepSeq} reason={replaceReason}");
        }
    }
    private static bool IsFailed(Task task) => task.IsCompleted && !task.IsCompletedSuccessfully;

    private static int HeldIndex(HeldCompaction held, IReadOnlyList<CompactionEntry> entries)
    {
        if (held.FirstSeq != (entries.Count > 0 ? entries[0].Seq : null))
        {
            return -1;
        }

        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index].Seq == held.KeepSeq)
            {
                return index;
            }
        }

        return -1;
    }

    private static int TailTokens(IReadOnlyList<CompactionEntry> entries, int index) =>
        SessionRecentText.TailTokens(entries, index);

    /// <summary>If a held idle summary has reached its expiry and still describes this conversation, swap it in.</summary>
    private async Task<bool> TryResumeIdleCompactionAsync(
        AgentInstance instance,
        ToolSelection tools,
        IAgentEventSink sink,
        CancellationToken ct)
    {
        var sessionId = instance.SessionId;
        CancelIdleTimer(sessionId);
        var policy = CurrentCompaction;
        if (!CanUseIdleCompaction(instance, policy) || services.Store is null)
        {
            return false;
        }

        HeldCompaction? held;
        IdleCompactionWindow? idle;
        lock (compactionGate)
        {
            heldCompactions.TryGetValue(sessionId, out held);
            idle = held?.Idle;
        }

        if (held is not { } candidate || idle is not { } window)
        {
            return false;
        }

        var nowMs = policy.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (nowMs < window.ExpiresMs || !candidate.Task.IsCompletedSuccessfully)
        {
            return false;
        }

        if (!ModelVariantMatches(window.AnchorKey, instance.Definition.Model))
        {
            return false;
        }

        var session = await services.Store.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        if (session is null || session.Status != SessionStatus.Active || !SameLocation(session, window))
        {
            return false;
        }

        var state = await EnsureCompactionStateAsync(instance, ct).ConfigureAwait(false);
        var entries = state.Snapshot();
        if (IdleAnchorIndex(entries, instance.Definition.Model) is var anchorIndex
            && (anchorIndex < 0 || entries[anchorIndex].Seq != window.AnchorSeq))
        {
            return false;
        }

        var summaryModel = SelectCompactionModel(instance.Definition.Model, policy);
        var cap = CapFor(summaryModel, policy);
        lock (compactionGate)
        {
            if (!heldCompactions.TryGetValue(sessionId, out var still) || !ReferenceEquals(still, candidate))
            {
                return false;
            }

            heldCompactions.Remove(sessionId);
        }

        var heldPayload = await TryUsePrecomputedAsync(instance, entries, candidate, cap, ct).ConfigureAwait(false);
        if (heldPayload is null)
        {
            return false;
        }

        var record = await AppendRunningCompactionAsync(instance, CompactionReason.Auto, policy, ct).ConfigureAwait(false);
        var authoritative = state.Snapshot().Where(entry => entry.Seq < record.Seq).ToArray();
        var spend = new CompactionSpend(instance);
        spend.Include(heldPayload.Usage);
        sink.Emit(new AgentCompactionStarted(instance.Id, CompactionReason.Auto));
        CompactionPayload payload;
        if (SameEntries(entries, authoritative))
        {
            payload = heldPayload;
        }
        else
        {
            // Newer context arrived between the held-summary check and the boundary sequence: summarize the current snapshot.
            payload = await SummarizeAsync(
                instance,
                tools,
                policy,
                summaryModel,
                authoritative,
                cap,
                policy.KeepTokens,
                CompactionTrigger.Auto,
                background: false,
                idle: false,
                sink,
                spend,
                ct).ConfigureAwait(false);
        }

        var before = EstimatePrompt(instance, tools, authoritative).Total;
        await CompleteCompactionAsync(
            instance,
            tools,
            sink,
            record.Seq,
            record.At,
            CompactionReason.Auto,
            summaryModel,
            payload,
            authoritative,
            before).ConfigureAwait(false);
        return true;
    }

    private static bool SameEntries(IReadOnlyList<CompactionEntry> left, IReadOnlyList<CompactionEntry> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            if (!ReferenceEquals(left[index], right[index]))
            {
                return false;
            }
        }

        return true;
    }
    private void CancelIdleTimer(string sessionId)
    {
        IdleTimerState? timer;
        lock (compactionGate)
        {
            idleCompactionTimers.Remove(sessionId, out timer);
        }

        // The timer task owns disposing its source: it may still be inside Task.Delay or a store read that registered on
        // the token, so disposing here would turn a cancellation into ObjectDisposedException.
        if (timer is not null)
        {
            CancelTimer(timer.Cancellation);
        }
    }
}
