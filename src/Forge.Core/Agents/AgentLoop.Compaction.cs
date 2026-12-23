using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Core.Providers;

namespace Forge.Core.Agents;

/// <summary>
/// OpenCode's context-compaction engine: structured summary checkpoints with a recent-context tail, background
/// precomputation with a held/swap-in summary, overflow shrink steps, transcript flattening, and manual compaction.
/// </summary>
public sealed partial class AgentLoop
{
    private const int PrecomputeLead = 60_000;
    private const int CacheMarginMs = 30_000;
    private const double PrecomputedTailShare = 0.4;
    private const int PrecomputeMaxFailures = 2;
    private const int IdleAnchorMinTokens = 200_000;
    private const int IdleMinTtlMs = 30 * 60_000;
    private static readonly double[] ShrinkSteps = [0.85, 0.7, 0.5, 0.35];

    private readonly Lock compactionGate = new();
    private readonly Lock manualCompactionGate = new();
    private readonly SemaphoreSlim manualAdmissionGate = new(1, 1);
    private readonly Dictionary<string, PendingManualCompaction> manualCompactionsBySession = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingManualCompaction> manualCompactionsById = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim rootExecutionGate = new(1, 1);
    private readonly CancellationTokenSource manualDrainCancellation = new();
    private int activeRootTurns;
    private readonly Dictionary<string, HeldCompaction> heldCompactions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IdleTimerState> idleCompactionTimers = new(StringComparer.Ordinal);
    private bool compactionDisposed;

    private enum CompactionTrigger
    {
        Auto,
        Overflow,
        Manual,
    }

    private sealed record CompactionPayload(
        string Text,
        long? KeepSeq,
        TokenUsage Usage,
        string? NativeJson = null,
        string? InputId = null,
        string? MetadataJson = null);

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

    private sealed class PendingManualCompaction : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new();
        private readonly Lock cancellationGate = new();
        private CancellationTokenRegistration registration;
        private bool disposed;
        private int settled;
        private int canceled;

        public PendingManualCompaction(
            string id,
            string sessionId,
            string delivery,
            DateTimeOffset createdAt,
            IAgentEventSink sink,
            AgentInstance instance,
            long? seq)
        {
            Id = id;
            SessionId = sessionId;
            Delivery = delivery;
            CreatedAt = createdAt;
            Sink = sink;
            Instance = instance;
            Seq = seq;
            Cancellation = cancellation.Token;
        }

        public string Id { get; }

        public string SessionId { get; }

        public string Delivery { get; }

        public DateTimeOffset CreatedAt { get; }

        public IAgentEventSink Sink { get; }

        public AgentInstance Instance { get; }

        /// <summary>Owned cancellation for this request; cancelling the caller token settles a pending request as interrupted.</summary>
        public CancellationToken Cancellation { get; }

        public bool Canceled => Volatile.Read(ref canceled) != 0;

        public TaskCompletionSource<ManualCompactionOutcome> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Processing { get; set; }

        public CompactionStatus Status { get; set; } = CompactionStatus.Running;

        /// <summary>The row's current sequence; re-sequenced to the execution boundary when messages arrived after admission.</summary>
        public long? Seq { get; set; }

        public string? Error { get; set; }

        public string? ErrorType { get; set; }

        private int rowSettled;

        /// <summary>The reserved durable row has been moved out of Running; guarded by the compaction engine's ordering.</summary>
        public bool RowSettled
        {
            get => Volatile.Read(ref rowSettled) != 0;
            set => Volatile.Write(ref rowSettled, value ? 1 : 0);
        }

        public void Bind(CancellationToken caller)
        {
            if (!caller.CanBeCanceled)
            {
                return;
            }

            lock (cancellationGate)
            {
                if (disposed)
                {
                    return;
                }

                registration = caller.Register(static state => ((PendingManualCompaction)state!).Cancel(), this);
            }
        }

        private void Cancel()
        {
            Volatile.Write(ref canceled, 1);
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The request settled before the caller's late cancellation reached its registration.
            }
        }

        public void Dispose()
        {
            CancellationTokenRegistration toDispose;
            lock (cancellationGate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                toDispose = registration;
                registration = default;
            }

            toDispose.Dispose();
            cancellation.Dispose();
        }

        public bool TryClaimSettlement() => Interlocked.Exchange(ref settled, 1) == 0;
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

        List<PendingManualCompaction> pending;
        lock (manualCompactionGate)
        {
            pending = [.. manualCompactionsBySession.Values];
            manualCompactionsBySession.Clear();
            manualCompactionsById.Clear();
        }

        manualDrainCancellation.Cancel();
        foreach (var item in pending)
        {
            SettlePending(item, CompactionStatus.Failed, "Compaction was interrupted", result: null, "compaction.interrupted");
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

    private static void SettlePending(
        PendingManualCompaction pending,
        CompactionStatus status,
        string? error,
        CompactionResult? result,
        string? errorType = null)
    {
        if (!pending.TryClaimSettlement())
        {
            return;
        }

        pending.Status = status;
        pending.Error = error;
        pending.ErrorType = errorType;
        pending.Completion.TrySetResult(new ManualCompactionOutcome(status, result, error) { ErrorType = errorType });
        pending.Dispose();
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
            return false;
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

    /// <summary>OpenCode's <c>hasMeasuredPrompt</c> provider test: only the provider that wrote a response is trusted to describe its prompt.</summary>
    private static bool ProviderMatches(string? storedKey, ModelSettings model)
    {
        if (storedKey is null)
        {
            return false;
        }

        var parts = storedKey.Split(AnchorSeparator);
        return parts.Length >= 2
               && string.Equals(parts[0], model.ProviderId ?? string.Empty, StringComparison.Ordinal);
    }

    private static bool ModelMatches(string? storedKey, string currentKey)
    {
        if (storedKey is null)
        {
            return false;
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

    private Task<SessionCompactionState> EnsureCompactionStateAsync(AgentInstance instance, CancellationToken ct) =>
        EnsureCompactionStateAsync(instance, null, ct);

    private async Task<SessionCompactionState> EnsureCompactionStateAsync(
        AgentInstance instance,
        IReadOnlyList<CompactionRecord>? compactions,
        CancellationToken ct)
    {
        var credentialId = CredentialIdFor(instance.Definition.Model);
        if (instance.CompactionState is { } existing
            && StateReplayable(existing, instance.Definition.Model, credentialId))
        {
            return existing;
        }

        var store = services.Store ?? throw new CompactionFailedException("This agent has no session store to compact.");
        var entries = compactions is null
            ? await SessionHistory.LoadEntriesAsync(store, instance.SessionId, instance.Definition.Model, ct, credentialId).ConfigureAwait(false)
            : await SessionHistory.LoadEntriesAsync(store, instance.SessionId, instance.Definition.Model, compactions, ct, credentialId).ConfigureAwait(false);
        var state = new SessionCompactionState(entries);
        instance.AttachCompactionState(state);
        return state;
    }

    private static bool StateReplayable(SessionCompactionState state, ModelSettings model, string? credentialId)
    {
        var entries = state.Snapshot();
        return entries.Length == 0
               || !entries[0].IsCompaction
               || SessionProjection.Replayable(entries[0].Compaction!, model, credentialId);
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
        var anchorIndex = LastMeasuredAssistantIndex(entries, model);
        var stablePrefix = instance.Prompt.StablePrefix;
        long direct = 0;
        var needsShaping = false;
        if (anchorIndex >= 0)
        {
            var credentialId = CredentialIdFor(model);
            for (var index = anchorIndex + 1; index < entries.Count; index++)
            {
                direct += EstimateEntry(entries[index], model, credentialId, ref needsShaping);
            }

            if (!needsShaping)
            {
                return new CompactionEstimate(
                    MeasuredAnchorTokens(entries[anchorIndex], stablePrefix, tools),
                    (int)Math.Min(int.MaxValue, direct));
            }

            var shaped = ProviderRequestShaper.Shape(
                SessionProjection.ToMessages(entries, model, anchorIndex, credentialId),
                services.Options.ModelInputs?.Invoke(model),
                WireCheck(model),
                SendsToolImages(model));
            // The anchor is the first projected message (an assistant message is not a compaction), and its measured usage
            // already covers it.
            long estimated = 0;
            for (var index = 1; index < shaped.Count; index++)
            {
                estimated += CompactionTokens.EstimateMessage(shaped[index]);
            }

            return new CompactionEstimate(
                MeasuredAnchorTokens(entries[anchorIndex], stablePrefix, tools),
                (int)Math.Min(int.MaxValue, estimated));
        }

        direct = CompactionTokens.Count(stablePrefix) + CompactionTokens.EstimateTools(tools.Current().Definitions);

        var currentCredential = CredentialIdFor(model);
        foreach (var entry in entries)
        {
            direct += EstimateEntry(entry, model, currentCredential, ref needsShaping);
        }

        return !needsShaping
            ? new CompactionEstimate(0, (int)Math.Min(int.MaxValue, direct))
            : new CompactionEstimate(
                0,
                EstimateMessages(instance, tools, SessionProjection.ToMessages(entries, model, 0, currentCredential), model));
    }

    /// <summary>
    /// The anchor's prompt and reply size, less the legacy injected-token estimate recorded in an older measured prompt: before
    /// system updates became durable rows, a request-time tail lived outside history and only its estimated token count was
    /// persisted in <c>injected_tokens</c>. New rows carry zero, while old sessions keep subtracting that estimate. A
    /// stable-prefix change or tool-definition change since the anchor request is applied as the estimated token difference,
    /// so the measured anchor follows the prompt its next request actually carries.
    /// </summary>
    private static int MeasuredAnchorTokens(CompactionEntry anchor, string currentPrefix, ToolSelection tools) =>
        Math.Max(0, CompactionTokens.MeasuredTokens(anchor.Usage!.Value) - anchor.InjectedTokens
                    + PrefixDelta(anchor, currentPrefix)
                    + ToolDelta(anchor, tools));

    private static int PrefixDelta(CompactionEntry anchor, string currentPrefix) =>
        anchor.PrefixTokens is { } recorded ? CompactionTokens.Count(currentPrefix) - recorded : 0;

    private static int ToolDelta(CompactionEntry anchor, ToolSelection tools) =>
        anchor.ToolTokens is { } recorded
            ? CompactionTokens.EstimateTools(tools.Current().Definitions) - recorded
            : 0;

    /// <summary>
    /// Restores the live prompt/tool size snapshots onto entries reloaded for a model switch: the store persists usage but
    /// not these derived counts, and dropping them would make the next Due/tool delta read as no change.
    /// </summary>
    private static IReadOnlyList<CompactionEntry> CarryMeasuredSnapshots(
        IReadOnlyList<CompactionEntry> reloaded,
        SessionCompactionState? previous)
    {
        if (previous is null)
        {
            return reloaded;
        }

        Dictionary<long, CompactionEntry>? known = null;
        foreach (var entry in previous.Snapshot())
        {
            if (entry.PrefixTokens is null && entry.ToolTokens is null)
            {
                continue;
            }

            known ??= [];
            known[entry.Seq] = entry;
        }

        if (known is null)
        {
            return reloaded;
        }

        List<CompactionEntry>? next = null;
        for (var index = 0; index < reloaded.Count; index++)
        {
            var entry = reloaded[index];
            if (!known.TryGetValue(entry.Seq, out var source))
            {
                continue;
            }

            next ??= [.. reloaded];
            next[index] = entry with
            {
                PrefixTokens = entry.PrefixTokens ?? source.PrefixTokens,
                ToolTokens = entry.ToolTokens ?? source.ToolTokens,
            };
        }

        return next ?? reloaded;
    }

    private static int EstimateEntry(CompactionEntry entry, ModelSettings model, string? credentialId, ref bool needsShaping)
    {
        var (head, tail) = SessionProjection.Project(entry, model, credentialId);
        var estimate = head is { } first ? EstimateMessage(first, ref needsShaping) : 0;
        return tail is { } second ? estimate + EstimateMessage(second, ref needsShaping) : estimate;
    }

    private static int EstimateMessage(ChatMessage message, ref bool needsShaping)
    {
        var estimate = CompactionTokens.EstimateMessage(message, out var media);
        if (media)
        {
            needsShaping = true;
        }

        return estimate;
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

    private CompactionConversation ProjectConversation(
        AgentInstance instance,
        ToolSelection tools,
        IReadOnlyList<CompactionEntry> entries,
        ModelSettings model,
        int maxTokens)
    {
        // One volatile read: a background summary sees the prefix it measured against or the new one, never a torn mix.
        var prefix = instance.Prompt.StablePrefix;
        return new(
            prefix,
            tools.Current().Definitions,
            SessionProjection.ToMessages(entries, model, 0, CredentialIdFor(model)),
            maxTokens);
    }

    private CompactionConversation ShapeConversation(
        AgentInstance instance,
        CompactionConversation conversation,
        ModelSettings model)
    {
        var shaped = ProviderRequestShaper.Shape(
            conversation.Messages,
            services.Options.ModelInputs?.Invoke(model),
            WireCheck(model),
            SendsToolImages(model),
            instance.MediaLimits.Bounds(model));
        return conversation with { Messages = [.. shaped] };
    }

    /// <summary>
    /// Runs OpenCode's <c>session.compaction</c> hook against the prepared request: the hook may edit the system prompt,
    /// tools, messages and output limit, or return a checkpoint result to skip the model call.
    /// </summary>
    private (CompactionConversation Conversation, CompactionHookResult? Result) ApplyCompactionHook(
        AgentInstance instance,
        ModelSettings model,
        CompactionTrigger trigger,
        int budget,
        int keep,
        string prompt,
        CompactionConversation conversation)
    {
        if (services.Options.CompactionHook is not { } hook)
        {
            return (conversation, null);
        }

        var request = new CompactionHookRequest(
            instance.SessionId,
            instance.Id,
            trigger == CompactionTrigger.Manual ? CompactionReason.Manual : CompactionReason.Auto,
            model,
            budget,
            keep,
            conversation.System,
            conversation.Tools,
            conversation.Messages,
            conversation.MaxTokens,
            prompt);
        var result = hook(request);
        var system = request.SystemPrompt
                     ?? throw new CompactionFailedException("Compaction hook returned a null system prompt", errorType: "compaction.failed");
        var toolList = request.Tools
                       ?? throw new CompactionFailedException("Compaction hook returned a null tool list", errorType: "compaction.failed");
        var messages = request.Messages
                       ?? throw new CompactionFailedException("Compaction hook returned a null message list", errorType: "compaction.failed");
        return (
            conversation with { System = system, Tools = toolList, Messages = messages.ToList(), MaxTokens = request.MaxTokens },
            result);
    }

    private CompactionEstimate? MeasuredPrompt(
        AgentInstance instance,
        ToolSelection tools,
        IReadOnlyList<CompactionEntry> entries,
        ModelSettings summaryModel)
    {
        var anchorIndex = LastMeasuredAssistantIndex(entries, summaryModel);
        if (anchorIndex < 0
            || !ModelMatches(entries[anchorIndex].ModelKey, AnchorKey(summaryModel, instance.Definition.Name)))
        {
            return null;
        }

        return EstimatePrompt(instance, tools, entries, summaryModel);
    }

    private static bool Due(
        IReadOnlyList<CompactionEntry> entries,
        CompactionEstimate estimate,
        double ceiling,
        ModelSettings model)
    {
        if (!double.IsFinite(ceiling))
        {
            return false;
        }

        if (entries.Count > 0 && entries[^1].IsCompaction)
        {
            return false;
        }

        // A provider-native window estimates as nothing, so wait until the response after it was measured.
        if (WaitsForNativeMeasurement(entries, model))
        {
            return false;
        }

        return estimate.Total >= ceiling;
    }

    /// <summary>
    /// True when the newest provider-native compaction checkpoint comes after the last measured assistant of this
    /// provider: the native window has no locally measurable size, so the gauge and the auto-compaction check wait for
    /// the next measured response.
    /// </summary>
    private static bool WaitsForNativeMeasurement(IReadOnlyList<CompactionEntry> entries, ModelSettings model)
    {
        for (var index = entries.Count - 1; index >= 0; index--)
        {
            var entry = entries[index];
            if (entry.IsCompaction && entry.Compaction!.NativeJson is { Length: > 0 })
            {
                return LastMeasuredAssistantIndex(entries, model) < index;
            }
        }

        return false;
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
        var entries = state.Snapshot();
        var estimate = EstimatePrompt(instance, tools, entries);
        var model = instance.Definition.Model;
        var ceiling = policy.Ceiling(model);
        // A completed checkpoint ends Due until a message is appended after it. A message that landed while the summary
        // was running can leave the rebuilt context over the ceiling again, so re-check once and compact that tail too
        // (OpenCode's runner re-enters its attempt loop after a compaction for the same reason).
        for (var attempt = 0; attempt < 2 && Due(entries, estimate, ceiling, model); attempt++)
        {
            await CompactCoreAsync(
                instance,
                tools,
                sink,
                CompactionTrigger.Auto,
                entries,
                estimate,
                ct).ConfigureAwait(false);
            entries = state.Snapshot();
            estimate = EstimatePrompt(instance, tools, entries);
        }

        if (!IsNativeCompaction(instance.Definition.Model))
        {
            await PrecomputeAsync(instance, tools, entries, estimate, idle: null, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The compaction work every way a turn can finish owes: queued manual requests settle to this turn's outcome, then
    /// the background summary / idle timer is armed for the next prompt. Shared by the normal reply end, a terminating
    /// tool (<c>execution.Log.Terminate</c>) and the no-evidence stop so those early ends do not skip it.
    /// </summary>
    private async Task FinalizeTurnCompactionAsync(
        AgentInstance instance,
        ToolSelection tools,
        long requestStartedMs,
        string? cacheTtl,
        CancellationToken ct)
    {
        await ProcessManualCompactionsAsync(instance, tools, "steer", ct).ConfigureAwait(false);
        await ProcessManualCompactionsAsync(instance, tools, "queue", ct).ConfigureAwait(false);
        await PrecomputeAfterTurnAsync(instance, tools, requestStartedMs, cacheTtl).ConfigureAwait(false);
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

    private async Task<CompactionRecord> AppendRunningCompactionAsync(
        AgentInstance instance,
        CompactionReason reason,
        CompactionPolicy policy,
        CancellationToken ct)
    {
        var store = services.Store ?? throw new CompactionFailedException("This agent has no session store to compact.");
        var running = new CompactionRecord(
            instance.SessionId,
            0,
            CompactionStatus.Running,
            reason,
            string.Empty,
            At: policy.Clock.GetUtcNow());
        var seq = await store.AppendCompactionAsync(instance.SessionId, running, ct).ConfigureAwait(false);
        return running with { Seq = seq };
    }

    private async Task<int> CompleteCompactionAsync(
        AgentInstance instance,
        ToolSelection tools,
        IAgentEventSink? sink,
        long seq,
        DateTimeOffset at,
        CompactionReason reason,
        ModelSettings model,
        CompactionPayload payload,
        IReadOnlyList<CompactionEntry> entries,
        int tokensBefore,
        Action? onSettled = null)
    {
        var store = services.Store!;
        string? listedJson = null;
        if (CurrentCompaction.CompactionJobs && CompactionMetadata is { } collect)
        {
            // Compaction metadata is part of the checkpoint the summary is written for: failing to read it must fail the
            // compaction instead of silently omitting running sub-agents or background jobs.
            listedJson = await collect(instance.SessionId, CancellationToken.None).ConfigureAwait(false);
        }

        var metadataJson = MergeCompactionMetadata(listedJson, payload.MetadataJson);

        var native = payload.NativeJson is not null;
        if (native && !SessionProjection.IsNativeWindow(payload.NativeJson!))
        {
            throw new CompactionFailedException("Invalid native compaction window", errorType: "compaction.failed");
        }

        var stampedModel = native ? instance.Definition.Model : model;
        var credentialId = native ? CredentialIdFor(stampedModel) : null;
        var completed = new CompactionRecord(
            instance.SessionId,
            seq,
            CompactionStatus.Completed,
            reason,
            payload.Text,
            stampedModel.ProviderId,
            stampedModel.Model,
            payload.KeepSeq,
            null,
            payload.Usage,
            metadataJson,
            at)
        {
            NativeJson = payload.NativeJson,
            InputId = payload.InputId,
            CredentialId = credentialId,
        };
        await store.UpdateCompactionAsync(completed, CancellationToken.None).ConfigureAwait(false);
        instance.MediaLimits.Clear();
        onSettled?.Invoke();
        var recentText = native ? string.Empty : BuildRecentText(entries, payload.KeepSeq, seq);
        var checkpoint = new CompactionEntry(seq, null, payload.Usage, at, completed, recentText);
        var next = instance.CommitCompaction(checkpoint, instance.Definition.Model, credentialId);
        // A provider-native window has no locally measurable size: its context is unknown until the next measured
        // response, so the event carries the unknown sentinel and the gauge keeps its last known reading.
        var tokensAfter = native ? 0 : EstimatePrompt(instance, tools, next).Total;
        sink?.Emit(new AgentCompactionEnded(instance.Id, reason, payload.Text, stampedModel.Model, payload.Usage, tokensBefore, tokensAfter)
        {
            ProviderId = stampedModel.ProviderId,
            NativeJson = payload.NativeJson,
            MetadataJson = metadataJson,
            InputId = payload.InputId,
            KeepSeq = completed.KeepSeq,
        });
        if (sink is not null && (!native || instance.LastReportedContextTokens is not null))
        {
            ReportContext(instance, sink, native ? instance.LastReportedContextTokens!.Value : tokensAfter);
        }

        return tokensAfter;
    }

    private static string? MergeCompactionMetadata(string? listedJson, string? hookJson)
    {
        if (hookJson is null)
        {
            return listedJson;
        }

        JsonObject hook;
        try
        {
            hook = JsonNode.Parse(hookJson) as JsonObject
                   ?? throw new CompactionFailedException("Compaction hook metadata must be a JSON object", errorType: "compaction.failed");
        }
        catch (System.Text.Json.JsonException exception)
        {
            throw new CompactionFailedException("Compaction hook metadata must be a JSON object", exception, "compaction.failed");
        }

        if (string.IsNullOrWhiteSpace(listedJson))
        {
            return hookJson;
        }

        JsonObject listed;
        try
        {
            listed = JsonNode.Parse(listedJson) as JsonObject
                     ?? throw new CompactionFailedException("Compaction metadata is not a JSON object", errorType: "compaction.failed");
        }
        catch (System.Text.Json.JsonException exception)
        {
            throw new CompactionFailedException("Compaction metadata is not a JSON object", exception, "compaction.failed");
        }

        foreach (var pair in hook)
        {
            listed[pair.Key] = pair.Value?.DeepClone();
        }

        return listed.ToJsonString();
    }

    private static string BuildRecentText(IReadOnlyList<CompactionEntry> entries, long? keepSeq, long compactionSeq)
    {
        if (keepSeq is not { } keep)
        {
            return string.Empty;
        }

        return SessionRecentText.RecentText(entries, keep, compactionSeq);
    }
    private async Task<bool> FailCompactionAsync(
        AgentInstance instance,
        IAgentEventSink? sink,
        long seq,
        CompactionReason reason,
        ModelSettings model,
        string error,
        CompactionPolicy policy,
        TokenUsage spent,
        string? errorType = null,
        string? inputId = null)
    {
        var usage = ReportedUsage(spent);
        var settled = true;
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
                        Usage: usage,
                        At: policy.Clock.GetUtcNow())
                    {
                        ErrorType = errorType,
                        InputId = inputId,
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                settled = false;
                ForgeLog.Error("compaction", $"failed to settle failed compaction row {seq}", exception);
            }
        }

        if (settled)
        {
            sink?.Emit(new AgentCompactionFailed(instance.Id, reason, error)
            {
                ErrorType = errorType,
                InputId = inputId,
                Usage = usage,
            });
        }

        return settled;
    }

    private static TokenUsage? ReportedUsage(TokenUsage usage) => usage == TokenUsage.Empty ? null : usage;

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
                await SettleReservedFailureAsync(pending, "Compaction was interrupted", "compaction.interrupted").ConfigureAwait(false);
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
            await SettleReservedFailureAsync(pending, "Compaction was interrupted", "compaction.interrupted").ConfigureAwait(false);
            RemovePending(pending);
            SettlePending(pending, CompactionStatus.Failed, "Compaction was interrupted", result: null, "compaction.interrupted");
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
            error = "Compaction was interrupted";
            errorType = "compaction.interrupted";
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

    private async Task<CompactionResult?> CompactCoreAsync(
        AgentInstance instance,
        ToolSelection tools,
        IAgentEventSink? sink,
        CompactionTrigger trigger,
        IReadOnlyList<CompactionEntry>? givenEntries,
        CompactionEstimate? givenEstimate,
        CancellationToken ct,
        PendingManualCompaction? pending = null)
    {
        var inputId = pending?.Id;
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

        var state = await EnsureCompactionStateAsync(instance, ct).ConfigureAwait(false);
        var decisionEntries = givenEntries ?? state.Snapshot();
        var decisionEstimate = givenEstimate ?? EstimatePrompt(instance, tools, decisionEntries);
        if (trigger == CompactionTrigger.Auto
            && !Due(
                decisionEntries,
                decisionEstimate,
                policy.Ceiling(instance.Definition.Model),
                instance.Definition.Model))
        {
            return null;
        }

        var reason = trigger == CompactionTrigger.Manual ? CompactionReason.Manual : CompactionReason.Auto;
        var native = IsNativeCompaction(instance.Definition.Model);
        var summaryModel = native ? instance.Definition.Model : SelectCompactionModel(instance.Definition.Model, policy);
        HeldCompaction? held;
        lock (compactionGate)
        {
            heldCompactions.Remove(instance.SessionId, out held);
        }

        CompactionRecord? running = null;
        var settled = false;
        var heldReleased = false;
        var spend = new CompactionSpend(instance);
        try
        {
            running = pending is not null
                ? await MaterializeManualCompactionAsync(instance, state, pending, reason, ct).ConfigureAwait(false)
                : await AppendRunningCompactionAsync(instance, reason, policy, ct).ConfigureAwait(false);

            // Only entries before the execution-boundary sequence belong to this summary snapshot; anything appended after
            // that boundary is a raw tail message the commit preserves after the checkpoint.
            var entries = state.Snapshot().Where(entry => entry.Seq < running.Seq).ToArray();
            var estimate = EstimatePrompt(instance, tools, entries);
            ct.ThrowIfCancellationRequested();
            sink?.Emit(new AgentCompactionStarted(instance.Id, reason) { InputId = inputId });
            var cap = CapFor(summaryModel, policy);
            var budget = trigger == CompactionTrigger.Overflow
                ? Math.Min(cap, (int)Math.Floor(estimate.Total * ShrinkSteps[0]))
                : cap;
            CompactionPayload? payload = null;
            if (held is not null)
            {
                heldReleased = true;
                if (native)
                {
                    ReleaseHeld(held, cancel: true);
                }
                else
                {
                    payload = await TryUsePrecomputedAsync(instance, entries, held, budget, ct).ConfigureAwait(false);
                    if (payload is not null)
                    {
                        spend.Include(payload.Usage);
                    }
                }
            }

            payload ??= native
                ? await CompactNativelyAsync(instance, tools, policy, summaryModel, entries, budget, trigger, spend, sink, ct).ConfigureAwait(false)
                : await SummarizeAsync(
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
                    spend,
                    ct).ConfigureAwait(false);
            payload = payload with { InputId = inputId };
            // Cancellation between the provider finishing and the durable completion is still before the commit: do not
            // apply a checkpoint the caller was told was cancelled. Once CompleteCompactionAsync commits the row it ignores
            // cancellation and finishes applying the checkpoint (see its own contract).
            ct.ThrowIfCancellationRequested();
            var tokensAfter = await CompleteCompactionAsync(
                instance,
                tools,
                sink,
                running.Seq,
                running.At,
                reason,
                summaryModel,
                payload,
                entries,
                estimate.Total,
                onSettled: () =>
                {
                    settled = true;
                    if (pending is not null)
                    {
                        pending.RowSettled = true;
                    }
                }).ConfigureAwait(false);
            return new CompactionResult(estimate.Total, tokensAfter);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            const string error = "Compaction was interrupted";
            if (running is not null && !settled)
            {
                var updated = await FailCompactionAsync(
                        instance,
                        sink,
                        running.Seq,
                        reason,
                        summaryModel,
                        error,
                        policy,
                        spend.Usage,
                        "compaction.interrupted",
                        inputId)
                    .ConfigureAwait(false);
                if (pending is not null && updated)
                {
                    pending.RowSettled = true;
                }
            }

            throw;
        }
        catch (CompactionFailedException exception)
        {
            if (running is not null && !settled)
            {
                var errorType = exception.ErrorType ?? "compaction.failed";
                var updated = await FailCompactionAsync(
                        instance,
                        sink,
                        running.Seq,
                        reason,
                        summaryModel,
                        exception.Message,
                        policy,
                        spend.Usage,
                        errorType,
                        inputId)
                    .ConfigureAwait(false);
                if (pending is not null && updated)
                {
                    pending.RowSettled = true;
                }
            }

            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (running is not null && !settled)
            {
                var updated = await FailCompactionAsync(
                        instance,
                        sink,
                        running.Seq,
                        reason,
                        summaryModel,
                        exception.Message,
                        policy,
                        spend.Usage,
                        "compaction.failed",
                        inputId)
                    .ConfigureAwait(false);
                if (pending is not null && updated)
                {
                    pending.RowSettled = true;
                }
            }

            throw new CompactionFailedException(exception.Message, exception, "compaction.failed");
        }
        finally
        {
            if (held is not null && !heldReleased)
            {
                ReleaseHeld(held, cancel: true);
            }
        }
    }

    private async Task<CompactionRecord> MaterializeManualCompactionAsync(
        AgentInstance instance,
        SessionCompactionState state,
        PendingManualCompaction pending,
        CompactionReason reason,
        CancellationToken ct)
    {
        long? reserved;
        lock (manualCompactionGate)
        {
            reserved = pending.Seq;
        }

        var seq = reserved ?? throw new CompactionFailedException("The manual compaction row was not reserved.");
        var running = new CompactionRecord(
            instance.SessionId,
            seq,
            CompactionStatus.Running,
            reason,
            string.Empty,
            At: pending.CreatedAt)
        {
            InputId = pending.Id,
            InputDelivery = pending.Delivery,
        };
        if (!state.Snapshot().Any(entry => entry.Seq >= seq))
        {
            return running;
        }

        var store = services.Store ?? throw new CompactionFailedException("This agent has no session store to compact.");
        var moved = await store.MoveCompactionAsync(instance.SessionId, seq, running, ct).ConfigureAwait(false);
        running = running with { Seq = moved };
        lock (manualCompactionGate)
        {
            pending.Seq = moved;
        }

        return running;
    }
    private async Task<CompactionPayload> CompactNativelyAsync(
        AgentInstance instance,
        ToolSelection tools,
        CompactionPolicy policy,
        ModelSettings model,
        IReadOnlyList<CompactionEntry> entries,
        int budget,
        CompactionTrigger trigger,
        CompactionSpend spend,
        IAgentEventSink? sink,
        CancellationToken ct)
    {
        if (!entries.Any(static entry => SessionRecentText.MessageToText(entry).Length > 0))
        {
            throw new CompactionFailedException("Nothing to compact yet", errorType: "compaction.unavailable");
        }

        var contextWindow = policy.ContextLimitFor(model);
        var configuredOutput = policy.OutputLimitFor(model);
        var initialMax = CompactionPolicy.FitOutputLimit(contextWindow, configuredOutput, budget, 0);
        var (conversation, supplied) = ApplyCompactionHook(
            instance,
            model,
            trigger,
            budget,
            policy.KeepTokens,
            string.Empty,
            ProjectConversation(instance, tools, entries, model, initialMax));
        if (supplied is not null)
        {
            if (supplied.Usage is { } suppliedUsage && suppliedUsage != TokenUsage.Empty)
            {
                spend.Record(suppliedUsage);
            }

            return new CompactionPayload(
                supplied.Summary,
                supplied.KeepSeq,
                spend.Usage,
                supplied.NativeJson,
                MetadataJson: supplied.MetadataJson);
        }

        var provider = services.Providers(model);
        if (provider is not INativeCompactionProvider nativeProvider)
        {
            throw new CompactionFailedException(
                $"Native compaction is not supported for {model.ProviderId}/{model.Model}",
                errorType: "provider.unsupported-operation");
        }

        var useTrigger = nativeProvider.SupportsNativeCompaction(trigger: true);
        if (!useTrigger && !nativeProvider.SupportsNativeCompaction(trigger: false))
        {
            throw new CompactionFailedException(
                $"Native compaction is not supported for {model.ProviderId}/{model.Model}",
                errorType: "provider.unsupported-operation");
        }

        var includeToolImages = SendsToolImages(model);
        var prepared = ShapeConversation(instance, conversation, model);
        IReadOnlyList<ChatMessage>? retained = null;
        if (useTrigger)
        {
            var local = await SessionHistory
                .LoadLocalMessagesAsync(services.Store!, instance.SessionId, ct)
                .ConfigureAwait(false);
            retained = SessionRecentText.RecentUserMessages(
                local,
                policy.KeepTokens,
                services.Options.ModelInputs?.Invoke(model),
                WireCheck(model));
        }

        var previous = entries.Count > 0 && entries[0].IsCompaction ? entries[0] : null;
        var providerId = provider.Id;
        Action<ChatStreamEvent>? waitEvent = sink is null
            ? null
            : chunk => EmitWait(sink, instance.Id, providerId, chunk, visible: true);
        return await DeliverCoreAsync(
            instance,
            policy,
            model,
            prepared,
            prepared,
            budget,
            budget,
            null,
            asText: false,
            previous,
            trigger,
            async (request, _) =>
            {
                var chat = new ChatRequest(
                    request.System,
                    request.Tools,
                    request.Messages,
                    model with { MaxOutputTokens = request.MaxTokens },
                    new CacheHint(CacheSystemAndTools: true, CacheThroughMessageIndex: null, policy.CacheTtlFor(model)))
                {
                    CacheRoutingKey = instance.CacheState.RoutingKey ?? instance.SessionId,
                    SessionId = instance.SessionId,
                    IncludeToolImages = includeToolImages,
                    NativeRetainedMessages = retained,
                    CallerHandlesRetries = true,
                };
                var result = await nativeProvider.CompactNativelyAsync(chat, useTrigger, waitEvent, ct).ConfigureAwait(false);
                spend.Record(result.Usage);
                return new CompactionPayload(string.Empty, null, result.Usage, result.WindowJson);
            },
            ct).ConfigureAwait(false);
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
        CompactionSpend spend,
        CancellationToken ct)
    {
        var previous = messages.Count > 0 && messages[0].IsCompaction ? messages[0] : null;
        var split = SplitConversation(messages, keep, previousHasRecent: previous?.RecentText.Length > 0);
        if (!split.Found)
        {
            throw new CompactionFailedException("Nothing to compact yet", errorType: "compaction.unavailable");
        }

        var keepSeq = background && !idle ? null : split.KeepSeq;
        var prompt = CompactionPrompts.Build(
            previous is not null,
            policy.CompactionJobs);
        var window = policy.InputWindow(summaryModel);
        var contextWindow = policy.ContextLimitFor(summaryModel);
        var configuredOutput = policy.OutputLimitFor(summaryModel);
        var initialMax = CompactionPolicy.FitOutputLimit(contextWindow, configuredOutput, budget, 0);
        var (conversation, supplied) = ApplyCompactionHook(
            instance,
            summaryModel,
            trigger,
            budget,
            keep,
            prompt,
            ProjectConversation(instance, tools, messages, summaryModel, initialMax));
        if (supplied is not null)
        {
            if (supplied.Usage is { } suppliedUsage && suppliedUsage != TokenUsage.Empty)
            {
                spend.Record(suppliedUsage);
            }

            return new CompactionPayload(
                supplied.Summary,
                supplied.KeepSeq ?? keepSeq,
                spend.Usage,
                supplied.NativeJson,
                MetadataJson: supplied.MetadataJson);
        }

        var prepared = ShapeConversation(instance, conversation, summaryModel);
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
            trigger,
            background,
            sink,
            spend,
            ct).ConfigureAwait(false);
    }

    private static (bool Found, long? KeepSeq) SplitConversation(
        IReadOnlyList<CompactionEntry> messages,
        int keep,
        bool previousHasRecent)
    {
        var entries = SessionRecentText.Group(messages);
        if (entries.Count == 0)
        {
            return (false, null);
        }

        var start = SessionRecentText.OldestToDrop(
            entries.Count,
            index => CompactionTokens.Count(entries[index].Text) + 1,
            keep);
        if (start == 0)
        {
            var latestInput = -1;
            for (var index = entries.Count - 1; index >= 0; index--)
            {
                if (SessionRecentText.IsTaskInput(entries[index].Primary))
                {
                    latestInput = index;
                    break;
                }
            }

            start = latestInput > 0 ? latestInput : previousHasRecent ? 0 : entries.Count;
        }

        return (true, start < entries.Count ? entries[start].Seq : null);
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
        CompactionTrigger trigger,
        bool background,
        IAgentEventSink? sink,
        CompactionSpend spend,
        CancellationToken ct)
    {
        var contextWindow = policy.ContextLimitFor(summaryModel);
        var configuredOutput = policy.OutputLimitFor(summaryModel);
        var credentialId = CredentialIdFor(summaryModel);
        var history = WithoutTail(prepared, messages, keepSeq, summaryModel, credentialId);
        return await DeliverCoreAsync(
            instance,
            policy,
            summaryModel,
            prepared,
            history,
            target,
            fit,
            measured,
            trigger == CompactionTrigger.Overflow,
            previous,
            trigger,
            async (request, size) =>
            {
                var text = await SendCompactionAsync(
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
                    spend,
                    ct).ConfigureAwait(false);
                return new CompactionPayload(text, keepSeq, spend.Usage);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// OpenCode's <c>deliver</c> loop shared by summary and native compaction: send the smallest fitting request, shrink
    /// after a context overflow rejection, resend as text after payload/media rejections, and retry other failures under
    /// the compaction retry policy.
    /// </summary>
    private async Task<CompactionPayload> DeliverCoreAsync(
        AgentInstance instance,
        CompactionPolicy policy,
        ModelSettings model,
        CompactionConversation prepared,
        CompactionConversation history,
        int target,
        int fit,
        CompactionEstimate? measured,
        bool asText,
        CompactionEntry? previous,
        CompactionTrigger trigger,
        Func<CompactionConversation, CompactionEstimate?, Task<CompactionPayload>> send,
        CancellationToken ct)
    {
        var credentialId = CredentialIdFor(model);
        var rejections = 0;
        int? rejected = null;
        var currentTarget = target;
        var currentFit = fit;
        var retry = new CompactionRetryState(instance, policy, model, trigger, services.Options.CompactionRetry);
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
                          ?? FlattenAndDropOldest(history, previous, model, currentTarget, credentialId)
                          ?? (rejections > 0
                              ? null
                              : asText
                                  ? FlattenAndDropOldest(history, previous, model, int.MaxValue, credentialId)
                                  : history);
            if (request is null)
            {
                throw new CompactionFailedException(
                    "The compaction request cannot be reduced further without losing the latest exchange or checkpoint");
            }

            var size = ReferenceEquals(request, prepared) ? measuredNow : null;
            try
            {
                return await send(request, size).ConfigureAwait(false);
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
                    throw new CompactionFailedException("Compaction summary was blocked by the provider", exception, "provider.content-filter");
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
                    if (await retry.DecideAsync(exception, ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    throw new CompactionFailedException(exception.Message, exception, "compaction.failed");
                }

                if (rejections >= ShrinkSteps.Length)
                {
                    throw new CompactionFailedException(exception.Message, exception, "compaction.failed");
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
        long? keepSeq,
        ModelSettings model,
        string? credentialId)
    {
        if (keepSeq is not { } seq)
        {
            return prepared;
        }

        var count = 0;
        foreach (var entry in messages)
        {
            if (entry.Seq >= seq)
            {
                break;
            }

            var (head, tail) = SessionProjection.Project(entry, model, credentialId);
            if (head is not null)
            {
                count++;
            }

            if (tail is not null)
            {
                count++;
            }
        }

        return prepared with { Messages = prepared.Messages.Take(count).ToList() };
    }

    private static int EstimateConversation(CompactionConversation conversation) =>
        CompactionTokens.EstimateRequest(conversation.System, conversation.Tools, conversation.Messages);

    private static CompactionConversation? FlattenAndDropOldest(
        CompactionConversation request,
        CompactionEntry? previous,
        ModelSettings model,
        int target,
        string? credentialId)
    {
        var lead = new List<ChatMessage>();
        var rest = new List<ChatMessage>();
        var previousNative = previous?.Compaction?.NativeJson is { Length: > 0 };
        if (previous is not null)
        {
            if (previousNative)
            {
                // A previous native window stays exactly as the provider made it (OpenCode's native branch); only the
                // messages after its projected window and tail become the transcript exchanges.
                var (head, tail) = SessionProjection.Project(previous, model, credentialId);
                if (head is not null)
                {
                    lead.Add(head);
                }

                if (tail is not null)
                {
                    lead.Add(tail);
                }

                rest.AddRange(request.Messages.Skip(lead.Count));
            }
            else
            {
                lead.Add(SessionProjection.CheckpointMessage(previous.Compaction!, string.Empty));
                rest.AddRange(request.Messages.Skip(1));
            }
        }
        else
        {
            rest.AddRange(request.Messages);
        }

        var recent = previousNative ? string.Empty : previous?.RecentText ?? string.Empty;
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

    private async Task<string> SendCompactionAsync(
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
        CompactionSpend spend,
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
            spend,
            ct).ConfigureAwait(false);
        if (CompactionPrompts.Filled(first))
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
            spend,
            ct).ConfigureAwait(false);
        if (CompactionPrompts.Filled(second))
        {
            return second;
        }

        throw new CompactionFailedException(
            second.Trim().Length > 0
                ? "Compaction summary did not match the required template"
                : "Compaction produced no summary",
            errorType: "compaction.failed");
    }

    private async Task<string> SendOneAsync(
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
        CompactionSpend spend,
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
            CallerHandlesRetries = true,
        };

        var provider = services.Providers(summaryModel);
        var streamed = new StringBuilder();
        string? completedText = null;
        StopReason stop = StopReason.Other;
        await foreach (var chunk in provider.StreamAsync(request, ct).ConfigureAwait(false))
        {
            switch (chunk)
            {
                case BudgetWait:
                case RetryWait:
                    EmitWait(sink, instance.Id, provider.Id, chunk, visible: !background);
                    break;
                case TextDelta delta:
                    streamed.Append(delta.Text);
                    if (!background)
                    {
                        sink?.Emit(new AgentCompactionDelta(instance.Id, delta.Text));
                    }

                    break;
                case MessageCompleted completed:
                    spend.Record(completed.Usage);
                    instance.AddStream(completed.StreamElapsed);
                    stop = completed.Stop;
                    completedText = TextOf(completed.Message);
                    break;
            }
        }

        if (completedText is null)
        {
            throw new CompactionFailedException("Compaction generation failed", errorType: "compaction.failed");
        }

        if (stop == StopReason.ContentFilter)
        {
            throw new CompactionFailedException("Compaction summary was blocked by the provider", errorType: "provider.content-filter");
        }

        if (stop == StopReason.MaxTokens)
        {
            throw new CompactionFailedException("Compaction summary reached the output token limit", errorType: "compaction.failed");
        }

        if (stop == StopReason.Other)
        {
            throw new CompactionFailedException("The provider response ended with an unknown finish reason.", errorType: "compaction.failed");
        }

        return completedText.Length > 0 ? completedText : streamed.ToString();
    }

    private static void EmitWait(
        IAgentEventSink? sink,
        string agentId,
        string providerId,
        ChatStreamEvent chunk,
        bool visible)
    {
        if (!visible || sink is null)
        {
            return;
        }

        switch (chunk)
        {
            case BudgetWait wait:
                sink.Emit(new AgentBudgetWait(agentId, providerId, wait.Wait));
                break;
            case RetryWait retry:
                sink.Emit(new AgentRetryWait(agentId, providerId, retry.Delay, retry.Attempt, retry.Total, retry.Reason));
                break;
        }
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

    /// <summary>Usage spent by one compaction attempt chain; records to the instance once and still totals it for a failed row.</summary>
    private sealed class CompactionSpend(AgentInstance instance)
    {
        public TokenUsage Usage { get; private set; } = TokenUsage.Empty;

        public void Record(TokenUsage usage)
        {
            if (usage == TokenUsage.Empty)
            {
                return;
            }

            Usage += usage;
            instance.AddUsage(usage);
        }

        public void Include(TokenUsage usage)
        {
            if (usage != TokenUsage.Empty)
            {
                Usage += usage;
            }
        }
    }

    private void ReportContext(AgentInstance instance, IAgentEventSink sink, int contextTokens)
    {
        instance.LastReportedContextTokens = contextTokens;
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

    private void ReportContextAsync(AgentInstance instance, ToolSelection tools, IAgentEventSink sink) =>
        ReportContext(instance, sink, EstimateContextTokens(instance, tools));

    /// <summary>
    /// Refreshes the gauge before a model request when appended entries (tool results, steering, interjections, input)
    /// changed the estimated context since the last report. The cumulative usage is unchanged until the request lands,
    /// and remains the cumulative figure every measurement carries.
    /// </summary>
    private void ReportContextEstimateIfChanged(AgentInstance instance, ToolSelection tools, IAgentEventSink sink)
    {
        if (instance.LastReportedContextTokens is not { } reported)
        {
            return;
        }

        if (instance.CompactionState is { } state
            && WaitsForNativeMeasurement(state.Snapshot(), instance.Definition.Model))
        {
            return;
        }

        var estimate = EstimateContextTokens(instance, tools);
        if (estimate != reported)
        {
            ReportContext(instance, sink, estimate);
        }
    }

    private int EstimateContextTokens(AgentInstance instance, ToolSelection tools)
    {
        if (instance.CompactionState is { } state)
        {
            return EstimatePrompt(instance, tools, state.Snapshot()).Total;
        }

        var model = instance.Definition.Model;
        return EstimateMessages(instance, tools, SessionProjection.ToMessages(instance.SnapshotHistory(), model), model);
    }

    private int EstimateMessages(
        AgentInstance instance,
        ToolSelection tools,
        IReadOnlyList<ChatMessage> messages,
        ModelSettings model)
    {
        var stablePrefix = instance.Prompt.StablePrefix;
        long total = CompactionTokens.Count(stablePrefix) + CompactionTokens.EstimateTools(tools.Current().Definitions);
        var shaped = ProviderRequestShaper.AnyNeedShaping(messages)
            ? ProviderRequestShaper.Shape(
                messages,
                services.Options.ModelInputs?.Invoke(model),
                WireCheck(model),
                SendsToolImages(model))
            : messages;
        foreach (var message in shaped)
        {
            total += CompactionTokens.EstimateMessage(message);
        }

        return (int)Math.Min(int.MaxValue, total);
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

    private async Task<IReadOnlyList<CompactionRecord>?> SettleStaleCompactionsAsync(
        AgentInstance instance,
        IAgentEventSink sink,
        CancellationToken ct)
    {
        if (instance.CompactionsSettled || services.Store is not { } store)
        {
            return null;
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
                row with
                {
                    Status = CompactionStatus.Failed,
                    Error = error,
                    ErrorType = "compaction.interrupted",
                    At = CurrentCompaction.Clock.GetUtcNow(),
                },
                CancellationToken.None).ConfigureAwait(false);
            sink.Emit(new AgentCompactionInterrupted(instance.Id, row.Reason, row.InputId));
        }

        return compactions;
    }

    /// <summary>
    /// OpenCode's ModelRetry policy for a compaction call chain: exponential from 2s capped at 10s for ten retries,
    /// jittered 0.8-1.2, Retry-After capped at fifteen minutes, timeouts bounded to three retries, unreachable hosts on
    /// their own one-hour 30s-capped schedule, certificates never retried; the host retry hook can override any decision.
    /// </summary>
    private sealed partial class CompactionRetryState(
        AgentInstance instance,
        CompactionPolicy policy,
        ModelSettings model,
        CompactionTrigger trigger,
        Func<CompactionRetryRequest, CompactionRetryDecision?>? hook)
    {
        private const int MaxRetries = 10;
        private const int MaxTimeoutRetries = 3;
        private const double RetryAfterMaxMs = 15 * 60_000;
        private const double UnreachableWindowMs = 60 * 60_000;
        private const double UnreachableGapMaxMs = 30_000;
        private int attempt = 1;
        private int retries;
        private int unreachableRetries;
        private long? unreachableStartedMs;
        private int timeouts;

        public async Task<bool> DecideAsync(Exception exception, CancellationToken ct)
        {
            if (IsCertificateFailure(exception))
            {
                return false;
            }

            var now = policy.Clock.GetUtcNow();
            var unreachable = IsUnreachable(exception);
            var quota = IsQuota(exception, now);
            var retryable = IsRetryable(exception) && !quota;
            TimeSpan proposed;
            bool defaultRetry;
            if (unreachable)
            {
                var nowMs = now.ToUnixTimeMilliseconds();
                unreachableStartedMs ??= nowMs;
                if (nowMs - unreachableStartedMs.Value >= UnreachableWindowMs)
                {
                    return false;
                }

                var ceiling = Math.Min(2_000d * Math.Pow(2, unreachableRetries), UnreachableGapMaxMs);
                var delayMs = Math.Min(Math.Ceiling(Jitter(ceiling)), UnreachableGapMaxMs);
                proposed = TimeSpan.FromMilliseconds(delayMs);
                unreachableRetries++;
                defaultRetry = retryable;
            }
            else
            {
                if (retries >= MaxRetries)
                {
                    return false;
                }

                var ceiling = retries switch
                {
                    0 => 2_000d,
                    1 => 4_000d,
                    2 => 8_000d,
                    _ => 10_000d,
                };
                var delayMs = Jitter(ceiling);
                if (!quota
                    && exception is ProviderException provider
                    && ProviderErrors.TryGetRetryAfter(provider, out var retryAfter)
                    && retryAfter > TimeSpan.Zero)
                {
                    delayMs = Math.Max(delayMs, Math.Min(retryAfter.TotalMilliseconds, RetryAfterMaxMs));
                }

                proposed = TimeSpan.FromMilliseconds(Math.Ceiling(delayMs));
                retries++;
                if (IsTimeout(exception))
                {
                    timeouts++;
                }

                defaultRetry = retryable && timeouts <= MaxTimeoutRetries;
            }

            attempt++;
            var decision = new CompactionRetryRequest(
                instance.SessionId,
                instance.Id,
                trigger == CompactionTrigger.Manual ? CompactionReason.Manual : CompactionReason.Auto,
                model,
                exception)
            {
                Attempt = attempt,
                Retryable = defaultRetry,
                ProposedDelay = proposed,
            };
            var overridden = hook?.Invoke(decision);
            bool shouldRetry;
            TimeSpan delay;
            if (overridden is null)
            {
                shouldRetry = defaultRetry;
                delay = proposed;
            }
            else if (!overridden.Retry)
            {
                return false;
            }
            else
            {
                shouldRetry = true;
                delay = overridden.Delay >= TimeSpan.Zero ? overridden.Delay : proposed;
            }

            if (!shouldRetry)
            {
                return false;
            }

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, policy.Clock, ct).ConfigureAwait(false);
            }

            return true;
        }

        private static double Jitter(double ceiling) =>
            ceiling * (0.8 + Random.Shared.NextDouble() * 0.4);

        private bool IsQuota(Exception exception, DateTimeOffset now)
        {
            for (var current = exception; current is not null; current = current.InnerException)
            {
                if (current is ProviderException provider && ProviderQuota.Classify(provider, model, now) is not null)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsRetryable(Exception failure) => failure switch
        {
            ProviderException provider when ProviderErrors.TryGetShouldRetry(provider, out var shouldRetry) => shouldRetry,
            ProviderException provider => provider.Retryable,
            OperationCanceledException => false,
            HttpRequestException or IOException or TimeoutException => true,
            _ => false,
        };

        private static bool IsTimeout(Exception exception)
        {
            for (var current = exception; current is not null; current = current.InnerException)
            {
                if (current is TimeoutException)
                {
                    return true;
                }

                if (current is ProviderException provider
                    && (provider.HeaderTimeout
                        || (provider.StatusCode is null
                            && (provider.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                                || provider.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase)))))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsUnreachable(Exception exception)
        {
            for (var current = exception; current is not null; current = current.InnerException)
            {
                if (current is SocketException socket
                    && socket.SocketErrorCode is SocketError.HostNotFound
                        or SocketError.TryAgain
                        or SocketError.NetworkUnreachable
                        or SocketError.HostUnreachable
                        or SocketError.NetworkDown)
                {
                    return true;
                }

                if (current is HttpRequestException http && http.HttpRequestError == HttpRequestError.NameResolutionError)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsCertificateFailure(Exception exception)
        {
            for (var current = exception; current is not null; current = current.InnerException)
            {
                if (current is AuthenticationException)
                {
                    return true;
                }

                if (current is HttpRequestException or ProviderException or IOException
                    && CertificateFailurePattern().IsMatch(current.Message))
                {
                    return true;
                }
            }

            return false;
        }

        [GeneratedRegex(
            "ERR_CERT_|ERR_TLS_CERT_|DEPTH_ZERO_SELF_SIGNED_CERT|SELF_SIGNED_CERT_IN_CHAIN|UNABLE_TO_VERIFY_LEAF_SIGNATURE|"
            + "UNABLE_TO_GET_ISSUER_CERT|CERT_HAS_EXPIRED|CERT_NOT_YET_VALID|CERT_SIGNATURE_FAILURE|CERT_REVOKED|"
            + "HOSTNAME_MISMATCH|UNKNOWN_CA|certificate verify failed|self[ -]signed certificate|remote certificate|"
            + "SSL certificate|certificate (?:has )?(?:expired|invalid)|certificate is not valid",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
        private static partial Regex CertificateFailurePattern();
    }
}
