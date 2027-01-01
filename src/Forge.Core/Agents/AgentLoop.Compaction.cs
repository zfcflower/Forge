using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Core.Providers;
using Forge.Core.Storage;

namespace Forge.Core.Agents;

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
            SettlePending(item, CompactionStatus.Failed, CompactionErrors.InterruptedMessage, result: null, CompactionErrors.Interrupted);
        }

        foreach (var item in held)
        {
            ReleaseHeld(item, cancel: true);
        }

        // Timer tasks dispose their own sources in their finally blocks. manualDrainCancellation stays alive because a
        // queued drain task may read its token after the loop is disposed; the source has no timer or wait handle.
        foreach (var timer in timers)
        {
            CancelTimer(timer.Cancellation);
        }
    }

    /// <summary>Cancels and forgets the background summary held for one evicted child session.</summary>
    internal void CancelHeldCompactionForSession(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        HeldCompaction? held;
        lock (compactionGate)
        {
            if (!heldCompactions.Remove(sessionId, out held))
            {
                return;
            }
        }

        ReleaseHeld(held, cancel: true);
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

        var originalMessages = conversation.Messages;
        var hookMessages = originalMessages;
        if (services.Store is IMediaStore mediaStore)
        {
            hookMessages = [.. ProviderRequestShaper.MaterializeMedia(hookMessages, mediaStore)];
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
            hookMessages,
            conversation.MaxTokens,
            prompt);
        var result = hook(request);
        var system = request.SystemPrompt
                     ?? throw new CompactionFailedException("Compaction hook returned a null system prompt", errorType: "compaction.failed");
        var toolList = request.Tools
                       ?? throw new CompactionFailedException("Compaction hook returned a null tool list", errorType: "compaction.failed");
        var messages = request.Messages
                       ?? throw new CompactionFailedException("Compaction hook returned a null message list", errorType: "compaction.failed");
        var shapedMessages = ReferenceEquals(messages, hookMessages) ? originalMessages : messages.ToList();
        return (
            conversation with { System = system, Tools = toolList, Messages = shapedMessages, MaxTokens = request.MaxTokens },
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
            const string error = CompactionErrors.InterruptedMessage;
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
                        CompactionErrors.Interrupted,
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

        var contextWindow = policy.InputWindow(model);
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
                    MediaStore = services.Store as IMediaStore,
                };
                if (!ProviderMediaHandling.IsMaterializing(nativeProvider) && services.Store is IMediaStore mediaStore)
                {
                    chat = ProviderRequestShaper.MaterializeRequest(chat, ct);
                }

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
        var contextWindow = policy.InputWindow(summaryModel);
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
        var contextWindow = policy.InputWindow(summaryModel);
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
        var exchanges = new List<TranscriptExchange>();
        if (recent.Length > 0)
        {
            exchanges.Add(new TranscriptExchange(recent, null, recent));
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
            var whole = RenderTranscriptGroup(group, CompactionTokens.Transcript.Whole);
            if (whole.Length > 0)
            {
                exchanges.Add(new TranscriptExchange(null, group, whole));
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
        long total = 0;
        for (var index = 0; index < exchanges.Count; index++)
        {
            total += Size(exchanges[index].Current);
        }

        var newest = exchanges.Count - 1;

        // Move exchanges through the degradation levels one level at a time, rendering each exchange at the level it
        // reaches and replacing its previous rendering: keeping every exchange rendered at all five levels at once
        // multiplied a large conversation's text several times over on the LOH.
        for (var levelIndex = 1; levelIndex < CompactionTokens.Transcript.Levels.Length; levelIndex++)
        {
            var level = CompactionTokens.Transcript.Levels[levelIndex];
            for (var index = 0; index < exchanges.Count && total > room; index++)
            {
                var exchange = exchanges[index];
                var candidate = RenderTranscriptExchange(exchange, level);
                if (index == newest && candidate.Length == 0)
                {
                    continue;
                }

                total += Size(candidate) - Size(exchange.Current);
                exchange.Current = candidate;
            }
        }

        if (total > room)
        {
            return null;
        }

        var omitted = 0;
        for (var index = 0; index < exchanges.Count; index++)
        {
            if (exchanges[index].Current.Length == 0)
            {
                omitted++;
            }
        }

        var text = string.Join(
            "\n\n",
            exchanges.Select(static exchange => exchange.Current).Where(static value => value.Length > 0));
        var messages = new List<ChatMessage>(lead.Count + 1);
        messages.AddRange(lead);
        messages.Add(ChatMessage.User(string.Concat(Note(omitted), text)));
        return request with { Tools = [], Messages = messages };
    }

    private static string RenderTranscriptExchange(TranscriptExchange exchange, int level)
    {
        if (exchange.Recent is not null)
        {
            return level == CompactionTokens.Transcript.Omitted ? string.Empty : exchange.Recent;
        }

        return RenderTranscriptGroup(exchange.Messages!, level);
    }

    private static string RenderTranscriptGroup(List<ChatMessage> group, int level) =>
        string.Join(
            "\n",
            group.Select(message => CompactionTokens.FlattenMessage(message, level))
                .Where(static text => text.Length > 0));

    private sealed class TranscriptExchange(string? recent, List<ChatMessage>? messages, string current)
    {
        public string? Recent { get; } = recent;

        public List<ChatMessage>? Messages { get; } = messages;

        public string Current { get; set; } = current;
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
            MediaStore = services.Store as IMediaStore,
        };

        var provider = services.Providers(summaryModel);
        if (!ProviderMediaHandling.IsMaterializing(provider) && services.Store is IMediaStore mediaStore)
        {
            request = ProviderRequestShaper.MaterializeRequest(request, ct);
        }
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

        var settled = await SessionHistory.SettleRunningCompactionsAsync(
                store,
                instance.SessionId,
                ct)
            .ConfigureAwait(false);
        instance.CompactionsSettled = true;
        foreach (var row in settled.Settled)
        {
            sink.Emit(new AgentCompactionInterrupted(instance.Id, row.Reason, row.InputId));
        }

        return settled.Compactions;
    }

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
