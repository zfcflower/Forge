using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Forge.Abstractions;
using Forge.Acp.Protocol;
using Forge.Acp.Segments;
using Forge.Logging;

namespace Forge.Acp;

/// <summary>Per-session identity and workspace context for one lightweight <see cref="AcpSessionHandle"/> on a shared <see cref="AcpHost"/>.</summary>
public sealed record AcpSessionHandleOptions
{
    /// <summary>The Forge session id (root session id or sub-agent session id) this handle belongs to.</summary>
    public required string SessionId { get; init; }

    /// <summary>The session's working directory (sent as <c>cwd</c> in <c>session/new</c>, <c>session/resume</c>, or <c>session/load</c>).</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>The workspace branch the session is on; a different branch invalidates stored continuation state.</summary>
    public string? Branch { get; init; }
}

/// <summary>The token usage one ACP prompt reported, as the agent named it; zeroes when it reported none.</summary>
public sealed record AcpPromptUsage(long InputTokens, long OutputTokens, long ThoughtTokens, long CachedReadTokens)
{
    public static AcpPromptUsage None { get; } = new(0, 0, 0, 0);

    /// <summary>The prompt's usage in Forge's own counters: thought tokens are output, cached reads are cache reads.</summary>
    public TokenUsage ToTokenUsage() =>
        new((int)Math.Min(int.MaxValue, InputTokens), (int)Math.Min(int.MaxValue, OutputTokens + ThoughtTokens), (int)Math.Min(int.MaxValue, CachedReadTokens));
}

/// <summary>The assistant text and reported usage of one standalone ACP prompt (the session title call).</summary>
public sealed record AcpCompletion(string Text, AcpPromptUsage Usage);

/// <summary>
/// Unified lightweight session handle on a shared <see cref="AcpHost"/> (serves both root conversations and sub-agents).
/// Owns isolated per-session state: agent session id, working directory, branch, <see cref="AcpSegmentMapper"/>,
/// delta-coalescing delivery queue, per-session <c>promptGate</c>, <c>turnCancellation</c>, config options, approval judge,
/// generation counter, and usage/stop reason. Disposing a handle detaches only this session and never kills the shared host.
/// </summary>
public sealed class AcpSessionHandle : IAsyncDisposable, IAcpTurnHost, IAcpSessionSink
{
    private const int MaxRetainedDeltaCapacity = 16 * 1024;
    private const int MaxQueuedDeliveries = 512;
    private const long MaxQueuedDeliveryChars = 4 * 1024 * 1024;

    private readonly AcpHost host;
    private readonly AcpSessionHandleOptions options;
    private readonly IProviderSessionStore? store;
    private readonly Func<CancellationToken, Task<string?>>? transcriptSummary;
    private readonly AcpSegmentMapper mapper = new();
    private readonly Lock stateGate = new();
    private readonly Lock deliveryGate = new();
    private readonly Queue<AcpDelivery> deliveryQueue = new();
    private readonly StringBuilder pendingDelta = new();
    private readonly Channel<bool> deliverySignal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true, SingleWriter = false });
    private readonly SemaphoreSlim promptGate = new(1, 1);
    private readonly CancellationTokenSource handleLifetime = new();

    private string? agentSessionId;
    private string? registeredRouteSessionId;
    private AcpClient? boundClient;
    private IReadOnlyList<AcpConfigOption> config = [];
    private ApprovalJudge? approval;
    private CancellationTokenSource? turnCancellation;
    private Task<JsonElement>? promptTask;
    private long promptGeneration;
    private long activePromptGeneration;
    private long promptStartedTimestamp;
    private long loggedFirstUpdateGeneration;
    private long pendingDeltaGeneration;
    private bool pendingDeltaIsThinking;
    private bool deliveryCompleted;
    private bool deliveryOverflowed;
    private long queuedDeliveryChars;
    private bool holdsHostOperation;
    private bool holdsHostPromptSlot;
    private int activeStartCount;
    private bool syncPrimitivesDisposed;
    private AcpPromptUsage promptUsage = AcpPromptUsage.None;
    private string promptStopReason = "end_turn";
    private string? primer;
    private int disposed;

    internal AcpSessionHandle(
        AcpHost host,
        AcpSessionHandleOptions options,
        IProviderSessionStore? store,
        Func<CancellationToken, Task<string?>>? transcriptSummary)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.WorkingDirectory);

        this.host = host;
        this.options = options;
        this.store = store;
        this.transcriptSummary = transcriptSummary;

        mapper.SegmentReady = segment => EnqueueDelivery(new AcpDelivery(Volatile.Read(ref promptGeneration), segment, null));
        mapper.TextDeltaReceived = chunk => EnqueueDelta(Volatile.Read(ref promptGeneration), chunk, isThinking: false);
        mapper.ThinkingDeltaReceived = chunk => EnqueueDelta(Volatile.Read(ref promptGeneration), chunk, isThinking: true);
        mapper.UsageUpdated = update => UsageUpdated?.Invoke(update);
        mapper.ConfigUpdated = SetConfig;
    }

    /// <summary>The shared host this handle is attached to.</summary>
    public AcpHost Host => host;

    /// <summary>The Forge session id this handle serves.</summary>
    public string SessionId => options.SessionId;

    /// <summary>The working directory this session passes to the agent.</summary>
    public string WorkingDirectory => options.WorkingDirectory;

    /// <summary>Whether this handle has been disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref disposed) != 0;

    /// <summary>Raised when the agent reports a context occupancy through <c>usage_update</c>, on whichever thread read it.</summary>
    public event Action<AcpUsageUpdate>? UsageUpdated;

    /// <summary>Raised when the session's configuration options changed (a new model, a mode switch), on whichever thread read it.</summary>
    public event Action<IReadOnlyList<AcpConfigOption>>? ConfigChanged;

    /// <summary>The configuration options this session last reported (empty before the session exists).</summary>
    public IReadOnlyList<AcpConfigOption> Config => Volatile.Read(ref config);

    /// <summary>The usage the prompt that just ended reported.</summary>
    public AcpPromptUsage LastPromptUsage => promptUsage;

    /// <summary>The stop reason the prompt that just ended reported, as the agent spelled it.</summary>
    public string LastPromptStopReason => promptStopReason;

    /// <summary>Whether a prompt is currently in flight on this session handle.</summary>
    public bool HasActivePrompt
    {
        get
        {
            lock (stateGate)
            {
                return promptTask is not null;
            }
        }
    }

    /// <summary>The ACP session id inside the agent, or null before the first prompt started one.</summary>
    public string? AgentSessionId => Volatile.Read(ref agentSessionId);

    /// <summary>
    /// Binds the approval delegate one turn uses; disposing the result unbinds it and cancels a permission ask still waiting
    /// on a card, so a card never outlives the turn that asked it.
    /// </summary>
    public IDisposable BindApproval(ApprovalJudge approve)
    {
        ArgumentNullException.ThrowIfNull(approve);
        Volatile.Write(ref approval, approve);
        return new ApprovalBinding(this, approve);
    }

    /// <summary>
    /// Starts one prompt (<c>session/prompt</c>) in the background on the shared host: ensures the host client and this
    /// handle's ACP session exist, applies model/thinking config, and returns once the request is on the wire.
    /// </summary>
    public Task StartPromptAsync(ModelSettings model, string promptText, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(promptText);
        return StartPromptAsync(model, [new TextBlock(promptText)], cancellationToken);
    }

    internal async Task<long> StartPromptAsync(
        ModelSettings model,
        IReadOnlyList<ContentBlock> promptBlocks,
        CancellationToken cancellationToken,
        string? openingPrefix = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(promptBlocks);

        lock (stateGate)
        {
            ThrowIfDisposed();
            activeStartCount++;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, handleLifetime.Token);
            var ct = linked.Token;

            await promptGate.WaitAsync(ct).ConfigureAwait(false);
            var beganOperation = false;
            var acquiredSlot = false;
            AcpClient? started = null;
            try
            {
                ThrowIfDisposed();

                // Every prompt has its own generation: stale deliveries from an earlier prompt are never part of this turn.
                var generation = Interlocked.Increment(ref promptGeneration);
                ClearDeliveries();
                mapper.ResetTurn("A new prompt started.");

                host.BeginOperation();
                beganOperation = true;

                await host.AcquirePromptSlotAsync(ct).ConfigureAwait(false);
                acquiredSlot = true;
                ThrowIfDisposed();

                var totalWatch = Stopwatch.StartNew();
                var stepWatch = Stopwatch.StartNew();
                started = await host.EnsureClientAsync(ct).ConfigureAwait(false);
                var clientMs = stepWatch.ElapsedMilliseconds;
                ThrowIfDisposed();

                stepWatch.Restart();
                var freshSession = await EnsureSessionAsync(started, ct).ConfigureAwait(false);
                var sessionMs = stepWatch.ElapsedMilliseconds;
                ThrowIfDisposed();
                EnsureClientCurrent(started);

                var session = Volatile.Read(ref agentSessionId)
                    ?? throw new AcpRefusalException("The ACP agent did not create a session.");
                stepWatch.Restart();
                await ApplyModelAsync(started, session, model, ct).ConfigureAwait(false);
                var modelMs = stepWatch.ElapsedMilliseconds;
                ThrowIfDisposed();
                EnsureClientCurrent(started);

                var body = ApplyPrimer(promptBlocks, freshSession ? openingPrefix : null);

                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(host.LifetimeToken, handleLifetime.Token);
                lock (stateGate)
                {
                    if (IsDisposed)
                    {
                        cancellation.Dispose();
                        throw new ObjectDisposedException(nameof(AcpSessionHandle));
                    }

                    if (!host.IsCurrentClient(started))
                    {
                        cancellation.Dispose();
                        throw new AcpConnectionClosedException("The ACP agent connection ended before the prompt could start.");
                    }

                    promptUsage = AcpPromptUsage.None;
                    promptStopReason = "end_turn";
                    turnCancellation?.Dispose();
                    turnCancellation = cancellation;
                    Volatile.Write(ref promptStartedTimestamp, Stopwatch.GetTimestamp());
                    Volatile.Write(ref loggedFirstUpdateGeneration, 0);
                }

                ForgeLog.Info("acp", $"{host.ProviderId}: prompt start session={options.SessionId} client={clientMs}ms sessionMs={sessionMs}ms model={modelMs}ms total={totalWatch.ElapsedMilliseconds}ms");

                var pending = started.PromptAsync(session, body, CancellationToken.None);
                var disposedDuringSend = false;
                var clientLostDuringSend = false;
                lock (stateGate)
                {
                    if (IsDisposed)
                    {
                        disposedDuringSend = true;
                    }
                    else if (!host.IsCurrentClient(started))
                    {
                        clientLostDuringSend = true;
                    }
                    else
                    {
                        promptTask = pending;
                        activePromptGeneration = generation;
                        holdsHostOperation = true;
                        holdsHostPromptSlot = true;
                    }
                }

                if (disposedDuringSend)
                {
                    _ = CancelOrphanPromptAsync(started, session);
                    throw new ObjectDisposedException(nameof(AcpSessionHandle));
                }

                if (clientLostDuringSend)
                {
                    ClearSessionForClient(started);
                    throw new AcpConnectionClosedException("The ACP agent connection ended while starting the prompt.");
                }

                beganOperation = false;
                acquiredSlot = false;

                _ = ObservePromptAsync(pending, generation);
                return generation;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (started is not null && !host.IsCurrentClient(started))
                {
                    ClearSessionForClient(started);
                }

                if (acquiredSlot)
                {
                    host.ReleasePromptSlot();
                }

                if (beganOperation)
                {
                    host.EndOperation();
                }

                promptGate.Release();
                if (IsDisposed && exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    throw new ObjectDisposedException(nameof(AcpSessionHandle), exception);
                }

                throw;
            }
        }
        finally
        {
            var disposeSync = false;
            lock (stateGate)
            {
                activeStartCount--;
                if (IsDisposed && activeStartCount == 0 && !syncPrimitivesDisposed)
                {
                    syncPrimitivesDisposed = true;
                    disposeSync = true;
                }
            }

            if (disposeSync)
            {
                promptGate.Dispose();
                handleLifetime.Dispose();
            }
        }
    }

    Task<long> IAcpTurnHost.StartPromptAsync(
        ModelSettings model,
        IReadOnlyList<ContentBlock> promptBlocks,
        CancellationToken cancellationToken,
        string? openingPrefix) =>
        StartPromptAsync(model, promptBlocks, cancellationToken, openingPrefix);

    Task<AcpChannelEvent> IAcpTurnHost.NextEventAsync(CancellationToken cancellationToken) =>
        NextEventAsync(cancellationToken);

    Task IAcpTurnHost.CancelAsync(long? generation) =>
        CancelAsync(generation);

    void IAcpTurnHost.EndPrompt(long? generation) =>
        EndPrompt(generation);

    /// <summary>
    /// Waits for the next committed segment of the prompt in flight. Deliveries of an earlier prompt's generation are skipped.
    /// </summary>
    public async Task<AcpSegment> NextSegmentAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var delivery = await ReadDeliveryAsync(cancellationToken).ConfigureAwait(false);
            if (delivery.Generation != Volatile.Read(ref promptGeneration))
            {
                continue;
            }

            if (delivery.Error is { } error)
            {
                throw error is AcpRefusalException ? error : new AcpRefusalException(error.Message);
            }

            if (delivery.Segment is { } segment)
            {
                return segment;
            }
        }
    }

    /// <summary>
    /// Waits for the next live event (coalesced text/thinking delta or committed segment) of the prompt in flight.
    /// </summary>
    internal async Task<AcpChannelEvent> NextEventAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var delivery = await ReadDeliveryAsync(cancellationToken).ConfigureAwait(false);
            if (delivery.Generation != Volatile.Read(ref promptGeneration))
            {
                continue;
            }

            if (delivery.Error is { } error)
            {
                throw error is AcpRefusalException ? error : new AcpRefusalException(error.Message);
            }

            if (delivery.Segment is { } segment)
            {
                return new AcpChannelEvent(AcpChannelEventKind.Segment, Segment: segment);
            }

            if (delivery.DeltaText is { Length: > 0 } delta)
            {
                return new AcpChannelEvent(
                    delivery.IsThinking ? AcpChannelEventKind.ThinkingDelta : AcpChannelEventKind.TextDelta,
                    DeltaText: delta);
            }
        }
    }

    /// <summary>Releases this handle's prompt gate and host concurrency/operation slots once the turn ends.</summary>
    public void EndPrompt() => EndPrompt(generation: null);

    internal void EndPrompt(long? generation)
    {
        var releaseGate = false;
        var releaseSlot = false;
        var endOperation = false;
        lock (stateGate)
        {
            if (activePromptGeneration != 0 && (generation is null || activePromptGeneration == generation.Value))
            {
                activePromptGeneration = 0;
                promptTask = null;
                turnCancellation?.Dispose();
                turnCancellation = null;
                releaseGate = true;
                if (holdsHostPromptSlot)
                {
                    holdsHostPromptSlot = false;
                    releaseSlot = true;
                }

                if (holdsHostOperation)
                {
                    holdsHostOperation = false;
                    endOperation = true;
                }
            }
        }

        if (releaseSlot)
        {
            host.ReleasePromptSlot();
        }

        if (endOperation)
        {
            host.EndOperation();
        }

        if (releaseGate)
        {
            try
            {
                promptGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>Waits for the result the agent reports for one provider-owned tool call.</summary>
    public async ValueTask<ToolResult> ExecuteAsync(ToolCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        var result = await mapper.WhenResultAsync(call.Id, ct).ConfigureAwait(false);
        return new ToolResult(result.Text, result.IsError) { RunElapsed = result.Elapsed };
    }

    /// <summary>
    /// Cancels the prompt in flight: sends <c>session/cancel</c> and waits up to <see cref="AcpHostOptions.CancelGrace"/>.
    /// On timeout, escalates through <see cref="AcpHost.HandleCancelTimeoutAsync"/> (detaches only this session when the host
    /// is shared; kills the process tree when sole owner).
    /// </summary>
    public Task CancelAsync() => CancelAsync(generation: null);

    internal async Task CancelAsync(long? generation)
    {
        Task<JsonElement>? pending;
        CancellationTokenSource? turn;
        lock (stateGate)
        {
            if (generation is { } expected && activePromptGeneration != expected)
            {
                return;
            }

            pending = promptTask;
            turn = turnCancellation;
        }

        var started = host.CurrentClient;
        turn?.Cancel();
        mapper.FailPending("The turn was cancelled.");

        var session = Volatile.Read(ref agentSessionId);
        if (started is not null && session is { Length: > 0 })
        {
            try
            {
                using var cancel = new CancellationTokenSource(host.Options.CancelGrace);
                await started.CancelAsync(session, cancel.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }

        if (pending is not null)
        {
            try
            {
                await pending.WaitAsync(host.Options.CancelGrace).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
            }
            catch (Exception exception) when (exception is AcpConnectionClosedException or AcpJsonRpcException or OperationCanceledException or IOException)
            {
                return;
            }

            if (started is not null)
            {
                await host.HandleCancelTimeoutAsync(this, started, session).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Detaches and disposes this handle without blocking the caller (UI thread safe).</summary>
    public void Shutdown() => _ = ShutdownAsync();

    private async Task ShutdownAsync()
    {
        try
        {
            await DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"{host.ProviderId}: the ACP session handle '{options.SessionId}' was not released cleanly: {exception.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? turn;
        var releaseSlot = false;
        var endOperation = false;
        var disposeSyncNow = false;
        var closeOperation = false;
        string? closeSession = null;
        AcpClient? closeClient = null;

        lock (stateGate)
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            closeSession = Volatile.Read(ref agentSessionId) ?? registeredRouteSessionId;
            closeClient = boundClient ?? host.CurrentClient;
            if (registeredRouteSessionId is { Length: > 0 } registered)
            {
                if (boundClient is { } currentClient)
                {
                    host.UnregisterRoute(currentClient, registered, this);
                }
                else
                {
                    host.UnregisterRoute(registered, this);
                }

                registeredRouteSessionId = null;
            }

            boundClient = null;
            Volatile.Write(ref agentSessionId, null);
            turn = turnCancellation;
            turnCancellation = null;
            activePromptGeneration = 0;
            promptTask = null;
            if (holdsHostPromptSlot)
            {
                holdsHostPromptSlot = false;
                releaseSlot = true;
            }

            if (holdsHostOperation)
            {
                holdsHostOperation = false;
                endOperation = true;
            }

            if (activeStartCount == 0 && !syncPrimitivesDisposed)
            {
                syncPrimitivesDisposed = true;
                disposeSyncNow = true;
            }

            if (closeSession is { Length: > 0 }
                && closeClient is { IsClosed: false }
                && host.IsCurrentClient(closeClient))
            {
                // Keep the shared host alive while the close request is on the wire; the last handle release may
                // otherwise start reclaiming or killing the host before session/close is sent.
                host.BeginOperation();
                closeOperation = true;
            }
        }

        try
        {
            handleLifetime.Cancel();
            turn?.Cancel();
            turn?.Dispose();

            mapper.SegmentReady = null;
            mapper.TextDeltaReceived = null;
            mapper.ThinkingDeltaReceived = null;
            mapper.UsageUpdated = null;
            mapper.ConfigUpdated = null;
            mapper.FailPending("The ACP session handle was released.");
            CompleteDeliveries();

            if (closeOperation)
            {
                try
                {
                    using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await closeClient!.CloseSessionAsync(closeSession!, closeTimeout.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or IOException or OperationCanceledException or ObjectDisposedException)
                {
                    ForgeLog.Info("acp", $"{host.ProviderId}: ACP session '{options.SessionId}' was not closed: {exception.Message}");
                }
                finally
                {
                    host.EndOperation();
                }
            }
        }
        finally
        {
            if (releaseSlot)
            {
                host.ReleasePromptSlot();
            }

            if (endOperation)
            {
                host.EndOperation();
            }

            host.DetachHandle(this);
            if (disposeSyncNow)
            {
                promptGate.Dispose();
                handleLifetime.Dispose();
            }
        }
    }

    internal void ClearAgentSessionId(string expectedSessionId)
    {
        lock (stateGate)
        {
            if (string.Equals(registeredRouteSessionId, expectedSessionId, StringComparison.Ordinal))
            {
                registeredRouteSessionId = null;
                boundClient = null;
            }

            Interlocked.CompareExchange(ref agentSessionId, null, expectedSessionId);
        }
    }

    void IAcpSessionSink.OnUpdate(JsonElement parameters)
    {
        LogFirstUpdateIfNeeded();
        mapper.OnUpdate(parameters);
    }

    Task IAcpSessionSink.AnswerPermissionAsync(AcpClient client, AcpServerMessage message, AcpRequestId requestId) =>
        AnswerPermissionAsync(client, message, requestId);

    public void OnClientLost(string reason)
    {
        CancellationTokenSource? turn;
        lock (stateGate)
        {
            registeredRouteSessionId = null;
            boundClient = null;
            Volatile.Write(ref agentSessionId, null);
            turn = turnCancellation;
        }

        SetConfig([]);
        turn?.Cancel();
        mapper.FailPending(reason);
    }

    private async Task ObservePromptAsync(Task<JsonElement> pending, long generation)
    {
        try
        {
            var result = await pending.ConfigureAwait(false);
            host.NotePromptSucceeded();
            if (Volatile.Read(ref promptGeneration) != generation)
            {
                return;
            }

            lock (stateGate)
            {
                promptUsage = ReadUsage(result);
                promptStopReason = AcpJson.GetString(result, "stopReason") ?? "end_turn";
            }

            mapper.OnPromptEnded();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (Volatile.Read(ref promptGeneration) != generation)
            {
                return;
            }

            var reason = exception is AcpJsonRpcException rpc
                ? $"The ACP agent refused the prompt ({rpc.Code}): {rpc.Message}"
                : exception.Message;
            ForgeLog.Warn("acp", reason);
            mapper.FailPending(reason);
            EnqueueDelivery(new AcpDelivery(generation, null, exception));
        }
    }

    private async Task<bool> EnsureSessionAsync(AcpClient started, CancellationToken cancellationToken)
    {
        lock (stateGate)
        {
            ThrowIfDisposed();
            if (Volatile.Read(ref agentSessionId) is { Length: > 0 })
            {
                if (ReferenceEquals(boundClient, started) && host.IsCurrentClient(started))
                {
                    return false;
                }

                // Stale session id bound to an older client: drop before resuming or creating on `started`.
                Volatile.Write(ref agentSessionId, null);
                registeredRouteSessionId = null;
                boundClient = null;
            }
        }

        EnsureClientCurrent(started);

        ProviderSession? stored = null;
        if (store is not null)
        {
            try
            {
                stored = await store.GetAsync(options.SessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("acp", $"the stored ACP session state could not be read: {exception.Message}");
            }
        }

        ThrowIfDisposed();
        EnsureClientCurrent(started);
        if (stored is not null && Matches(stored) && !string.IsNullOrWhiteSpace(stored.AgentSessionId))
        {
            if (await TryContinueAsync(started, stored.AgentSessionId, cancellationToken).ConfigureAwait(false))
            {
                RegisterRouteIfAlive(started, stored.AgentSessionId, setAgentSessionId: true);
                await SaveStateAsync().ConfigureAwait(false);
                return false;
            }

            ForgeLog.Info("acp", "the stored ACP session could not be continued; a new agent session replaces it");
        }

        ThrowIfDisposed();
        EnsureClientCurrent(started);
        if (stored is not null)
        {
            await ForgetAsync(cancellationToken).ConfigureAwait(false);
        }

        ThrowIfDisposed();
        EnsureClientCurrent(started);
        await StartNewSessionAsync(started, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> TryContinueAsync(AcpClient started, string session, CancellationToken cancellationToken)
    {
        if (started.SupportsResume)
        {
            RegisterRouteIfAlive(started, session, setAgentSessionId: false);
            try
            {
                var result = await started.ResumeSessionAsync(session, options.WorkingDirectory, cancellationToken).ConfigureAwait(false);
                ThrowIfDisposed();
                EnsureClientCurrent(started);
                AdoptConfig(result);
                return true;
            }
            catch (AcpJsonRpcException exception)
            {
                UnregisterRouteIfPresent(started, session);
                ForgeLog.Info("acp", $"session/resume was refused ({exception.Message}); trying session/load");
            }
            catch
            {
                UnregisterRouteIfPresent(started, session);
                throw;
            }
        }

        if (!started.SupportsLoad)
        {
            return false;
        }

        // Set Discard BEFORE registering the route and sending session/load, and always clear Discard in finally.
        // Replayed frames route exclusively to this handle and are silently dropped without affecting sibling sessions.
        mapper.Discard = true;
        RegisterRouteIfAlive(started, session, setAgentSessionId: false);
        try
        {
            var result = await started.LoadSessionAsync(session, options.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            ThrowIfDisposed();
            EnsureClientCurrent(started);
            AdoptConfig(result);
            return true;
        }
        catch (AcpJsonRpcException exception)
        {
            UnregisterRouteIfPresent(started, session);
            ForgeLog.Info("acp", $"session/load was refused: {exception.Message}");
            return false;
        }
        catch
        {
            UnregisterRouteIfPresent(started, session);
            throw;
        }
        finally
        {
            mapper.Discard = false;
        }
    }

    private async Task StartNewSessionAsync(AcpClient started, CancellationToken cancellationToken)
    {
        string? previous = null;
        lock (stateGate)
        {
            ThrowIfDisposed();
            if (ReferenceEquals(boundClient, started))
            {
                previous = Interlocked.Exchange(ref agentSessionId, null);
                if (registeredRouteSessionId is { Length: > 0 } registered)
                {
                    host.UnregisterRoute(started, registered, this);
                    registeredRouteSessionId = null;
                }

                boundClient = null;
            }
            else if (Volatile.Read(ref agentSessionId) is { Length: > 0 })
            {
                Volatile.Write(ref agentSessionId, null);
                registeredRouteSessionId = null;
                boundClient = null;
            }
        }

        if (previous is { Length: > 0 })
        {
            try
            {
                await started.CloseSessionAsync(previous, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or OperationCanceledException)
            {
                ForgeLog.Info("acp", $"the previous ACP session was not closed: {exception.Message}");
            }
        }

        ThrowIfDisposed();
        EnsureClientCurrent(started);
        SetConfig([]);
        var created = await started.NewSessionAsync(options.WorkingDirectory, cancellationToken).ConfigureAwait(false);
        var id = AcpJson.GetString(created, "sessionId");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new AcpRefusalException("The ACP agent created a session without an id.");
        }

        try
        {
            RegisterRouteIfAlive(started, id, setAgentSessionId: true);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or AcpConnectionClosedException)
        {
            if (!started.IsClosed)
            {
                _ = CloseOrphanSessionAsync(started, id);
            }

            throw;
        }

        AdoptConfig(created);
        ThrowIfDisposed();
        EnsureClientCurrent(started);
        await SaveStateAsync().ConfigureAwait(false);
        ThrowIfDisposed();
        EnsureClientCurrent(started);
        await LoadPrimerAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfDisposed();
        EnsureClientCurrent(started);
    }

    private void RegisterRouteIfAlive(AcpClient started, string session, bool setAgentSessionId)
    {
        lock (stateGate)
        {
            ThrowIfDisposed();
            if (!host.TryRegisterRoute(started, session, this))
            {
                throw new AcpConnectionClosedException("The ACP agent connection ended before the session could be registered.");
            }

            if (registeredRouteSessionId is { Length: > 0 } prior
                && !string.Equals(prior, session, StringComparison.Ordinal)
                && ReferenceEquals(boundClient, started))
            {
                host.UnregisterRoute(started, prior, this);
            }

            boundClient = started;
            registeredRouteSessionId = session;
            if (setAgentSessionId)
            {
                Volatile.Write(ref agentSessionId, session);
            }
        }
    }

    private void UnregisterRouteIfPresent(AcpClient started, string? expectedSession = null)
    {
        lock (stateGate)
        {
            if (ReferenceEquals(boundClient, started)
                && registeredRouteSessionId is { Length: > 0 } current
                && (expectedSession is null || string.Equals(current, expectedSession, StringComparison.Ordinal)))
            {
                host.UnregisterRoute(started, current, this);
                registeredRouteSessionId = null;
            }
        }
    }

    private void ClearSessionForClient(AcpClient staleClient)
    {
        lock (stateGate)
        {
            if (!ReferenceEquals(boundClient, staleClient))
            {
                return;
            }

            if (registeredRouteSessionId is { Length: > 0 } registered)
            {
                host.UnregisterRoute(staleClient, registered, this);
                registeredRouteSessionId = null;
            }

            boundClient = null;
            Volatile.Write(ref agentSessionId, null);
        }
    }

    private void EnsureClientCurrent(AcpClient started)
    {
        if (!host.IsCurrentClient(started))
        {
            ClearSessionForClient(started);
            throw new AcpConnectionClosedException("The ACP agent connection was replaced before the session could commit.");
        }
    }

    private static async Task CloseOrphanSessionAsync(AcpClient started, string sessionId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await started.CloseSessionAsync(sessionId, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            ForgeLog.Info("acp", $"orphan ACP session '{sessionId}' could not be closed: {exception.Message}");
        }
    }

    private async Task CancelOrphanPromptAsync(AcpClient started, string sessionId)
    {
        using var timeout = new CancellationTokenSource(host.Options.CancelGrace);
        try
        {
            await started.CancelAsync(sessionId, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private bool Matches(ProviderSession state)
    {
        if (!string.Equals(state.ProviderId, host.ProviderId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(state.Cwd, AcpPaths.Normalize(options.WorkingDirectory), StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(state.Branch ?? string.Empty, options.Branch ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(state.AgentId ?? string.Empty, host.Options.AgentId ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(state.AgentVersion ?? string.Empty, host.Options.AgentVersion ?? string.Empty, StringComparison.Ordinal);
    }

    private async Task SaveStateAsync()
    {
        if (store is null || Volatile.Read(ref agentSessionId) is not { Length: > 0 } session)
        {
            return;
        }

        try
        {
            await store.SaveAsync(
                    new ProviderSession(
                        options.SessionId,
                        host.ProviderId,
                        session,
                        AcpPaths.Normalize(options.WorkingDirectory),
                        options.Branch,
                        host.Options.AgentId,
                        host.Options.AgentVersion,
                        DateTimeOffset.UtcNow),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"the ACP session state could not be stored: {exception.Message}");
        }
    }

    private async Task ForgetAsync(CancellationToken cancellationToken)
    {
        if (store is null)
        {
            return;
        }

        try
        {
            await store.DeleteAsync(options.SessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            ForgeLog.Warn("acp", $"the void ACP session state could not be dropped: {exception.Message}");
        }
    }

    private async Task LoadPrimerAsync(CancellationToken cancellationToken)
    {
        if (transcriptSummary is null)
        {
            return;
        }

        try
        {
            var summary = await transcriptSummary(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(summary))
            {
                Volatile.Write(ref primer, summary.Trim());
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            ForgeLog.Warn("acp", $"the transcript summary for the new agent session could not be built: {exception.Message}");
        }
    }

    private IReadOnlyList<ContentBlock> ApplyPrimer(IReadOnlyList<ContentBlock> promptBlocks, string? openingPrefix)
    {
        var summary = Volatile.Read(ref primer);
        if (!string.IsNullOrWhiteSpace(summary))
        {
            Volatile.Write(ref primer, null);
        }

        var prefix = !string.IsNullOrWhiteSpace(summary) && !string.IsNullOrWhiteSpace(openingPrefix)
            ? summary + "\n\n" + openingPrefix
            : !string.IsNullOrWhiteSpace(summary)
                ? summary
                : openingPrefix;
        return PrependTextPrefix(promptBlocks, prefix);
    }

    private static IReadOnlyList<ContentBlock> PrependTextPrefix(IReadOnlyList<ContentBlock> promptBlocks, string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return promptBlocks;
        }

        if (promptBlocks.Count == 0)
        {
            return [new TextBlock(prefix)];
        }

        if (promptBlocks[0] is TextBlock first)
        {
            var merged = new ContentBlock[promptBlocks.Count];
            merged[0] = new TextBlock(prefix + "\n\n" + first.Text);
            for (var index = 1; index < promptBlocks.Count; index++)
            {
                merged[index] = promptBlocks[index];
            }

            return merged;
        }

        var prefixed = new ContentBlock[promptBlocks.Count + 1];
        prefixed[0] = new TextBlock(prefix);
        for (var index = 0; index < promptBlocks.Count; index++)
        {
            prefixed[index + 1] = promptBlocks[index];
        }

        return prefixed;
    }

    private void AdoptConfig(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Object
            && (result.TryGetProperty("configOptions", out _) || result.TryGetProperty("models", out _)))
        {
            SetConfig(AcpSessionConfig.ParseSessionResult(result));
        }
    }

    private void SetConfig(IReadOnlyList<AcpConfigOption> updated)
    {
        Volatile.Write(ref config, updated);
        ConfigChanged?.Invoke(updated);
    }

    private async Task ApplyModelAsync(AcpClient started, string session, ModelSettings model, CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref config);
        var updated = await ApplyModelAsync(started, session, model, current, cancellationToken).ConfigureAwait(false);
        if (!ReferenceEquals(updated, current))
        {
            SetConfig(updated);
        }
    }

    internal static async Task<IReadOnlyList<AcpConfigOption>> ApplyModelAsync(
        AcpClient started,
        string session,
        ModelSettings model,
        IReadOnlyList<AcpConfigOption> current,
        CancellationToken cancellationToken)
    {
        var options = current;
        var modelOption = AcpSessionConfig.Find(options, "model");
        if (modelOption is null)
        {
            return options;
        }

        if (!string.IsNullOrWhiteSpace(model.Model))
        {
            if (!HasValue(modelOption, model.Model))
            {
                throw new AcpRefusalException(
                    $"Unknown model '{model.Model}'. Available: {ListValues(modelOption)}.");
            }

            if (!string.Equals(modelOption.CurrentValue, model.Model, StringComparison.Ordinal))
            {
                options = await SetOptionAsync(started, session, modelOption.Id, model.Model, options, cancellationToken).ConfigureAwait(false);
            }
        }

        if (model.Thinking != ThinkingEffort.Off)
        {
            var now = AcpSessionConfig.Find(options, "thought_level");
            var thinking = AcpThinking.ResolveValue(now, model.Thinking);
            if (now is null || thinking is null)
            {
                var requested = AcpThinking.ValueOf(model.Thinking) ?? model.Thinking.ToString().ToLowerInvariant();
                throw new AcpRefusalException(
                    $"Unknown thinking level '{requested}'. Available: {(now is null ? "none" : ListValues(now))}.");
            }

            if (!string.Equals(now.CurrentValue, thinking, StringComparison.Ordinal))
            {
                options = await SetOptionAsync(started, session, now.Id, thinking, options, cancellationToken).ConfigureAwait(false);
            }
        }

        return options;
    }

    private static async Task<IReadOnlyList<AcpConfigOption>> SetOptionAsync(
        AcpClient started,
        string session,
        string configId,
        string value,
        IReadOnlyList<AcpConfigOption> current,
        CancellationToken cancellationToken)
    {
        JsonElement response;
        try
        {
            response = await started.SetConfigOptionAsync(session, configId, value, cancellationToken).ConfigureAwait(false);
        }
        catch (AcpJsonRpcException exception) when (exception.Code == AcpErrorCodes.InvalidParams)
        {
            throw new AcpRefusalException(exception.Message);
        }

        return resultConfig(response, current);

        static IReadOnlyList<AcpConfigOption> resultConfig(JsonElement result, IReadOnlyList<AcpConfigOption> fallback) =>
            result.ValueKind == JsonValueKind.Object && result.TryGetProperty("configOptions", out var reported)
                ? AcpSessionConfig.Parse(reported)
                : fallback;
    }

    private async Task AnswerPermissionAsync(AcpClient client, AcpServerMessage message, AcpRequestId requestId)
    {
        string? optionId = null;
        try
        {
            optionId = await DecidePermissionAsync(message, options.WorkingDirectory, Volatile.Read(ref approval), TurnToken()).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"an ACP permission request could not be decided: {exception.Message}");
        }

        try
        {
            await client.RespondPermissionAsync(requestId, optionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException)
        {
        }
    }

    private static async ValueTask<string?> DecidePermissionAsync(
        AcpServerMessage message,
        string workingDirectory,
        ApprovalJudge? approve,
        CancellationToken turnToken)
    {
        var parameters = message.Params;
        var toolCall = AcpJson.TryGetObject(parameters, "toolCall", out var reported) ? reported : default;
        var kind = AcpJson.GetString(toolCall, "kind") ?? "other";
        var name = AcpJson.GetString(toolCall, "name")
            ?? AcpJson.GetString(toolCall, "title")
            ?? AcpJson.GetString(toolCall, "kind")
            ?? "action";
        var argsJson = AcpJson.GetRawStructured(toolCall, "rawInput") ?? AcpJson.GetRawStructured(toolCall, "args") ?? "{}";
        var explicitPaths = AcpPermissions.PathsOf(toolCall);
        var scope = AcpPermissions.ScopeOf(workingDirectory, toolCall, kind, explicitPaths);
        var sideEffect = kind switch
        {
            "read" or "search" or "fetch" => ToolSideEffect.ReadOnly,
            "execute" => ToolSideEffect.Execute,
            _ => ToolSideEffect.Write,
        };
        var request = new ApprovalRequest(name, argsJson, sideEffect, workingDirectory, scope)
        {
            Source = ToolCallSource.ProviderOwned,
        };

        var allow = approve is not null
            && await approve(request, turnToken).ConfigureAwait(false) == ApprovalDecision.Allow;
        return AcpPermissions.SelectOption(parameters, allow);
    }

    private CancellationToken TurnToken()
    {
        lock (stateGate)
        {
            return turnCancellation?.Token ?? host.LifetimeToken;
        }
    }

    private void EnqueueDelta(long generation, string chunk, bool isThinking)
    {
        lock (deliveryGate)
        {
            if (deliveryCompleted || deliveryOverflowed)
            {
                return;
            }

            if (pendingDelta.Length > 0 && (pendingDeltaGeneration != generation || pendingDeltaIsThinking != isThinking))
            {
                FlushPendingDeltaLocked();
            }

            if (deliveryQueue.Count >= MaxQueuedDeliveries
                || queuedDeliveryChars + pendingDelta.Length + chunk.Length > MaxQueuedDeliveryChars)
            {
                OverflowDeliveriesLocked(Volatile.Read(ref promptGeneration));
            }
            else
            {
                pendingDeltaGeneration = generation;
                pendingDeltaIsThinking = isThinking;
                pendingDelta.Append(chunk);
            }
        }

        deliverySignal.Writer.TryWrite(true);
    }

    private void EnqueueDelivery(AcpDelivery delivery)
    {
        lock (deliveryGate)
        {
            if (deliveryCompleted || deliveryOverflowed)
            {
                return;
            }

            if (pendingDelta.Length > 0)
            {
                FlushPendingDeltaLocked();
            }

            var chars = DeliveryChars(delivery);
            if (deliveryQueue.Count >= MaxQueuedDeliveries
                || queuedDeliveryChars + chars > MaxQueuedDeliveryChars)
            {
                OverflowDeliveriesLocked(Volatile.Read(ref promptGeneration));
            }
            else
            {
                deliveryQueue.Enqueue(delivery);
                queuedDeliveryChars += chars;
            }
        }

        deliverySignal.Writer.TryWrite(true);
    }

    private void OverflowDeliveriesLocked(long generation)
    {
        deliveryQueue.Clear();
        pendingDelta.Clear();
        if (pendingDelta.Capacity > MaxRetainedDeltaCapacity)
        {
            pendingDelta.Capacity = 0;
        }

        deliveryOverflowed = true;
        queuedDeliveryChars = 0;
        var error = new InvalidOperationException("The ACP agent produced more queued updates than the client can hold.");
        deliveryQueue.Enqueue(new AcpDelivery(generation, null, error));
    }

    private static long DeliveryChars(AcpDelivery delivery)
    {
        long chars = delivery.DeltaText?.Length ?? 0;
        chars += delivery.Error?.Message.Length ?? 0;
        if (delivery.Segment is { } segment)
        {
            for (var i = 0; i < segment.Content.Count; i++)
            {
                switch (segment.Content[i])
                {
                    case TextBlock text:
                        chars += text.Text.Length;
                        break;
                    case ThinkingBlock thinking:
                        chars += thinking.Text.Length;
                        break;
                    case ToolCallBlock call:
                        chars += call.Id.Length + call.Name.Length + call.ArgumentsJson.Length;
                        break;
                }
            }
        }

        return chars;
    }

    private void FlushPendingDeltaLocked()
    {
        var text = pendingDelta.ToString();
        pendingDelta.Clear();
        if (pendingDelta.Capacity > MaxRetainedDeltaCapacity)
        {
            pendingDelta.Capacity = 0;
        }

        var delivery = new AcpDelivery(pendingDeltaGeneration, null, null, text, pendingDeltaIsThinking);
        deliveryQueue.Enqueue(delivery);
        queuedDeliveryChars += text.Length;
    }

    private async ValueTask<AcpDelivery> ReadDeliveryAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (deliveryGate)
            {
                if (deliveryQueue.Count > 0)
                {
                    var delivery = deliveryQueue.Dequeue();
                    queuedDeliveryChars = Math.Max(0, queuedDeliveryChars - DeliveryChars(delivery));
                    return delivery;
                }

                if (pendingDelta.Length > 0)
                {
                    var text = pendingDelta.ToString();
                    pendingDelta.Clear();
                    if (pendingDelta.Capacity > MaxRetainedDeltaCapacity)
                    {
                        pendingDelta.Capacity = 0;
                    }

                    return new AcpDelivery(pendingDeltaGeneration, null, null, text, pendingDeltaIsThinking);
                }

                if (deliveryCompleted || deliveryOverflowed)
                {
                    throw new ChannelClosedException();
                }
            }

            await deliverySignal.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void ClearDeliveries()
    {
        lock (deliveryGate)
        {
            deliveryQueue.Clear();
            pendingDelta.Clear();
            deliveryOverflowed = false;
            queuedDeliveryChars = 0;
            if (pendingDelta.Capacity > MaxRetainedDeltaCapacity)
            {
                pendingDelta.Capacity = 0;
            }
        }
    }

    private void CompleteDeliveries()
    {
        lock (deliveryGate)
        {
            deliveryCompleted = true;
            deliveryQueue.Clear();
            pendingDelta.Clear();
            queuedDeliveryChars = 0;
        }

        deliverySignal.Writer.TryComplete();
    }

    private void LogFirstUpdateIfNeeded()
    {
        var currentGeneration = Volatile.Read(ref promptGeneration);
        if (currentGeneration > 0
            && Interlocked.CompareExchange(ref loggedFirstUpdateGeneration, currentGeneration, 0) == 0)
        {
            var startedAt = Volatile.Read(ref promptStartedTimestamp);
            if (startedAt > 0)
            {
                var firstMs = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                ForgeLog.Info("acp", $"{host.ProviderId}: first session/update in {firstMs}ms");
            }
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    internal static AcpPromptUsage ReadUsage(JsonElement result)
    {
        if (!AcpJson.TryGetObject(result, "usage", out var usage))
        {
            return AcpPromptUsage.None;
        }

        return new AcpPromptUsage(
            (long)(AcpJson.GetUInt64(usage, "inputTokens") ?? 0),
            (long)(AcpJson.GetUInt64(usage, "outputTokens") ?? 0),
            (long)(AcpJson.GetUInt64(usage, "thoughtTokens") ?? 0),
            (long)(AcpJson.GetUInt64(usage, "cachedReadTokens") ?? 0));
    }

    private static bool HasValue(AcpConfigOption option, string value)
    {
        foreach (var candidate in option.Values)
        {
            if (string.Equals(candidate.Value, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string ListValues(AcpConfigOption option) =>
        option.Values.Count > 0 ? string.Join(", ", option.Values.Select(static value => value.Value)) : "none";

    private sealed class ApprovalBinding(AcpSessionHandle handle, ApprovalJudge bound) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
            {
                return;
            }

            if (ReferenceEquals(Volatile.Read(ref handle.approval), bound))
            {
                Volatile.Write(ref handle.approval, null);
            }

            lock (handle.stateGate)
            {
                handle.turnCancellation?.Cancel();
            }
        }
    }

    private readonly record struct AcpDelivery(long Generation, AcpSegment? Segment, Exception? Error, string? DeltaText = null, bool IsThinking = false);
}

/// <summary>The ACP registry ids this project knows by name for per-agent environment isolation.</summary>
public static class AcpAgentIds
{
    /// <summary>The official Claude Agent SDK adapter, <c>agentclientprotocol/claude-agent-acp</c>.</summary>
    public const string ClaudeCode = "claude-acp";

    /// <summary>The OpenAI Codex adapter, <c>agentclientprotocol/codex-acp</c>.</summary>
    public const string Codex = "codex-acp";

    /// <summary>Google's Gemini CLI agent.</summary>
    public const string Gemini = "gemini";

    /// <summary>GitHub Copilot CLI.</summary>
    public const string GitHubCopilot = "github-copilot-cli";

    /// <summary>Cursor's agent.</summary>
    public const string Cursor = "cursor";
}

/// <summary>The path normalization the stored session state compares with.</summary>
public static class AcpPaths
{
    /// <summary>
    /// The same normalization <c>OccupancyKey.Compute</c> applies: trimmed, full, without a trailing separator, upper-cased on
    /// Windows. A directory spelled two ways is one directory, and a session continued in another is a different conversation.
    /// </summary>
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }
}

/// <summary>
/// The permission mapping of an ACP action, one implementation shared by the handle and the tests:
/// side effects are <c>execute</c> → Execute and everything else (an unknown kind, <c>switch_mode</c>) → Write; the boundary
/// reads an execution's command line with the shared shell-fragment rules and an edit's <c>locations</c>, and anything whose
/// target cannot be read is outside; the option answered is one the agent itself offered, preferring <c>allow_once</c> and
/// <c>reject_once</c>, and never remembered across calls.
/// </summary>
public static class AcpPermissions
{
    public static IReadOnlyList<string>? PathsOf(JsonElement toolCall)
    {
        List<string>? paths = null;
        if (AcpJson.TryGetArray(toolCall, "locations"u8, out var locations))
        {
            foreach (var location in locations.EnumerateArray())
            {
                if (AcpJson.GetString(location, "path"u8) is { Length: > 0 } path)
                {
                    (paths ??= new List<string>(4)).Add(path);
                }
            }
        }

        if (paths is null
            && (TryGetCommandObject(toolCall, "rawInput"u8, out var input)
                || TryGetCommandObject(toolCall, "args"u8, out input)))
        {
            AddPathProperty(input, "path"u8, ref paths);
            AddPathProperty(input, "file_path"u8, ref paths);
            AddPathProperty(input, "filePath"u8, ref paths);
            AddPathProperty(input, "from"u8, ref paths);
            AddPathProperty(input, "to"u8, ref paths);
        }

        return paths;
    }

    private static void AddPathProperty(JsonElement obj, ReadOnlySpan<byte> propertyName, ref List<string>? paths)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propertyName, out var value))
        {
            return;
        }

        if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } single)
        {
            (paths ??= new List<string>(4)).Add(single);
            return;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } entry)
                {
                    (paths ??= new List<string>(4)).Add(entry);
                }
            }
        }
    }

    public static ToolCallScope ScopeOf(string workspace, JsonElement toolCall, string kind) =>
        ScopeOf(workspace, toolCall, kind, PathsOf(toolCall));

    public static ToolCallScope ScopeOf(string workspace, JsonElement toolCall, string kind, IReadOnlyList<string>? paths)
    {
        if (string.Equals(kind, "execute", StringComparison.Ordinal))
        {
            var command = CommandOf(toolCall);
            if (string.IsNullOrWhiteSpace(command))
            {
                return ToolCallScope.OutsideWorkspace;
            }

            var values = new List<string>(16);
            ToolScopes.AddShellFragments(command, values);
            return values.Count == 0 ? ToolCallScope.InsideWorkspace : CallScope.Of(workspace, values);
        }

        if (paths is { Count: > 0 })
        {
            return CallScope.Of(workspace, paths);
        }

        return ToolCallScope.OutsideWorkspace;
    }

    public static string? SelectOption(JsonElement parameters, bool allow)
    {
        if (!AcpJson.TryGetArray(parameters, "options"u8, out var options))
        {
            return null;
        }

        string? preferred = null;
        string? rejecting = null;
        foreach (var option in options.EnumerateArray())
        {
            var id = AcpJson.GetString(option, "optionId"u8);
            var optionKind = AcpJson.GetString(option, "kind"u8);
            if (id is null || optionKind is null)
            {
                continue;
            }

            if (string.Equals(optionKind, allow ? "allow_once" : "reject_once", StringComparison.Ordinal))
            {
                preferred ??= id;
            }

            if (!allow && optionKind.StartsWith("reject", StringComparison.Ordinal))
            {
                rejecting ??= id;
            }
        }

        return allow ? preferred : preferred ?? rejecting;
    }

    private static string? CommandOf(JsonElement toolCall)
    {
        if (TryGetCommandObject(toolCall, "args"u8, out var args)
            || TryGetCommandObject(toolCall, "rawInput"u8, out args))
        {
            return AcpJson.GetString(args, "CommandLine"u8)
                ?? AcpJson.GetString(args, "command"u8)
                ?? AcpJson.GetString(args, "Command"u8)
                ?? AcpJson.GetString(args, "cmd"u8);
        }

        return null;
    }

    private static bool TryGetCommandObject(JsonElement toolCall, ReadOnlySpan<byte> propertyName, out JsonElement args)
    {
        if (toolCall.ValueKind == JsonValueKind.Object
            && toolCall.TryGetProperty(propertyName, out var element)
            && element.ValueKind == JsonValueKind.Object)
        {
            args = element;
            return true;
        }

        args = default;
        return false;
    }
}
