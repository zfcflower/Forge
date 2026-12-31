using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Logging;

namespace Forge.App.Backend;

internal sealed partial class ForgeBackendService
{
    private int _turnMetricsAvailability;
    private readonly Lock _subAgentMetricStateLock = new();
    private readonly Dictionary<string, SubAgentMetricState> _subAgentMetricStates = new(StringComparer.Ordinal);
    private readonly Lock _turnMetricWriteLock = new();
    private Task _turnMetricWriteTail = Task.CompletedTask;

    private long _subAgentMetricFinishSeq;

    private sealed class SubAgentMetricState
    {
        public required string ParentSessionId { get; set; }
        public required string ChildSessionId { get; set; }
        public long FinishedOrder { get; set; }
        public string? ProviderId { get; set; }
        public string? Model { get; set; }
        public ThinkingEffort? Effort { get; set; }
        public TokenUsage CumulativeUsage { get; set; } = TokenUsage.Empty;
        public TimeSpan CumulativeStream { get; set; }
        public TokenUsage ReportedThisRun { get; set; } = TokenUsage.Empty;
        public DateTimeOffset StartedAt { get; set; }
        public bool CompletedThisRun { get; set; }
        public ForgeTurnStepTracker? Tracker { get; set; }
    }

    private async ValueTask<bool> HasTurnMetricsAsync()
    {
        var known = Volatile.Read(ref _turnMetricsAvailability);
        if (known != 0)
        {
            return known == 2;
        }

        var exists = await _turnMetrics.ExistsAsync(CancellationToken.None).ConfigureAwait(false);
        Volatile.Write(ref _turnMetricsAvailability, exists ? 2 : 1);
        return exists;
    }

    /// <summary>
    /// Feeds one child turn into the same metrics table the root uses. A sub-agent is an ordinary session with its
    /// own rows, so replaying its transcript reads elapsed, rate, status and model from the same divider fallback.
    /// </summary>
    private void ObserveSubAgentEvent(string parentSessionId, AgentEvent ev)
    {
        switch (ev)
        {
            case AgentSubAgentStarted started:
                ObserveSubAgentStarted(parentSessionId, started);
                return;
            case AgentTurnCompleted completed when completed.AgentId != "root":
                ObserveSubAgentCompleted(completed);
                return;
            case AgentSubAgentFinished finished:
                ObserveSubAgentFinished(finished);
                return;
        }

        if (string.IsNullOrEmpty(ev.AgentId) || string.Equals(ev.AgentId, "root", StringComparison.Ordinal))
        {
            return;
        }

        lock (_subAgentMetricStateLock)
        {
            if (_subAgentMetricStates.TryGetValue(ev.AgentId, out var state))
            {
                state.Tracker?.Observe(ev);
            }
        }
    }

    private void ObserveSubAgentStarted(string parentSessionId, AgentSubAgentStarted started)
    {
        if (string.IsNullOrEmpty(started.ChildId) || string.IsNullOrEmpty(started.ChildSessionId))
        {
            return;
        }

        lock (_subAgentMetricStateLock)
        {
            if (!_subAgentMetricStates.TryGetValue(started.ChildId, out var state) ||
                !string.Equals(state.ChildSessionId, started.ChildSessionId, StringComparison.Ordinal))
            {
                state = new SubAgentMetricState
                {
                    ParentSessionId = parentSessionId,
                    ChildSessionId = started.ChildSessionId,
                };
                _subAgentMetricStates[started.ChildId] = state;
            }
            else if (!string.IsNullOrEmpty(parentSessionId))
            {
                state.ParentSessionId = parentSessionId;
            }

            state.ProviderId = string.IsNullOrWhiteSpace(started.ProviderId) ? state.ProviderId : started.ProviderId;
            state.Model = string.IsNullOrWhiteSpace(started.Model) ? state.Model : started.Model;
            state.Effort = started.Thinking ?? state.Effort;
            state.StartedAt = started.At == default ? DateTimeOffset.UtcNow : started.At;
            state.ReportedThisRun = TokenUsage.Empty;
            state.CompletedThisRun = false;
            state.Tracker = new ForgeTurnStepTracker(state.StartedAt);
        }
    }

    private void ObserveSubAgentCompleted(AgentTurnCompleted completed)
    {
        if (string.IsNullOrEmpty(completed.AgentId))
        {
            return;
        }

        lock (_subAgentMetricStateLock)
        {
            if (!_subAgentMetricStates.TryGetValue(completed.AgentId, out var state))
            {
                return;
            }

            // AgentTurnCompleted carries the instance's cumulative counters. A rebuilt instance restarts them at zero,
            // which must not be read as "nothing was spent this run".
            var startUsage = TotalTokens(completed.Usage) < TotalTokens(state.CumulativeUsage)
                ? TokenUsage.Empty
                : state.CumulativeUsage;
            var startStream = completed.StreamElapsed < state.CumulativeStream
                ? TimeSpan.Zero
                : state.CumulativeStream;
            state.CumulativeUsage = completed.Usage;
            state.CumulativeStream = completed.StreamElapsed;
            state.ReportedThisRun = AddUsage(state.ReportedThisRun, SubtractUsage(completed.Usage, startUsage));
            state.CompletedThisRun = true;

            var startedAt = completed.StartedAt != default ? completed.StartedAt : state.StartedAt;
            var endedAt = completed.EndedAt != default ? completed.EndedAt : DateTimeOffset.UtcNow;
            if (endedAt < startedAt)
            {
                startedAt = endedAt;
            }

            var tracker = state.Tracker ?? new ForgeTurnStepTracker(state.StartedAt);
            var summary = tracker.Finish(endedAt, startedAt);
            state.Tracker = new ForgeTurnStepTracker(endedAt);

            var status = completed.Stop == StopReason.MaxTokens ? TurnMetricStatus.Limit : TurnMetricStatus.Completed;
            var sessionId = state.ChildSessionId;
            var provider = state.ProviderId;
            var model = state.Model;
            var effort = state.Effort;
            var start = startUsage;
            var startElapsed = startStream;
            var endUsage = completed.Usage;
            var endElapsed = completed.StreamElapsed;
            var lastSeq = completed.LastSeq > 0 ? completed.LastSeq : (long?)null;
            var toolCalls = summary.ToolCalls;
            var stepsJson = summary.StepsJson;
            var spillCount = summary.SpillCount;
            var spillBytes = summary.SpillBytes;
            EnqueueSubAgentTurnMetric(() => RecordTurnMetricAsync(
                sessionId,
                0,
                provider,
                model,
                effort,
                start,
                startElapsed,
                endUsage,
                endElapsed,
                status,
                error: null,
                startedAt,
                endedAt,
                lastSeq,
                toolCalls,
                stepsJson,
                spillCount,
                spillBytes));
        }
    }

    private void ObserveSubAgentFinished(AgentSubAgentFinished finished)
    {
        if (string.IsNullOrEmpty(finished.AgentId))
        {
            return;
        }

        lock (_subAgentMetricStateLock)
        {
            if (!_subAgentMetricStates.TryGetValue(finished.AgentId, out var state) || state.Tracker is not { } tracker)
            {
                return;
            }

            if (finished.Status == SubAgentStatus.Completed && state.CompletedThisRun)
            {
                state.CompletedThisRun = false;
                state.ReportedThisRun = TokenUsage.Empty;
                state.Tracker = null;
                state.FinishedOrder = ++_subAgentMetricFinishSeq;
                TrimFinishedSubAgentMetricStatesLocked();
                return;
            }

            var status = finished.Status == SubAgentStatus.Stopped
                ? TurnMetricStatus.Stopped
                : finished.Status == SubAgentStatus.Failed
                    ? TurnMetricStatus.Failed
                    : TurnMetricStatus.Completed;
            var endedAt = finished.At == default ? DateTimeOffset.UtcNow : finished.At;
            var startedAt = finished.Elapsed > TimeSpan.Zero
                ? endedAt - finished.Elapsed
                : state.StartedAt;
            if (startedAt > endedAt)
            {
                startedAt = endedAt;
            }

            var summary = tracker.Finish(endedAt, startedAt);
            state.Tracker = null;
            state.FinishedOrder = ++_subAgentMetricFinishSeq;
            state.CompletedThisRun = false;

            var sessionId = state.ChildSessionId;
            var provider = state.ProviderId;
            var model = state.Model;
            var effort = state.Effort;
            var lastSeq = finished.LastSeq > 0 ? finished.LastSeq : (long?)null;
            var toolCalls = summary.ToolCalls;
            var stepsJson = summary.StepsJson;
            var spillCount = summary.SpillCount;
            var spillBytes = summary.SpillBytes;

            if (finished.Status == SubAgentStatus.Completed)
            {
                // A completion event that never reached the observer (an event seam added later): still record what
                // the run spent rather than losing the child's only metrics row.
                state.CumulativeUsage = AddUsage(state.CumulativeUsage, finished.Usage);
                state.ReportedThisRun = TokenUsage.Empty;
                TrimFinishedSubAgentMetricStatesLocked();
                EnqueueSubAgentTurnMetric(() => RecordTurnMetricAsync(
                    sessionId,
                    0,
                    provider,
                    model,
                    effort,
                    TokenUsage.Empty,
                    TimeSpan.Zero,
                    finished.Usage,
                    TimeSpan.Zero,
                    status,
                    error: null,
                    startedAt,
                    endedAt,
                    lastSeq,
                    toolCalls,
                    stepsJson,
                    spillCount,
                    spillBytes));
                return;
            }

            // AgentSubAgentFinished carries this run's whole usage, including turns already billed by completed turn
            // rows. Only the remainder not yet recorded belongs to the failed/stopped row.
            var unreported = SubtractUsage(finished.Usage, state.ReportedThisRun);
            state.CumulativeUsage = AddUsage(state.CumulativeUsage, unreported);
            state.ReportedThisRun = TokenUsage.Empty;
            TrimFinishedSubAgentMetricStatesLocked();
            EnqueueSubAgentTurnMetric(() => RecordTurnMetricAsync(
                sessionId,
                0,
                provider,
                model,
                effort,
                TokenUsage.Empty,
                TimeSpan.Zero,
                unreported,
                TimeSpan.Zero,
                status,
                finished.Error,
                startedAt,
                endedAt,
                lastSeq,
                toolCalls,
                stepsJson,
                spillCount,
                spillBytes));
        }
    }

    private bool IsSubAgentPooled(string parentSessionId, string agentId)
    {
        if (string.IsNullOrEmpty(parentSessionId))
        {
            return false;
        }

        var hosts = HostsForSession(parentSessionId);
        for (var i = 0; i < hosts.Length; i++)
        {
            if (hosts[i].IsSubAgentResumable(agentId))
            {
                return true;
            }
        }

        return false;
    }

    private void TrimFinishedSubAgentMetricStatesLocked()
    {
        if (_subAgentMetricStates.Count <= 64)
        {
            return;
        }

        List<(string AgentId, long FinishedOrder)>? evictable = null;
        foreach (var pair in _subAgentMetricStates)
        {
            if (pair.Value.Tracker is null && !IsSubAgentPooled(pair.Value.ParentSessionId, pair.Key))
            {
                (evictable ??= []).Add((pair.Key, pair.Value.FinishedOrder));
            }
        }

        if (evictable is null)
        {
            return;
        }

        evictable.Sort(static (a, b) => a.FinishedOrder.CompareTo(b.FinishedOrder));
        var toRemove = Math.Min(_subAgentMetricStates.Count - 64, evictable.Count);
        for (var i = 0; i < toRemove; i++)
        {
            _subAgentMetricStates.Remove(evictable[i].AgentId);
        }
    }

    private void PruneSubAgentMetricStates(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        lock (_subAgentMetricStateLock)
        {
            List<string>? remove = null;
            foreach (var pair in _subAgentMetricStates)
            {
                if (string.Equals(pair.Value.ParentSessionId, sessionId, StringComparison.Ordinal)
                    || string.Equals(pair.Value.ChildSessionId, sessionId, StringComparison.Ordinal))
                {
                    (remove ??= []).Add(pair.Key);
                }
            }

            if (remove is not null)
            {
                for (var i = 0; i < remove.Count; i++)
                {
                    _subAgentMetricStates.Remove(remove[i]);
                }
            }
        }
    }

    private void EnqueueSubAgentTurnMetric(Func<Task> write)
    {
        lock (_turnMetricWriteLock)
        {
            var previous = _turnMetricWriteTail;
            _turnMetricWriteTail = RunTurnMetricWriteAfterAsync(previous, write);
        }
    }

    private static async Task RunTurnMetricWriteAfterAsync(Task previous, Func<Task> write)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ForgeLog.Warn("turn-metrics", $"previous turn metrics write failed: {ex.Message}", ex);
        }

        await write().ConfigureAwait(false);
    }

    private async Task DrainTurnMetricWritesAsync()
    {
        while (true)
        {
            Task tail;
            lock (_turnMetricWriteLock)
            {
                tail = _turnMetricWriteTail;
            }

            await tail.ConfigureAwait(false);
            lock (_turnMetricWriteLock)
            {
                if (ReferenceEquals(tail, _turnMetricWriteTail))
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Synchronous teardown cannot await queued child rows on the app thread. When writes are still in flight the
    /// store is disposed by their completion instead (the async teardown path awaits them explicitly).
    /// </summary>
    private void DisposeTurnMetrics()
    {
        Task tail;
        lock (_turnMetricWriteLock)
        {
            tail = _turnMetricWriteTail;
        }

        if (tail.IsCompleted)
        {
            _turnMetrics.Dispose();
            return;
        }

        _ = DisposeTurnMetricsAfterWritesAsync();
    }

    private async Task DisposeTurnMetricsAfterWritesAsync()
    {
        try
        {
            await DrainTurnMetricWritesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ForgeLog.Warn("turn-metrics", $"draining turn metrics before teardown failed: {ex.Message}", ex);
        }

        _turnMetrics.Dispose();
    }

    private Task RecordCompletedRootTurnMetricAsync(
        SessionInfo session,
        int checkpointTurn,
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        TokenUsage startUsage,
        TimeSpan startStreamElapsed,
        long startSeq,
        AgentInstance root,
        AgentTurnCompleted completed,
        DateTimeOffset endedAt,
        ForgeTurnStepSummary steps) =>
        RecordTurnMetricAsync(
            session.Id,
            checkpointTurn,
            model.ProviderId,
            model.ModelId,
            effort,
            startUsage,
            startStreamElapsed,
            completed.Usage,
            completed.StreamElapsed,
            completed.Stop == StopReason.MaxTokens ? TurnMetricStatus.Limit : TurnMetricStatus.Completed,
            error: null,
            completed.StartedAt != default ? completed.StartedAt : DateTimeOffset.UtcNow,
            endedAt,
            completed.LastSeq > 0 ? completed.LastSeq : root.LastPersistedSeq > startSeq ? root.LastPersistedSeq : (long?)null,
            steps.ToolCalls,
            steps.StepsJson,
            steps.SpillCount,
            steps.SpillBytes);

    private Task RecordIncompleteRootTurnMetricAsync(
        SessionInfo session,
        int checkpointTurn,
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        TokenUsage startUsage,
        TimeSpan startStreamElapsed,
        long startSeq,
        AgentInstance root,
        DateTimeOffset startedAt,
        TurnMetricStatus status,
        string? error,
        DateTimeOffset endedAt,
        ForgeTurnStepSummary steps)
    {
        var (endUsage, endStream) = root.ReadCounters();
        return RecordTurnMetricAsync(
            session.Id,
            checkpointTurn,
            model.ProviderId,
            model.ModelId,
            effort,
            startUsage,
            startStreamElapsed,
            endUsage,
            endStream,
            status,
            error,
            startedAt,
            endedAt,
            root.LastPersistedSeq > startSeq ? root.LastPersistedSeq : (long?)null,
            steps.ToolCalls,
            steps.StepsJson,
            steps.SpillCount,
            steps.SpillBytes);
    }

    private async Task RecordTurnMetricAsync(
        string sessionId,
        int checkpointTurn,
        string? providerId,
        string? modelId,
        ThinkingEffort? effort,
        TokenUsage startUsage,
        TimeSpan startStreamElapsed,
        TokenUsage endUsage,
        TimeSpan endStreamElapsed,
        TurnMetricStatus status,
        string? error,
        DateTimeOffset startedAt,
        DateTimeOffset endedAt,
        long? lastSeq,
        int? toolCalls,
        string? stepsJson,
        int spillCount,
        long spillBytes)
    {
        var turn = checkpointTurn;
        try
        {
            if (!await HasTurnMetricsAsync().ConfigureAwait(false))
            {
                return;
            }

            var input = Math.Max(0, endUsage.InputTokens - startUsage.InputTokens);
            var output = Math.Max(0, endUsage.OutputTokens - startUsage.OutputTokens);
            var cacheRead = Math.Max(0, endUsage.CacheReadTokens - startUsage.CacheReadTokens);
            var cacheWrite = Math.Max(0, endUsage.CacheWriteTokens - startUsage.CacheWriteTokens);
            var cacheWrite1h = Math.Max(0, endUsage.CacheWrite1hTokens - startUsage.CacheWrite1hTokens);
            var hasTokens = input > 0 || output > 0 || cacheRead > 0 || cacheWrite > 0 || cacheWrite1h > 0;

            if (turn <= 0)
            {
                turn = await _turnMetrics.MaxTurnAsync(sessionId, CancellationToken.None).ConfigureAwait(false) + 1;
            }

            if (endedAt < startedAt)
            {
                endedAt = startedAt;
            }

            var streamElapsed = endStreamElapsed > startStreamElapsed
                ? endStreamElapsed - startStreamElapsed
                : TimeSpan.Zero;
            var metric = new TurnMetric(
                sessionId,
                turn,
                startedAt.ToUniversalTime(),
                endedAt.ToUniversalTime(),
                status,
                string.IsNullOrWhiteSpace(providerId) ? null : providerId,
                string.IsNullOrWhiteSpace(modelId) ? null : modelId,
                error,
                hasTokens ? input : null,
                hasTokens ? output : null,
                hasTokens ? cacheRead : null,
                hasTokens ? cacheWrite : null,
                hasTokens ? cacheWrite1h : null,
                toolCalls,
                streamElapsed,
                effort,
                lastSeq,
                stepsJson,
                spillCount,
                spillBytes);

            await _turnMetrics.WriteAsync(metric, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ForgeLog.Warn("turn-metrics", $"persisting turn metrics for session '{sessionId}' turn {turn} failed: {ex.Message}", ex);
        }
    }

    private static TokenUsage AddUsage(TokenUsage left, TokenUsage right) => new(
        left.InputTokens + right.InputTokens,
        left.OutputTokens + right.OutputTokens,
        left.CacheReadTokens + right.CacheReadTokens,
        left.CacheWriteTokens + right.CacheWriteTokens,
        left.CacheWrite1hTokens + right.CacheWrite1hTokens);

    private static TokenUsage SubtractUsage(TokenUsage usage, TokenUsage reported) => new(
        Math.Max(0, usage.InputTokens - reported.InputTokens),
        Math.Max(0, usage.OutputTokens - reported.OutputTokens),
        Math.Max(0, usage.CacheReadTokens - reported.CacheReadTokens),
        Math.Max(0, usage.CacheWriteTokens - reported.CacheWriteTokens),
        Math.Max(0, usage.CacheWrite1hTokens - reported.CacheWrite1hTokens));

    private static long TotalTokens(TokenUsage usage) =>
        (long)usage.InputTokens + usage.OutputTokens + usage.CacheReadTokens + usage.CacheWriteTokens + usage.CacheWrite1hTokens;
}
