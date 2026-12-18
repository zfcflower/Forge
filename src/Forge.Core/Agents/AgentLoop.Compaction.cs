using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.Core.Providers;

namespace Forge.Core.Agents;

/// <summary>
/// OpenCode's context-compaction engine: structured summary checkpoints with a recent-context tail, background
/// precomputation with a held/swap-in summary, overflow shrink steps, transcript flattening, and manual compaction.
/// </summary>
public sealed partial class AgentLoop
{
    private const int PrecomputeLead = 60_000;
    private const int CacheLifetimeDefaultMs = 5 * 60_000;
    private const int CacheMarginMs = 30_000;
    private const double PrecomputedTailShare = 0.4;
    private const int PrecomputeMaxFailures = 2;
    private const int IdleAnchorMinTokens = 200_000;
    private const int IdleMinTtlMs = 30 * 60_000;
    private static readonly double[] ShrinkSteps = [0.85, 0.7, 0.5, 0.35];

    private readonly Lock compactionGate = new();
    private readonly Dictionary<string, HeldCompaction> heldCompactions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IdleTimerState> idleCompactionTimers = new(StringComparer.Ordinal);
    private bool compactionDisposed;

    private enum CompactionTrigger
    {
        Auto,
        Overflow,
        Manual,
    }

    private sealed record CompactionPayload(string Text, long? KeepSeq, TokenUsage Usage);

    private sealed record CompactionConversation(
        string System,
        IReadOnlyList<ToolDefinition> Tools,
        List<ChatMessage> Messages,
        int MaxTokens);

    private sealed record IdleCompactionWindow(
        long AnchorSeq,
        long StartMs,
        long ExpiresMs,
        string AnchorKey,
        string WorkspacePath,
        string? WorktreePath,
        string? ProjectId);

    private sealed record IdlePreparation(long StartedMs, string? CacheTtl);

    private sealed class IdleTimerState(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class HeldCompaction
    {
        public required string SessionId { get; init; }

        public required long? FirstSeq { get; init; }

        public required long KeepSeq { get; init; }

        public required int TailLimit { get; init; }

        public required int Failures { get; init; }

        public required Task<CompactionPayload> Task { get; init; }

        public required CancellationTokenSource Cancellation { get; init; }

        public IdleCompactionWindow? Idle { get; set; }
    }

    private void DisposeCompaction()
    {
        List<HeldCompaction> held;
        List<IdleTimerState> timers;
        lock (compactionGate)
        {
            if (compactionDisposed)
            {
                return;
            }

            compactionDisposed = true;
            held = [.. heldCompactions.Values];
            heldCompactions.Clear();
            timers = [.. idleCompactionTimers.Values];
            idleCompactionTimers.Clear();
        }

        foreach (var item in held)
        {
            ReleaseHeld(item, cancel: true);
        }

        // Timer tasks dispose their own sources in their finally blocks.
        foreach (var timer in timers)
        {
            CancelTimer(timer.Cancellation);
        }
    }

    private static void CancelTimer(CancellationTokenSource timer)
    {
        try
        {
            timer.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The timer task already finished and disposed its source after removing it from the timer map.
        }
    }

    private static void ReleaseHeld(HeldCompaction held, bool cancel)
    {
        if (cancel)
        {
            try
            {
                held.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (held.Task.IsCompleted)
        {
            held.Cancellation.Dispose();
            return;
        }

        _ = held.Task.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            held.Cancellation,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private ModelSettings SelectCompactionModel(ModelSettings sessionModel, CompactionPolicy policy)
    {
        if (policy.SummaryModelFor(sessionModel) is { } candidate && candidate != sessionModel)
        {
            try
            {
                _ = services.Providers(candidate);
                return candidate;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("compaction", $"compaction model unavailable; using the session model: {exception.Message}");
            }
        }

        return sessionModel;
    }

    private static int CapFor(ModelSettings model, CompactionPolicy policy)
    {
        var ceiling = policy.Ceiling(model);
        if (double.IsFinite(ceiling))
        {
            return Math.Max(1, (int)Math.Floor(ceiling));
        }

        return Math.Max(1, (int)Math.Floor(CompactionPolicy.Ceiling(CompactionPolicy.UnknownWindow, policy.Buffer)));
    }

    private const char AnchorSeparator = '\u001f';

    private static bool ProviderMatches(string? storedKey, ModelSettings model)
    {
        if (storedKey is null)
        {
            return true;
        }

        var first = storedKey.IndexOf(AnchorSeparator);
        var storedProvider = first < 0 ? storedKey : storedKey[..first];
        return string.Equals(storedProvider, model.ProviderId ?? string.Empty, StringComparison.Ordinal);
    }

    private static string ModelVariantKey(ModelSettings model) =>
        string.Concat(
            model.ProviderId,
            AnchorSeparator,
            model.Model,
            AnchorSeparator,
            ((int)model.Thinking).ToString(CultureInfo.InvariantCulture));

    private static bool ModelVariantMatches(string? storedKey, ModelSettings model)
    {
        if (storedKey is null)
        {
            return true;
        }

        var parts = storedKey.Split(AnchorSeparator);
        if (parts.Length < 2
            || !string.Equals(parts[0], model.ProviderId ?? string.Empty, StringComparison.Ordinal)
            || !string.Equals(parts[1], model.Model, StringComparison.Ordinal))
        {
            return false;
        }

        return parts.Length < 3
               || (int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var thinking)
                   && thinking == (int)model.Thinking);
    }

    private static bool ModelMatches(string? storedKey, string currentKey)
    {
        if (storedKey is null)
        {
            return true;
        }

        if (string.Equals(storedKey, currentKey, StringComparison.Ordinal))
        {
            return true;
        }

        // Rows written before the anchor key carried thinking and agent still match by provider and model.
        var stored = storedKey.Split(AnchorSeparator);
        var current = currentKey.Split(AnchorSeparator);
        return stored.Length == 2
               && current.Length >= 2
               && string.Equals(stored[0], current[0], StringComparison.Ordinal)
               && string.Equals(stored[1], current[1], StringComparison.Ordinal);
    }

    private async Task<SessionCompactionState> EnsureCompactionStateAsync(AgentInstance instance, CancellationToken ct)
    {
        if (instance.CompactionState is { } existing)
        {
            return existing;
        }

        var store = services.Store ?? throw new CompactionFailedException("This agent has no session store to compact.");
        var entries = await SessionHistory.LoadEntriesAsync(store, instance.SessionId, ct).ConfigureAwait(false);
        var state = new SessionCompactionState(entries);
        instance.CompactionState = state;
        return state;
    }

    private CompactionEstimate EstimatePrompt(
        AgentInstance instance,
        ToolSelection tools,
        IReadOnlyList<CompactionEntry> entries) =>
        EstimatePrompt(instance, tools, entries, instance.Definition.Model);

    private CompactionEstimate EstimatePrompt(
        AgentInstance instance,
        ToolSelection tools,
        IReadOnlyList<CompactionEntry> entries,
        ModelSettings model)
    {
        var inputs = services.Options.ModelInputs?.Invoke(model);
        var includeToolImages = SendsToolImages(model);
        var anchorIndex = LastMeasuredAssistantIndex(entries, model);
        if (anchorIndex >= 0)
        {
            var anchor = entries[anchorIndex];
            var measured = CompactionTokens.MeasuredTokens(anchor.Usage!);
            long estimated = 0;
            for (var index = anchorIndex + 1; index < entries.Count; index++)
            {
                estimated += EstimateEntryMessage(entries[index], inputs, includeToolImages);
            }

            return new CompactionEstimate(measured, (int)Math.Min(int.MaxValue, estimated));
        }

        long total = CompactionTokens.Count(instance.Prompt.StablePrefix);
        foreach (var definition in tools.Current().Definitions)
        {
            total += CompactionTokens.EstimateTool(definition);
        }

        foreach (var entry in entries)
        {
            total += EstimateEntryMessage(entry, inputs, includeToolImages);
        }

        return new CompactionEstimate(0, (int)Math.Min(int.MaxValue, total));
    }

    private static int EstimateEntryMessage(CompactionEntry entry, ModelInputs? inputs, bool includeToolImages)
    {
        if (entry.IsCompaction)
        {
            return CompactionTokens.Count(SessionRecentText.Checkpoint(entry.Compaction!, entry.RecentText));
        }

        return entry.Message is { } message
            ? CompactionTokens.EstimateMessage(CompactionMedia.Filter(message, inputs, includeToolImages))
            : 0;
    }

    private static int LastMeasuredAssistantIndex(IReadOnlyList<CompactionEntry> entries, ModelSettings model)
    {
        for (var index = entries.Count - 1; index >= 0; index--)
        {
            var entry = entries[index];
            if (entry.Message is { Role: MessageRole.Assistant } && entry.Usage is { } usage
                && CompactionTokens.PromptTokens(usage) > 0
                && ProviderMatches(entry.ModelKey, model))
            {
                return index;
            }
        }

        return -1;
    }

    private static int FirstMeasuredAssistantIndex(IReadOnlyList<CompactionEntry> entries, ModelSettings model)
    {
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (entry.Message is { Role: MessageRole.Assistant } && entry.Usage is { } usage
                && CompactionTokens.PromptTokens(usage) > 0
                && ProviderMatches(entry.ModelKey, model))
            {
                return index;
            }
        }

        return -1;
    }

    private static CompactionConversation BuildConversation(
        AgentInstance instance,
        ToolSelection tools,
        IReadOnlyList<CompactionEntry> entries,
        int maxTokens,
        ModelInputs? inputs,
        bool includeToolImages)
    {
        var messages = new List<ChatMessage>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.IsCompaction)
            {
                messages.Add(ChatMessage.User(SessionRecentText.Checkpoint(entry.Compaction!, entry.RecentText)));
            }
            else if (entry.Message is { } message)
            {
                messages.Add(CompactionMedia.Filter(message, inputs, includeToolImages));
            }
        }

        return new CompactionConversation(instance.Prompt.StablePrefix, tools.Current().Definitions, messages, maxTokens);
    }

    private CompactionEstimate? MeasuredPrompt(
        AgentInstance instance,
        ToolSelection tools,
        IReadOnlyList<CompactionEntry> entries,
        ModelSettings summaryModel)
    {
        var anchorIndex = LastMeasuredAssistantIndex(entries, summaryModel);
        var currentKey = AnchorKey(summaryModel, instance.Definition.Name);
        if (anchorIndex < 0 || !ModelMatches(entries[anchorIndex].ModelKey, currentKey))
        {
            return null;
        }

        return EstimatePrompt(instance, tools, entries, summaryModel);
    }

    private static bool Due(
        IReadOnlyList<CompactionEntry> entries,
        CompactionEstimate estimate,
        double ceiling)
    {
        if (!double.IsFinite(ceiling))
        {
            return false;
        }

        if (entries.Count > 0 && entries[^1].IsCompaction)
        {
            return false;
        }

        return estimate.Total >= ceiling;
    }

    /// <summary>
    /// Runs before every model request: automatic compaction when the context is past the ceiling, then starts a background
    /// summary when the session enters the precompute lead.
    /// </summary>
    private async Task PrepareCompactionBeforeRequestAsync(
        AgentInstance instance,
        ToolSelection tools,
        IAgentEventSink sink,
        CancellationToken ct)
    {
        var policy = CurrentCompaction;
        if (services.Store is null || !policy.Auto)
        {
            return;
        }

        var state = await EnsureCompactionStateAsync(instance, ct).ConfigureAwait(false);
        var entries = state.Entries;
        var estimate = EstimatePrompt(instance, tools, entries);
        if (Due(entries, estimate, policy.Ceiling(instance.Definition.Model)))
        {
            await CompactCoreAsync(
                instance,
                tools,
                sink,
                CompactionTrigger.Auto,
                entries,
                estimate,
                ct).ConfigureAwait(false);
            entries = state.Entries;
            estimate = EstimatePrompt(instance, tools, entries);
        }

        await PrecomputeAsync(instance, tools, entries, estimate, idle: null, ct).ConfigureAwait(false);
    }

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
        if (!policy.Auto || !policy.Background)
        {
            return;
        }

        IReadOnlyList<CompactionEntry> entries;
        if (instance.CompactionState is { } state)
        {
            entries = state.Entries;
        }
        else
        {
            try
            {
                state = await EnsureCompactionStateAsync(instance, CancellationToken.None).ConfigureAwait(false);
                entries = state.Entries;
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
        if (services.Store is null || !policy.Background || !policy.Auto)
        {
            return;
        }

        var estimate = givenEstimate ?? EstimatePrompt(instance, tools, entries);
        var ceiling = policy.Ceiling(instance.Definition.Model);
        var firstIndex = FirstMeasuredAssistantIndex(entries, instance.Definition.Model);
        var cycleStart = firstIndex >= 0 ? CompactionTokens.PromptTokens(entries[firstIndex].Usage!) : 0;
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

    private static int? CachedLifetimeMs(AgentInstance instance, CompactionPolicy policy)
    {
        var ttl = policy.CacheTtlFor(instance.Definition.Model);
        return ttl is null ? null : CacheLifetimeMs(ttl);
    }

    private bool CanUseIdleCompaction(AgentInstance instance, CompactionPolicy policy) =>
        policy.IdleCompaction
        && policy.Auto
        && policy.Background
        && instance.Depth == 0
        && HasOutstandingBackground?.Invoke(instance.SessionId) != true;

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
        var ttlMs = CacheLifetimeMs(configuredTtl ?? "1h");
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

                var entries = await SessionHistory.LoadEntriesAsync(store, sessionId, cancellation.Token)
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
            var cacheTtlMs = CachedLifetimeMs(instance, policy) ?? CacheLifetimeDefaultMs;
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

    private static int TailTokens(IReadOnlyList<CompactionEntry> entries, int index)
    {
        var builder = new StringBuilder();
        for (var cursor = index; cursor < entries.Count; cursor++)
        {
            var text = SessionRecentText.MessageToText(entries[cursor]);
            if (text.Length == 0)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append("\n\n");
            }

            builder.Append(text);
        }

        return builder.Length == 0 ? 0 : CompactionTokens.Count(builder.ToString());
    }

    private static int CacheLifetimeMs(string ttl)
    {
        var suffix = ttl.EndsWith("ms", StringComparison.Ordinal) ? "ms"
            : ttl.EndsWith('s') ? "s"
            : ttl.EndsWith('m') ? "m"
            : ttl.EndsWith('h') ? "h"
            : ttl.EndsWith('d') ? "d"
            : string.Empty;
        if (suffix.Length == 0)
        {
            return CacheLifetimeDefaultMs;
        }

        var number = ttl[..^suffix.Length];
        if (!long.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
        {
            return CacheLifetimeDefaultMs;
        }

        return suffix switch
        {
            "ms" => (int)Math.Min(int.MaxValue, value),
            "s" => (int)Math.Min(int.MaxValue, value * 1_000),
            "m" => (int)Math.Min(int.MaxValue, value * 60_000),
            "h" => (int)Math.Min(int.MaxValue, value * 3_600_000),
            _ => (int)Math.Min(int.MaxValue, value * 86_400_000),
        };
    }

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
        var entries = state.Entries;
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

        var payload = await TryUsePrecomputedAsync(instance, entries, candidate, cap, ct).ConfigureAwait(false);
        if (payload is null)
        {
            return false;
        }

        var before = EstimatePrompt(instance, tools, entries).Total;
        var record = await AppendRunningCompactionAsync(instance, CompactionReason.Auto, policy, ct).ConfigureAwait(false);
        sink.Emit(new AgentCompactionStarted(instance.Id, CompactionReason.Auto));
        await CompleteCompactionAsync(
            instance,
            tools,
            sink,
            record.Seq,
            CompactionReason.Auto,
            summaryModel,
            payload,
            entries,
            before,
            ct).ConfigureAwait(false);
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

    private async Task<CompactionRecord> AppendRunningCompactionAsync(
        AgentInstance instance,
        CompactionReason reason,
        CompactionPolicy policy,
        CancellationToken ct)
    {
        var store = services.Store ?? throw new CompactionFailedException("This agent has no session store to compact.");
        var at = policy.Clock.GetUtcNow();
        var running = new CompactionRecord(
            instance.SessionId,
            0,
            CompactionStatus.Running,
            reason,
            string.Empty,
            At: at);
        var seq = await store.AppendCompactionAsync(instance.SessionId, running, ct).ConfigureAwait(false);
        return running with { Seq = seq };
    }

    private async Task<int> CompleteCompactionAsync(
        AgentInstance instance,
        ToolSelection tools,
        IAgentEventSink? sink,
        long seq,
        CompactionReason reason,
        ModelSettings model,
        CompactionPayload payload,
        IReadOnlyList<CompactionEntry> entries,
        int tokensBefore,
        CancellationToken ct,
        Action? onSettled = null)
    {
        _ = ct;
        var store = services.Store!;
        var at = CurrentCompaction.Clock.GetUtcNow();
        string? metadataJson = null;
        if (CurrentCompaction.CompactionJobs && CompactionMetadata is { } collect)
        {
            try
            {
                metadataJson = await collect(instance.SessionId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("compaction", $"compaction metadata collection failed for session {instance.SessionId}: {exception.Message}");
            }
        }

        var completed = new CompactionRecord(
            instance.SessionId,
            seq,
            CompactionStatus.Completed,
            reason,
            payload.Text,
            model.ProviderId,
            model.Model,
            payload.KeepSeq,
            null,
            payload.Usage,
            metadataJson,
            at);
        await store.UpdateCompactionAsync(completed, CancellationToken.None).ConfigureAwait(false);
        onSettled?.Invoke();
        var recentText = BuildRecentText(entries, payload.KeepSeq, seq);
        var checkpoint = new CompactionEntry(seq, null, payload.Usage, at, completed, recentText);
        var next = new List<CompactionEntry>(entries.Count + 1) { checkpoint };
        foreach (var entry in entries)
        {
            if (entry.Seq > seq)
            {
                next.Add(entry);
            }
        }

        var state = instance.CompactionState ?? new SessionCompactionState([]);
        state.Replace(next);
        instance.ReplaceHistory(SessionHistory.ToHistory(next), state);
        var tokensAfter = EstimatePrompt(instance, tools, next).Total;
        sink?.Emit(new AgentCompactionEnded(instance.Id, reason, payload.Text, model.Model, payload.Usage, tokensBefore, tokensAfter));
        if (sink is not null)
        {
            ReportContext(instance, sink, tokensAfter);
        }

        return tokensAfter;
    }

    private static string BuildRecentText(IReadOnlyList<CompactionEntry> entries, long? keepSeq, long compactionSeq)
    {
        if (keepSeq is not { } keep)
        {
            return string.Empty;
        }

        var lines = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.Seq < keep || entry.Seq >= compactionSeq)
            {
                continue;
            }

            var text = SessionRecentText.MessageToText(entry);
            if (text.Length > 0)
            {
                lines.Add(text);
            }
        }

        return string.Join("\n\n", lines);
    }
    private async Task FailCompactionAsync(
        AgentInstance instance,
        IAgentEventSink? sink,
        long seq,
        CompactionReason reason,
        ModelSettings model,
        string error,
        CompactionPolicy policy)
    {
        if (services.Store is { } store)
        {
            try
            {
                await store.UpdateCompactionAsync(
                    new CompactionRecord(
                        instance.SessionId,
                        seq,
                        CompactionStatus.Failed,
                        reason,
                        string.Empty,
                        model.ProviderId,
                        model.Model,
                        Error: error,
                        At: policy.Clock.GetUtcNow()),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("compaction", $"failed to settle failed compaction row {seq}: {exception.Message}");
            }
        }

        sink?.Emit(new AgentCompactionFailed(instance.Id, reason, error));
    }

    private async Task<CompactionResult?> CompactCoreAsync(
        AgentInstance instance,
        ToolSelection tools,
        IAgentEventSink? sink,
        CompactionTrigger trigger,
        IReadOnlyList<CompactionEntry>? givenEntries,
        CompactionEstimate? givenEstimate,
        CancellationToken ct)
    {
        var policy = CurrentCompaction;
        CancelIdleTimer(instance.SessionId);
        if (services.Store is null)
        {
            if (trigger == CompactionTrigger.Manual)
            {
                throw new CompactionFailedException("This agent has no session store to compact.");
            }

            return null;
        }

        if (trigger != CompactionTrigger.Manual && !policy.Auto)
        {
            return null;
        }

        var entries = givenEntries
                      ?? instance.CompactionState?.Entries
                      ?? await SessionHistory.LoadEntriesAsync(services.Store, instance.SessionId, ct).ConfigureAwait(false);
        var estimate = givenEstimate ?? EstimatePrompt(instance, tools, entries);
        if (trigger == CompactionTrigger.Auto
            && !Due(entries, estimate, policy.Ceiling(instance.Definition.Model)))
        {
            return null;
        }

        if (trigger == CompactionTrigger.Manual
            && !entries.Any(static entry => SessionRecentText.MessageToText(entry).Length > 0))
        {
            return null;
        }

        var reason = trigger == CompactionTrigger.Manual ? CompactionReason.Manual : CompactionReason.Auto;
        var summaryModel = SelectCompactionModel(instance.Definition.Model, policy);
        HeldCompaction? held;
        lock (compactionGate)
        {
            heldCompactions.Remove(instance.SessionId, out held);
        }

        CompactionRecord? running = null;
        var settled = false;
        var heldReleased = false;
        try
        {
            running = await AppendRunningCompactionAsync(instance, reason, policy, ct).ConfigureAwait(false);
            sink?.Emit(new AgentCompactionStarted(instance.Id, reason));
            var cap = CapFor(summaryModel, policy);
            var budget = trigger == CompactionTrigger.Overflow
                ? Math.Min(cap, (int)Math.Floor(estimate.Total * ShrinkSteps[0]))
                : cap;
            CompactionPayload? payload = null;
            if (held is not null)
            {
                heldReleased = true;
                payload = await TryUsePrecomputedAsync(instance, entries, held, budget, ct).ConfigureAwait(false);
            }

            payload ??= await SummarizeAsync(
                instance,
                tools,
                policy,
                summaryModel,
                entries,
                budget,
                policy.KeepTokens,
                trigger,
                background: false,
                idle: false,
                sink,
                ct).ConfigureAwait(false);
            var tokensAfter = await CompleteCompactionAsync(
                instance,
                tools,
                sink,
                running.Seq,
                reason,
                summaryModel,
                payload,
                entries,
                estimate.Total,
                ct,
                onSettled: () => settled = true).ConfigureAwait(false);
            return new CompactionResult(estimate.Total, tokensAfter);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            const string error = "Compaction was interrupted";
            if (running is not null && !settled)
            {
                await FailCompactionAsync(instance, sink, running.Seq, reason, summaryModel, error, policy).ConfigureAwait(false);
            }

            throw;
        }
        catch (CompactionFailedException exception)
        {
            if (running is not null && !settled)
            {
                await FailCompactionAsync(instance, sink, running.Seq, reason, summaryModel, exception.Message, policy)
                    .ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (running is not null && !settled)
            {
                await FailCompactionAsync(instance, sink, running.Seq, reason, summaryModel, exception.Message, policy)
                    .ConfigureAwait(false);
            }

            throw new CompactionFailedException(exception.Message, exception);
        }
        finally
        {
            if (held is not null && !heldReleased)
            {
                ReleaseHeld(held, cancel: true);
            }
        }
    }
    private static async Task<CompactionPayload?> TryUsePrecomputedAsync(
        AgentInstance instance,
        IReadOnlyList<CompactionEntry> entries,
        HeldCompaction held,
        int budget,
        CancellationToken ct)
    {
        var index = HeldIndex(held, entries);
        var tailTokens = index >= 0 ? TailTokens(entries, index) : int.MaxValue;
        var tailLimit = (int)Math.Floor(budget * PrecomputedTailShare);
        if (index < 0 || tailTokens > tailLimit)
        {
            ForgeLog.Info(
                "compaction",
                $"background compaction discarded session={instance.SessionId} keepSeq={held.KeepSeq} " +
                $"reason={(index < 0 ? "history changed" : "tail too long")}");
            ReleaseHeld(held, cancel: true);
            return null;
        }

        CompactionPayload payload;
        try
        {
            payload = await held.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ReleaseHeld(held, cancel: true);
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("compaction", $"background summary failed for session {instance.SessionId}: {exception.Message}");
            ReleaseHeld(held, cancel: true);
            return null;
        }

        ReleaseHeld(held, cancel: false);
        return payload with { KeepSeq = payload.KeepSeq ?? held.KeepSeq };
    }

    private async Task<CompactionPayload> SummarizeAsync(
        AgentInstance instance,
        ToolSelection tools,
        CompactionPolicy policy,
        ModelSettings summaryModel,
        IReadOnlyList<CompactionEntry> messages,
        int budget,
        int keep,
        CompactionTrigger trigger,
        bool background,
        bool idle,
        IAgentEventSink? sink,
        CancellationToken ct)
    {
        var previous = messages.Count > 0 && messages[0].IsCompaction ? messages[0] : null;
        var split = SplitConversation(messages, keep, previousHasRecent: previous?.RecentText.Length > 0);
        if (!split.Found)
        {
            throw new CompactionFailedException("Nothing to compact yet");
        }

        var keepSeq = background && !idle ? null : split.KeepSeq;
        var prompt = CompactionPrompts.Build(
            previous is not null,
            previous?.Compaction?.Summary.Contains(CompactionPrompts.LegacyHeading, StringComparison.Ordinal) == true,
            policy.CompactionJobs);
        var window = policy.InputWindow(summaryModel);
        var contextWindow = policy.ContextLimitFor(summaryModel);
        var configuredOutput = policy.OutputLimitFor(summaryModel);
        var initialMax = CompactionPolicy.FitOutputLimit(contextWindow, configuredOutput, budget, 0);
        var prepared = BuildConversation(
            instance,
            tools,
            messages,
            initialMax,
            services.Options.ModelInputs?.Invoke(summaryModel),
            SendsToolImages(summaryModel));
        var measured = trigger == CompactionTrigger.Overflow
            ? null
            : MeasuredPrompt(instance, tools, messages, summaryModel);
        var overhead = CompactionTokens.Count(prompt) + CompactionTokens.Count(CompactionPrompts.Nudge);
        var fit = trigger == CompactionTrigger.Overflow
            ? budget
            : (int)Math.Max(budget, CompactionPolicy.SummaryRoom(window, prepared.MaxTokens));
        return await DeliverAsync(
            instance,
            policy,
            summaryModel,
            prepared,
            messages,
            budget - overhead,
            fit - overhead,
            measured,
            keepSeq,
            prompt,
            previous,
            trigger == CompactionTrigger.Overflow,
            background,
            sink,
            ct).ConfigureAwait(false);
    }

    private static (bool Found, long? KeepSeq) SplitConversation(
        IReadOnlyList<CompactionEntry> messages,
        int keep,
        bool previousHasRecent)
    {
        var entries = new List<(CompactionEntry Entry, string Text)>(messages.Count);
        foreach (var entry in messages)
        {
            var text = SessionRecentText.MessageToText(entry);
            if (text.Length > 0)
            {
                entries.Add((entry, text));
            }
        }

        if (entries.Count == 0)
        {
            return (false, null);
        }

        var start = entries.Count;
        var total = 0;
        while (start > 0)
        {
            var next = total + CompactionTokens.Count(entries[start - 1].Text) + 1;
            if (next > keep)
            {
                break;
            }

            total = next;
            start--;
        }

        if (start == 0)
        {
            var latestInput = -1;
            for (var index = entries.Count - 1; index >= 0; index--)
            {
                if (entries[index].Entry.Message?.Role == MessageRole.User)
                {
                    latestInput = index;
                    break;
                }
            }

            start = latestInput > 0 ? latestInput : previousHasRecent ? 0 : entries.Count;
        }


        return (true, start < entries.Count ? entries[start].Entry.Seq : null);
    }

    private async Task<CompactionPayload> DeliverAsync(
        AgentInstance instance,
        CompactionPolicy policy,
        ModelSettings summaryModel,
        CompactionConversation prepared,
        IReadOnlyList<CompactionEntry> messages,
        int target,
        int fit,
        CompactionEstimate? measured,
        long? keepSeq,
        string prompt,
        CompactionEntry? previous,
        bool initialText,
        bool background,
        IAgentEventSink? sink,
        CancellationToken ct)
    {
        var contextWindow = policy.ContextLimitFor(summaryModel);
        var configuredOutput = policy.OutputLimitFor(summaryModel);
        var history = WithoutTail(prepared, messages, keepSeq);
        var asText = initialText;
        var rejections = 0;
        int? rejected = null;
        var currentTarget = target;
        var currentFit = fit;
        while (true)
        {
            var measuredNow = rejections == 0 ? measured : null;
            CompactionConversation? unchanged = null;
            if (!asText)
            {
                var originalSize = measuredNow is { } estimate
                    ? estimate.Total
                    : EstimateConversation(prepared);
                if (originalSize <= currentFit)
                {
                    unchanged = prepared;
                }
                else if (EstimateConversation(history) <= currentTarget)
                {
                    unchanged = history;
                }
            }

            var request = unchanged
                          ?? FlattenAndDropOldest(history, previous, currentTarget)
                          ?? (rejections > 0
                              ? null
                              : asText
                                  ? FlattenAndDropOldest(history, previous, int.MaxValue)
                                  : history);
            if (request is null)
            {
                throw new CompactionFailedException(
                    "The compaction request cannot be reduced further without losing the latest exchange or checkpoint");
            }

            var size = ReferenceEquals(request, prepared) ? measuredNow : null;
            try
            {
                var result = await SendCompactionAsync(
                    instance,
                    policy,
                    summaryModel,
                    request,
                    contextWindow,
                    configuredOutput,
                    prompt,
                    size,
                    background,
                    sink,
                    ct).ConfigureAwait(false);
                return new CompactionPayload(result.Text, keepSeq, result.Usage);
            }
            catch (CompactionFailedException)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (ProviderErrors.IsContentFilter(exception))
                {
                    throw new CompactionFailedException("Compaction summary was blocked by the provider", exception);
                }

                var status = FindStatus(exception);
                var payloadTooLarge = status == 413;
                var mediaLimit = ProviderErrors.IsMediaLimit(exception);
                var overflow = payloadTooLarge || ProviderErrors.IsContextOverflow(exception);
                if ((payloadTooLarge || mediaLimit) && (ReferenceEquals(request, prepared) || ReferenceEquals(request, history)))
                {
                    asText = true;
                    continue;
                }

                if (!overflow)
                {
                    throw new CompactionFailedException(exception.Message, exception);
                }

                if (rejections >= ShrinkSteps.Length)
                {
                    throw new CompactionFailedException(exception.Message, exception);
                }

                rejected ??= size?.Total ?? EstimateConversation(request);
                if (size is not null || ReferenceEquals(request, history))
                {
                    asText = true;
                }

                currentTarget = (int)Math.Floor(rejected.Value * ShrinkSteps[rejections]);
                currentFit = currentTarget;
                rejections++;
            }
        }
    }

    private static int? FindStatus(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ProviderException provider)
            {
                return provider.StatusCode;
            }
        }

        return null;
    }

    private static CompactionConversation WithoutTail(
        CompactionConversation prepared,
        IReadOnlyList<CompactionEntry> messages,
        long? keepSeq)
    {
        if (keepSeq is not { } seq)
        {
            return prepared;
        }

        var index = -1;
        for (var cursor = 0; cursor < messages.Count; cursor++)
        {
            if (messages[cursor].Seq == seq)
            {
                index = cursor;
                break;
            }
        }

        return index < 0 ? prepared : prepared with { Messages = prepared.Messages.Take(index).ToList() };
    }

    private static int EstimateConversation(CompactionConversation conversation) =>
        CompactionTokens.EstimateRequest(conversation.System, conversation.Tools, conversation.Messages);

    private static CompactionConversation? FlattenAndDropOldest(
        CompactionConversation request,
        CompactionEntry? previous,
        int target)
    {
        var lead = new List<ChatMessage>();
        var rest = new List<ChatMessage>();
        if (previous is not null)
        {
            lead.Add(ChatMessage.User(SessionRecentText.Checkpoint(previous.Compaction!, string.Empty)));
            rest.AddRange(request.Messages.Skip(1));
        }
        else
        {
            rest.AddRange(request.Messages);
        }

        var recent = previous?.RecentText ?? string.Empty;
        var exchanges = new List<string[]>();
        if (recent.Length > 0)
        {
            exchanges.Add(CompactionTokens.Transcript.Levels
                .Select(level => level == CompactionTokens.Transcript.Omitted ? string.Empty : recent)
                .ToArray());
        }

        var groups = new List<List<ChatMessage>>();
        foreach (var message in rest)
        {
            if (message.Role == MessageRole.User || groups.Count == 0)
            {
                groups.Add([message]);
            }
            else
            {
                groups[^1].Add(message);
            }
        }

        foreach (var group in groups)
        {
            var renders = CompactionTokens.Transcript.Levels
                .Select(level => string.Join(
                    "\n",
                    group.Select(message => CompactionTokens.FlattenMessage(message, level))
                        .Where(static text => text.Length > 0)))
                .ToArray();
            if (renders[0].Length > 0)
            {
                exchanges.Add(renders);
            }
        }

        if (exchanges.Count == 0)
        {
            return null;
        }

        string Note(int omitted) =>
            omitted == 0 ? string.Empty : $"[{omitted} older {(omitted == 1 ? "exchange" : "exchanges")} omitted]\n\n";
        int Size(string text) => text.Length > 0 ? CompactionTokens.Count(text) + 1 : 0;

        long room = (long)target
                    - CompactionTokens.EstimateRequest(request.System, [], lead)
                    - CompactionTokens.Count(Note(exchanges.Count));
        var levels = new int[exchanges.Count];
        long total = exchanges.Sum(renders => (long)Size(renders[0]));
        var newest = exchanges.Count - 1;
        for (var levelIndex = 1; levelIndex < CompactionTokens.Transcript.Levels.Length; levelIndex++)
        {
            var level = CompactionTokens.Transcript.Levels[levelIndex];
            for (var index = 0; index < exchanges.Count && total > room; index++)
            {
                if (index == newest && exchanges[index][level].Length == 0)
                {
                    continue;
                }

                total += Size(exchanges[index][level]) - Size(exchanges[index][levels[index]]);
                levels[index] = level;
            }
        }

        if (total > room)
        {
            return null;
        }

        var omitted = 0;
        for (var index = 0; index < exchanges.Count; index++)
        {
            if (exchanges[index][levels[index]].Length == 0)
            {
                omitted++;
            }
        }

        var text = string.Join(
            "\n\n",
            exchanges.Select((renders, index) => renders[levels[index]]).Where(static value => value.Length > 0));
        var messages = new List<ChatMessage>(lead.Count + 1);
        messages.AddRange(lead);
        messages.Add(ChatMessage.User(string.Concat(Note(omitted), text)));
        return request with { Tools = [], Messages = messages };
    }

    private async Task<CompactionEstimateAndUsage> SendCompactionAsync(
        AgentInstance instance,
        CompactionPolicy policy,
        ModelSettings summaryModel,
        CompactionConversation conversation,
        int? contextWindow,
        int? configuredOutput,
        string prompt,
        CompactionEstimate? size,
        bool background,
        IAgentEventSink? sink,
        CancellationToken ct)
    {
        var first = await SendOneAsync(
            instance,
            policy,
            summaryModel,
            conversation,
            contextWindow,
            configuredOutput,
            prompt,
            nudge: false,
            size,
            background,
            sink,
            ct).ConfigureAwait(false);
        if (CompactionPrompts.Filled(first.Text))
        {
            return first;
        }

        var second = await SendOneAsync(
            instance,
            policy,
            summaryModel,
            conversation,
            contextWindow,
            configuredOutput,
            prompt,
            nudge: true,
            size,
            background,
            sink,
            ct).ConfigureAwait(false);
        if (CompactionPrompts.Filled(second.Text))
        {
            return new CompactionEstimateAndUsage(second.Text, first.Usage + second.Usage);
        }

        throw new CompactionFailedException(
            second.Text.Trim().Length > 0
                ? "Compaction summary did not match the required template"
                : "Compaction produced no summary");
    }

    private async Task<CompactionEstimateAndUsage> SendOneAsync(
        AgentInstance instance,
        CompactionPolicy policy,
        ModelSettings summaryModel,
        CompactionConversation conversation,
        int? contextWindow,
        int? configuredOutput,
        string prompt,
        bool nudge,
        CompactionEstimate? size,
        bool background,
        IAgentEventSink? sink,
        CancellationToken ct)
    {
        var messages = new List<ChatMessage>(conversation.Messages.Count + (nudge ? 2 : 1));
        messages.AddRange(conversation.Messages);
        messages.Add(ChatMessage.User(prompt));
        if (nudge)
        {
            messages.Add(ChatMessage.User(CompactionPrompts.Nudge));
        }

        var inputEstimate = size is { } inherited
            ? new CompactionEstimate(
                inherited.Measured,
                inherited.Estimated
                + CompactionTokens.Count(prompt)
                + (nudge ? CompactionTokens.Count(CompactionPrompts.Nudge) : 0))
            : new CompactionEstimate(
                0,
                CompactionTokens.EstimateRequest(conversation.System, conversation.Tools, messages));
        var maxTokens = FitCompactionOutput(conversation.MaxTokens, contextWindow, configuredOutput, inputEstimate);
        var requestModel = summaryModel with
        {
            MaxOutputTokens = maxTokens,
            Thinking = ThinkingEffort.Off,
        };
        var conversationCount = conversation.Messages.Count;
        var cacheThrough = conversationCount >= 1 ? conversationCount - 1 : (int?)null;
        var cacheTtl = policy.CacheTtlFor(summaryModel)
                       ?? (ModelKey(summaryModel) == ModelKey(instance.Definition.Model) ? instance.CacheTtlInUse : null);
        var request = new ChatRequest(
            conversation.System,
            conversation.Tools,
            messages,
            requestModel,
            new CacheHint(CacheSystemAndTools: true, cacheThrough, cacheTtl))
        {
            CacheRoutingKey = instance.CacheState.RoutingKey ?? instance.SessionId,
            SessionId = instance.SessionId,
            IncludeToolImages = SendsToolImages(summaryModel),
        };

        var provider = services.Providers(summaryModel);
        var streamed = new StringBuilder();
        string? completedText = null;
        TokenUsage usage = TokenUsage.Empty;
        StopReason stop = StopReason.Other;
        await foreach (var chunk in provider.StreamAsync(request, ct).ConfigureAwait(false))
        {
            switch (chunk)
            {
                case TextDelta delta:
                    streamed.Append(delta.Text);
                    if (!background)
                    {
                        sink?.Emit(new AgentCompactionDelta(instance.Id, delta.Text));
                    }

                    break;
                case MessageCompleted completed:
                    usage += completed.Usage;
                    instance.AddUsage(completed.Usage);
                    stop = completed.Stop;
                    completedText = TextOf(completed.Message);
                    break;
            }
        }

        if (completedText is null)
        {
            throw new CompactionFailedException("Compaction generation failed");
        }

        if (stop == StopReason.ContentFilter)
        {
            throw new CompactionFailedException("Compaction summary was blocked by the provider");
        }

        if (stop == StopReason.MaxTokens)
        {
            throw new CompactionFailedException("Compaction summary reached the output token limit");
        }

        var text = completedText.Length > 0 ? completedText : streamed.ToString();
        return new CompactionEstimateAndUsage(text, usage);
    }

    private static string TextOf(ChatMessage message)
    {
        var builder = new StringBuilder();
        foreach (var block in message.Content)
        {
            if (block is TextBlock text)
            {
                builder.Append(text.Text);
            }
        }

        return builder.ToString();
    }

    private static int FitCompactionOutput(
        int current,
        int? contextWindow,
        int? configuredOutput,
        CompactionEstimate input)
    {
        var fitted = CompactionPolicy.FitOutputLimit(
            contextWindow,
            configuredOutput,
            input.Measured,
            input.Estimated);
        var floor = Math.Min(
            CompactionPolicy.SummaryOutputFloor,
            CompactionPolicy.FitOutputLimit(contextWindow, configuredOutput, input.Total, 0));
        return Math.Min(current, Math.Max(fitted, floor));
    }

    private readonly record struct CompactionEstimateAndUsage(string Text, TokenUsage Usage);

    private void ReportContext(AgentInstance instance, IAgentEventSink sink, int contextTokens)
    {
        var policy = CurrentCompaction;
        var model = instance.Definition.Model;
        var window = policy.InputWindow(model);
        var ceiling = policy.Ceiling(model);
        sink.Emit(new AgentContextMeasured(
            instance.Id,
            contextTokens,
            window,
            double.IsFinite(ceiling) ? (int)Math.Floor(ceiling) : null)
        {
            CacheTtl = instance.CacheTtlInUse,
            Usage = instance.Usage,
        });
    }

    private void ReportContextAsync(AgentInstance instance, ToolSelection tools, IAgentEventSink sink, CancellationToken ct)
    {
        _ = ct;
        if (instance.CompactionState is { } state)
        {
            ReportContext(instance, sink, EstimatePrompt(instance, tools, state.Entries).Total);
            return;
        }

        long total = CompactionTokens.Count(instance.Prompt.StablePrefix);
        foreach (var definition in tools.Current().Definitions)
        {
            total += CompactionTokens.EstimateTool(definition);
        }

        var inputs = services.Options.ModelInputs?.Invoke(instance.Definition.Model);
        var includeToolImages = SendsToolImages(instance.Definition.Model);
        foreach (var message in instance.Messages)
        {
            total += CompactionTokens.EstimateMessage(CompactionMedia.Filter(message.Message, inputs, includeToolImages));
        }

        ReportContext(instance, sink, (int)Math.Min(int.MaxValue, total));
    }

    internal async Task<CompactionResult?> CompactNowAsync(
        AgentInstance instance,
        IAgentEventSink? sink,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);
        await ResolveCacheStateAsync(instance, ct).ConfigureAwait(false);
        var tools = CreateToolSelection(instance);
        if (services.Store is not null)
        {
            await EnsureCompactionStateAsync(instance, ct).ConfigureAwait(false);
        }

        return await CompactCoreAsync(instance, tools, sink, CompactionTrigger.Manual, null, null, ct).ConfigureAwait(false);
    }

    private async Task<bool> CompactAfterOverflowAsync(
        AgentInstance instance,
        ToolSelection tools,
        IAgentEventSink sink,
        Exception refusal,
        CancellationToken ct)
    {
        _ = refusal;
        try
        {
            var result = await CompactCoreAsync(instance, tools, sink, CompactionTrigger.Overflow, null, null, ct)
                .ConfigureAwait(false);
            return result is not null;
        }
        catch (CompactionFailedException exception)
        {
            ForgeLog.Warn("compaction", $"overflow compaction failed for session {instance.SessionId}: {exception.Message}");
            return false;
        }
    }

    private async Task SettleStaleCompactionsAsync(AgentInstance instance, IAgentEventSink sink, CancellationToken ct)
    {
        if (instance.CompactionsSettled || services.Store is not { } store)
        {
            return;
        }

        var compactions = await store.GetCompactionsAsync(instance.SessionId, ct).ConfigureAwait(false);
        instance.CompactionsSettled = true;
        for (var index = compactions.Count - 1; index >= 0; index--)
        {
            var row = compactions[index];
            if (row.Status != CompactionStatus.Running)
            {
                continue;
            }

            const string error = "Compaction was interrupted";
            await store.UpdateCompactionAsync(
                row with { Status = CompactionStatus.Failed, Error = error, At = CurrentCompaction.Clock.GetUtcNow() },
                CancellationToken.None).ConfigureAwait(false);
            sink.Emit(new AgentCompactionFailed(instance.Id, row.Reason, error));
        }
    }
}
