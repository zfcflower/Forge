using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Acp.Protocol;
using Forge.Logging;

namespace Forge.Acp;

/// <summary>
/// A request the agent refused or this client could not satisfy as asked (an unknown model or thinking level, an ACP session
/// the agent could not create). The message is shown to the user as is; it never contains a credential.
/// </summary>
public sealed class AcpRefusalException(string message) : Exception(message);

/// <summary>
/// Configuration for one shared process-level <see cref="AcpHost"/> (one ACP provider id).
/// The child process launches in a neutral resident directory while each session passes its own working directory in
/// <c>session/new</c>, <c>session/resume</c>, or <c>session/load</c>.
/// </summary>
public sealed record AcpHostOptions
{
    /// <summary>The connected provider id this host serves.</summary>
    public required string ProviderId { get; init; }

    /// <summary>The executable to start (an installed agent path, <c>npx</c> or <c>uvx</c>).</summary>
    public required string Command { get; init; }

    /// <summary>Arguments passed after the executable.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Extra environment variables for the child; a null value removes one the parent had.</summary>
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>(StringComparer.Ordinal);

    /// <summary>The provider's data directory: injected as the agent's own configuration variable (or under XDG_*).</summary>
    public string? DataDirectory { get; init; }

    /// <summary>The ACP registry entry the provider was installed from, or null for a hand-filled command.</summary>
    public string? AgentId { get; init; }

    /// <summary>The installed version of the agent, or null when unknown.</summary>
    public string? AgentVersion { get; init; }

    /// <summary>The Forge version sent as <c>clientInfo.version</c> in <c>initialize</c>.</summary>
    public string ClientVersion { get; init; } = "0.0.0";

    /// <summary>
    /// Neutral resident working directory for the shared agent process so it never locks a session worktree on Windows.
    /// Falls back to <see cref="DataDirectory"/> (when it exists), user profile, or <see cref="AppContext.BaseDirectory"/>.
    /// </summary>
    public string? HostWorkingDirectory { get; init; }

    /// <summary>How long a cancelled prompt has to answer <c>session/cancel</c> before escalating.</summary>
    public TimeSpan CancelGrace { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Maximum number of concurrent <c>session/prompt</c> requests allowed on this shared connection.
    /// <c>0</c> or negative means unlimited (default); set to <c>1</c> to serialize prompts in FIFO order for agents that
    /// cannot safely handle concurrent prompts on one process.
    /// </summary>
    public int MaxConcurrentPrompts { get; init; }

    /// <summary>Idle grace before stopping the child process when no session handles remain attached.</summary>
    public TimeSpan NoHandleIdleGrace { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Idle grace before stopping the child process when handles remain attached but no turn is running.</summary>
    public TimeSpan IdleWithHandlesGrace { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>Value-equality fingerprint of the launch configuration that binds an <see cref="AcpHost"/> process.</summary>
internal sealed class AcpHostFingerprint : IEquatable<AcpHostFingerprint>
{
    private readonly string command;
    private readonly string[] arguments;
    private readonly KeyValuePair<string, string?>[] environment;
    private readonly string? dataDirectory;
    private readonly string? agentId;
    private readonly string? agentVersion;
    private readonly int maxConcurrentPrompts;
    private readonly int hashCode;

    public AcpHostFingerprint(AcpHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        command = options.Command;
        arguments = options.Arguments.Count == 0 ? [] : [.. options.Arguments];
        environment = options.Environment.Count == 0
            ? []
            : [.. options.Environment.OrderBy(static pair => pair.Key, StringComparer.Ordinal)];
        dataDirectory = options.DataDirectory;
        agentId = options.AgentId;
        agentVersion = options.AgentVersion;
        maxConcurrentPrompts = Math.Max(0, options.MaxConcurrentPrompts);

        var hash = new HashCode();
        hash.Add(command, StringComparer.Ordinal);
        foreach (var argument in arguments)
        {
            hash.Add(argument, StringComparer.Ordinal);
        }

        foreach (var (key, value) in environment)
        {
            hash.Add(key, StringComparer.Ordinal);
            hash.Add(value, StringComparer.Ordinal);
        }

        hash.Add(dataDirectory, StringComparer.Ordinal);
        hash.Add(agentId, StringComparer.Ordinal);
        hash.Add(agentVersion, StringComparer.Ordinal);
        hash.Add(maxConcurrentPrompts);
        hashCode = hash.ToHashCode();
    }

    public bool Equals(AcpHostFingerprint? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null
            || hashCode != other.hashCode
            || maxConcurrentPrompts != other.maxConcurrentPrompts
            || !string.Equals(command, other.command, StringComparison.Ordinal)
            || !string.Equals(dataDirectory, other.dataDirectory, StringComparison.Ordinal)
            || !string.Equals(agentId, other.agentId, StringComparison.Ordinal)
            || !string.Equals(agentVersion, other.agentVersion, StringComparison.Ordinal)
            || arguments.Length != other.arguments.Length
            || environment.Length != other.environment.Length)
        {
            return false;
        }

        for (var i = 0; i < arguments.Length; i++)
        {
            if (!string.Equals(arguments[i], other.arguments[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        for (var i = 0; i < environment.Length; i++)
        {
            if (!string.Equals(environment[i].Key, other.environment[i].Key, StringComparison.Ordinal)
                || !string.Equals(environment[i].Value, other.environment[i].Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is AcpHostFingerprint other && Equals(other);

    public override int GetHashCode() => hashCode;
}

/// <summary>One ACP session sink registered on an <see cref="AcpHost"/> (root handle, sub-agent handle, or temporary session).</summary>
internal interface IAcpSessionSink
{
    void OnUpdate(JsonElement parameters);

    Task AnswerPermissionAsync(AcpClient client, AcpServerMessage message, AcpRequestId requestId);

    void OnClientLost(string reason);
}

/// <summary>
/// Lock-free, zero-allocation hot-path frame router for <c>session/update</c> notifications on the single
/// <see cref="AcpLinePump"/> read thread. Writes (session registration/removal on cold paths) copy-on-write an immutable
/// route array under a lock.
/// </summary>
internal sealed class AcpSessionRouter
{
    private const int LinearScanThreshold = 32;

    private readonly Lock writeGate = new();
    private RouteEntry[] routes = [];
    private FrozenDictionary<string, IAcpSessionSink>? overflow;

    // Single-threaded MRU cache owned exclusively by the read-pump thread; validated by comparing array reference identity
    // against the current immutable snapshot so any concurrent route mutation invalidates the cache immediately.
    private RouteEntry[]? lastRoutesSnapshot;
    private byte[]? lastSessionIdUtf8;
    private IAcpSessionSink? lastSink;

    internal readonly struct RouteEntry(byte[] sessionIdUtf8, string sessionId, IAcpSessionSink sink)
    {
        public readonly byte[] SessionIdUtf8 = sessionIdUtf8;
        public readonly string SessionId = sessionId;
        public readonly IAcpSessionSink Sink = sink;
    }

    /// <summary>Registers or replaces the sink for <paramref name="sessionId"/> (cold path).</summary>
    public void Add(string sessionId, IAcpSessionSink sink)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(sink);
        var utf8 = Encoding.UTF8.GetBytes(sessionId);
        var entry = new RouteEntry(utf8, sessionId, sink);

        lock (writeGate)
        {
            var current = routes;
            for (var i = 0; i < current.Length; i++)
            {
                if (string.Equals(current[i].SessionId, sessionId, StringComparison.Ordinal))
                {
                    var replaced = new RouteEntry[current.Length];
                    Array.Copy(current, replaced, current.Length);
                    replaced[i] = entry;
                    PublishLocked(replaced);
                    return;
                }
            }

            var next = new RouteEntry[current.Length + 1];
            if (current.Length > 0)
            {
                Array.Copy(current, next, current.Length);
            }

            next[current.Length] = entry;
            PublishLocked(next);
        }
    }

    /// <summary>Removes <paramref name="sessionId"/> (only if its sink matches <paramref name="expected"/> when provided).</summary>
    public void Remove(string sessionId, IAcpSessionSink? expected = null)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        lock (writeGate)
        {
            var current = routes;
            var index = -1;
            for (var i = 0; i < current.Length; i++)
            {
                if (string.Equals(current[i].SessionId, sessionId, StringComparison.Ordinal))
                {
                    if (expected is not null && !ReferenceEquals(current[i].Sink, expected))
                    {
                        return;
                    }

                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                return;
            }

            if (current.Length == 1)
            {
                PublishLocked([]);
                return;
            }

            var next = new RouteEntry[current.Length - 1];
            if (index > 0)
            {
                Array.Copy(current, 0, next, 0, index);
            }

            if (index < current.Length - 1)
            {
                Array.Copy(current, index + 1, next, index, current.Length - index - 1);
            }

            PublishLocked(next);
        }
    }

    /// <summary>Drops all registered routes (called when the underlying client ends or is disposed).</summary>
    public void Clear()
    {
        lock (writeGate)
        {
            if (routes.Length == 0)
            {
                return;
            }

            PublishLocked([]);
        }
    }

    /// <summary>
    /// Hot-path dispatch for <c>session/update</c> on the single read-pump thread: zero locks, zero per-frame allocations.
    /// </summary>
    public bool TryDispatchUpdate(JsonElement parameters)
    {
        var current = Volatile.Read(ref routes);
        if (current.Length == 0)
        {
            return false;
        }

        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!parameters.TryGetProperty("sessionId"u8, out var sessionElement))
        {
            if (current.Length == 1)
            {
                current[0].Sink.OnUpdate(parameters);
                return true;
            }

            return false;
        }

        if (sessionElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        // Fast path 1: single-threaded MRU hit on consecutive frames of the same session (O(1), 0 B/frame).
        if (ReferenceEquals(lastRoutesSnapshot, current))
        {
            var cachedSink = lastSink;
            if (cachedSink is not null && sessionElement.ValueEquals(lastSessionIdUtf8))
            {
                cachedSink.OnUpdate(parameters);
                return true;
            }
        }
        else
        {
            lastRoutesSnapshot = current;
            lastSessionIdUtf8 = null;
            lastSink = null;
        }

        // Fast path 2: cache-friendly linear scan over contiguous small array (<= 32 routes, 0 B/frame).
        if (current.Length <= LinearScanThreshold)
        {
            for (var i = 0; i < current.Length; i++)
            {
                ref readonly var entry = ref current[i];
                if (sessionElement.ValueEquals(entry.SessionIdUtf8))
                {
                    lastSessionIdUtf8 = entry.SessionIdUtf8;
                    lastSink = entry.Sink;
                    entry.Sink.OnUpdate(parameters);
                    return true;
                }
            }

            return false;
        }

        // Overflow path (> 32 routes): FrozenDictionary alternate span lookup with stackalloc decode (0 B/frame for typical ids).
        return TryDispatchOverflow(sessionElement, parameters);
    }

    /// <summary>Cold-path exact lookup by decoded session id (used by <c>session/request_permission</c>).</summary>
    public bool TryGetSink(string? sessionId, out IAcpSessionSink sink)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            sink = null!;
            return false;
        }

        var map = Volatile.Read(ref overflow);
        if (map is not null)
        {
            return map.TryGetValue(sessionId, out sink!);
        }

        var current = Volatile.Read(ref routes);
        for (var i = 0; i < current.Length; i++)
        {
            ref readonly var entry = ref current[i];
            if (string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
            {
                sink = entry.Sink;
                return true;
            }
        }

        sink = null!;
        return false;
    }

    private bool TryDispatchOverflow(JsonElement sessionElement, JsonElement parameters)
    {
        var map = Volatile.Read(ref overflow);
        if (map is null)
        {
            return false;
        }

        var raw = JsonMarshal.GetRawUtf8Value(sessionElement);
        if (raw.Length >= 2 && raw[0] == (byte)'"' && raw[^1] == (byte)'"')
        {
            var inner = raw[1..^1];
            if (inner.IndexOf((byte)'\\') < 0 && inner.Length <= 128)
            {
                Span<char> chars = stackalloc char[128];
                var written = Encoding.UTF8.GetChars(inner, chars);
                var lookup = map.GetAlternateLookup<ReadOnlySpan<char>>();
                if (lookup.TryGetValue(chars[..written], out var fastSink))
                {
                    fastSink.OnUpdate(parameters);
                    return true;
                }

                return false;
            }
        }

        if (sessionElement.GetString() is { } decoded && map.TryGetValue(decoded, out var sink))
        {
            sink.OnUpdate(parameters);
            return true;
        }

        return false;
    }

    private void PublishLocked(RouteEntry[] next)
    {
        if (next.Length > LinearScanThreshold)
        {
            var dict = new Dictionary<string, IAcpSessionSink>(next.Length, StringComparer.Ordinal);
            for (var i = 0; i < next.Length; i++)
            {
                dict[next[i].SessionId] = next[i].Sink;
            }

            Volatile.Write(ref overflow, dict.ToFrozenDictionary(StringComparer.Ordinal));
        }
        else
        {
            Volatile.Write(ref overflow, null);
        }

        Volatile.Write(ref routes, next);
    }
}

/// <summary>
/// Strict FIFO async concurrency gate for <c>session/prompt</c> requests on a shared <see cref="AcpHost"/>.
/// Zero-overhead no-op when <c>maxConcurrent &lt;= 0</c> (unlimited).
/// </summary>
internal sealed class AcpPromptConcurrencyGate : IDisposable
{
    private readonly int maxConcurrent;
    private readonly Lock gate = new();
    private readonly Queue<Waiter> waiters = new();
    private int inFlight;
    private bool disposed;

    public AcpPromptConcurrencyGate(int maxConcurrent) => this.maxConcurrent = maxConcurrent;

    public ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        if (maxConcurrent <= 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        Waiter waiter;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (inFlight < maxConcurrent && waiters.Count == 0)
            {
                inFlight++;
                return ValueTask.CompletedTask;
            }

            waiter = new Waiter(this);
            waiters.Enqueue(waiter);
        }

        waiter.RegisterCancellation(cancellationToken);
        return new ValueTask(waiter.Task);
    }

    public void Release()
    {
        if (maxConcurrent <= 0)
        {
            return;
        }

        Waiter? next = null;
        lock (gate)
        {
            while (waiters.Count > 0)
            {
                var candidate = waiters.Dequeue();
                if (candidate.TryGrant())
                {
                    next = candidate;
                    break;
                }
            }

            if (next is null && inFlight > 0)
            {
                inFlight--;
            }
        }

        next?.CompleteGranted();
    }

    public void Dispose()
    {
        List<Waiter>? toCancel = null;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            if (waiters.Count > 0)
            {
                toCancel = [.. waiters];
                waiters.Clear();
            }
        }

        if (toCancel is not null)
        {
            foreach (var waiter in toCancel)
            {
                waiter.FailDisposed();
            }
        }
    }

    private sealed class Waiter(AcpPromptConcurrencyGate owner)
    {
        private readonly TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration registration;
        private int state; // 0 = waiting, 1 = granted, 2 = cancelled/disposed

        public Task Task => tcs.Task;

        public void RegisterCancellation(CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled)
            {
                return;
            }

            registration = cancellationToken.Register(
                static s => ((Waiter)s!).OnCancelled(),
                this);
        }

        public bool TryGrant() => Interlocked.CompareExchange(ref state, 1, 0) == 0;

        public void CompleteGranted()
        {
            registration.Dispose();
            tcs.TrySetResult();
        }

        public void FailDisposed()
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
            {
                registration.Dispose();
                tcs.TrySetException(new ObjectDisposedException(nameof(AcpHost)));
            }
        }

        private void OnCancelled()
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
            {
                registration.Dispose();
                tcs.TrySetCanceled();
            }
            else if (Volatile.Read(ref state) == 1)
            {
                // Granted right as cancellation raced; keep the granted result intact so the caller owns the slot and releases it.
                _ = owner;
            }
        }
    }
}

/// <summary>
/// Process-level shared ACP host for one provider id: owns at most one lazily started child <see cref="AcpClient"/>,
/// multiplexes root sessions, sub-agent sessions, probes, title completions, and authentication over that single connection
/// with lock-free zero-allocation <c>session/update</c> routing, tiered idle reclamation, rolling retirement on config/auth
/// changes, and two-level cancellation escalation.
/// </summary>
public sealed class AcpHost : IAsyncDisposable
{
    private static readonly TimeSpan DisposeGrace = TimeSpan.FromSeconds(5);
    private const int UnresponsiveCancelThreshold = 3;

    private readonly AcpHostOptions options;
    private readonly AcpHostFingerprint fingerprint;
    private readonly Func<Action<AcpServerMessage>, CancellationToken, Task<AcpClient>>? connect;
    private readonly Action<AcpHost>? onReclaimed;
    private readonly AcpSessionRouter router = new();
    private readonly AcpPromptConcurrencyGate promptConcurrencyGate;
    private readonly Lock stateGate = new();
    private readonly SemaphoreSlim clientGate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly HashSet<AcpSessionHandle> handles = new(ReferenceEqualityComparer.Instance);
    private readonly Timer idleTimer;

    private AcpClient? client;
    private IReadOnlyList<AcpAuthMethod> authMethods = [];
    private int activeOperations;
    private long idleVersion;
    private int consecutiveCancelTimeouts;
    private int retiring;
    private int disposed;

    public AcpHost(AcpHostOptions options)
        : this(options, connect: null, onReclaimed: null)
    {
    }

    internal AcpHost(
        AcpHostOptions options,
        Func<Action<AcpServerMessage>, CancellationToken, Task<AcpClient>>? connect,
        Action<AcpHost>? onReclaimed = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ProviderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Command);
        this.options = options;
        fingerprint = new AcpHostFingerprint(options);
        this.connect = connect;
        this.onReclaimed = onReclaimed;
        promptConcurrencyGate = new AcpPromptConcurrencyGate(options.MaxConcurrentPrompts);
        idleTimer = new Timer(OnIdleTimerFired, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public string ProviderId => options.ProviderId;

    public string Command => options.Command;

    public AcpHostOptions Options => options;

    internal AcpHostFingerprint Fingerprint => fingerprint;

    internal CancellationToken LifetimeToken => lifetime.Token;

    public IReadOnlyList<AcpAuthMethod> AuthMethods => Volatile.Read(ref authMethods);

    public bool IsRetiring => Volatile.Read(ref retiring) != 0;

    public bool IsDisposed => Volatile.Read(ref disposed) != 0;

    internal bool HasRunningClient
    {
        get
        {
            lock (stateGate)
            {
                return client is { IsClosed: false };
            }
        }
    }

    internal int HandleCount
    {
        get
        {
            lock (stateGate)
            {
                return handles.Count;
            }
        }
    }

    /// <summary>Opens a lightweight session handle attached to this host.</summary>
    public AcpSessionHandle OpenSession(
        AcpSessionHandleOptions sessionOptions,
        IProviderSessionStore? store = null,
        Func<CancellationToken, Task<string?>>? transcriptSummary = null)
    {
        ArgumentNullException.ThrowIfNull(sessionOptions);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (IsRetiring)
        {
            throw new InvalidOperationException($"The ACP host for '{options.ProviderId}' is retiring and cannot accept new sessions.");
        }

        var handle = new AcpSessionHandle(this, sessionOptions, store, transcriptSummary);
        lock (stateGate)
        {
            if (IsDisposed || IsRetiring)
            {
                throw new InvalidOperationException($"The ACP host for '{options.ProviderId}' is no longer accepting sessions.");
            }

            handles.Add(handle);
            idleVersion++;
            ArmIdleTimerLocked();
        }

        return handle;
    }

    /// <summary>
    /// Probes the agent's <c>configOptions</c> on a fresh temporary ACP session over this shared host without touching any
    /// conversation handle or <c>provider_sessions</c>.
    /// </summary>
    public async Task<IReadOnlyList<AcpConfigOption>> ProbeAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ThrowIfDisposed();
        BeginOperation();
        try
        {
            var started = await EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            var created = await started.NewSessionAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
            var id = AcpJson.GetString(created, "sessionId");
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new AcpRefusalException("The ACP agent created a session without an id.");
            }

            var parsed = AcpSessionConfig.ParseSessionResult(created);
            try
            {
                await started.CloseSessionAsync(id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or OperationCanceledException or IOException or ObjectDisposedException)
            {
                ForgeLog.Info("acp", $"the probe session was not closed: {exception.Message}");
            }

            return parsed;
        }
        finally
        {
            EndOperation();
        }
    }

    /// <summary>Sends the agent's <c>authenticate</c> request for one advertised method.</summary>
    public async Task<JsonElement> AuthenticateAsync(string methodId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(methodId);
        ThrowIfDisposed();
        BeginOperation();
        try
        {
            var started = await EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            return await started.AuthenticateAsync(methodId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndOperation();
        }
    }

    /// <summary>
    /// Runs one standalone text prompt on a fresh temporary ACP session of this shared host (e.g., hidden session title
    /// generation). Updates route only to this temporary sink, permission requests are always rejected without a card, and
    /// the temporary session is always unregistered and closed in <c>finally</c>.
    /// </summary>
    public async Task<AcpCompletion> CompleteAsync(
        string workingDirectory,
        ModelSettings model,
        string promptText,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(promptText);
        ThrowIfDisposed();

        BeginOperation();
        var holdsConcurrencySlot = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            var ct = linked.Token;

            await promptConcurrencyGate.WaitAsync(ct).ConfigureAwait(false);
            holdsConcurrencySlot = true;

            var started = await EnsureClientAsync(ct).ConfigureAwait(false);
            var created = await started.NewSessionAsync(workingDirectory, ct).ConfigureAwait(false);
            var session = AcpJson.GetString(created, "sessionId");
            if (string.IsNullOrWhiteSpace(session))
            {
                throw new AcpRefusalException("The ACP agent created a session without an id.");
            }

            var temporary = new TemporarySessionSink();
            router.Add(session, temporary);
            try
            {
                try
                {
                    await AcpSessionHandle.ApplyModelAsync(started, session, model, AcpSessionConfig.ParseSessionResult(created), ct).ConfigureAwait(false);
                }
                catch (AcpRefusalException exception)
                {
                    ForgeLog.Info("acp", $"the temporary ACP session keeps its default model: {exception.Message}");
                }

                JsonElement result;
                try
                {
                    result = await started.PromptAsync(session, promptText, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    await TryCancelTemporaryAsync(started, session).ConfigureAwait(false);
                    throw;
                }

                NotePromptSucceeded();
                return new AcpCompletion(temporary.Text, AcpSessionHandle.ReadUsage(result));
            }
            finally
            {
                router.Remove(session, temporary);
                try
                {
                    await started.CloseSessionAsync(session, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or OperationCanceledException or IOException or ObjectDisposedException)
                {
                    ForgeLog.Info("acp", $"the temporary ACP session was not closed: {exception.Message}");
                }
            }
        }
        finally
        {
            if (holdsConcurrencySlot)
            {
                promptConcurrencyGate.Release();
            }

            EndOperation();
        }
    }

    /// <summary>Marks this host retiring: stops accepting new sessions and disposes as soon as active operations drain.</summary>
    internal void Retire()
    {
        if (Interlocked.Exchange(ref retiring, 1) != 0)
        {
            return;
        }

        var disposeNow = false;
        lock (stateGate)
        {
            idleVersion++;
            DisableIdleTimerLocked();
            if (activeOperations == 0)
            {
                disposeNow = true;
            }
        }

        if (disposeNow)
        {
            Shutdown();
        }
    }

    internal void DetachHandle(AcpSessionHandle handle)
    {
        var disposeNow = false;
        lock (stateGate)
        {
            handles.Remove(handle);
            idleVersion++;
            if (IsRetiring && activeOperations == 0)
            {
                disposeNow = true;
                DisableIdleTimerLocked();
            }
            else
            {
                ArmIdleTimerLocked();
            }
        }

        if (disposeNow)
        {
            Shutdown();
        }
    }

    internal void BeginOperation()
    {
        lock (stateGate)
        {
            activeOperations++;
            idleVersion++;
            DisableIdleTimerLocked();
        }
    }

    internal void EndOperation()
    {
        var disposeNow = false;
        var reclaimImmediately = false;
        long reclaimVersion = 0;

        lock (stateGate)
        {
            if (activeOperations > 0)
            {
                activeOperations--;
            }

            if (activeOperations == 0)
            {
                idleVersion++;
                if (IsRetiring)
                {
                    disposeNow = true;
                    DisableIdleTimerLocked();
                }
                else if (client is not null && !IsDisposed)
                {
                    var grace = handles.Count == 0 ? options.NoHandleIdleGrace : options.IdleWithHandlesGrace;
                    if (grace == TimeSpan.Zero)
                    {
                        reclaimImmediately = true;
                        reclaimVersion = idleVersion;
                        DisableIdleTimerLocked();
                    }
                    else
                    {
                        ArmIdleTimerLocked();
                    }
                }
            }
        }

        if (disposeNow)
        {
            Shutdown();
        }
        else if (reclaimImmediately)
        {
            _ = ReclaimIfIdleAsync(reclaimVersion);
        }
    }

    internal ValueTask AcquirePromptSlotAsync(CancellationToken cancellationToken) =>
        promptConcurrencyGate.WaitAsync(cancellationToken);

    internal void ReleasePromptSlot() => promptConcurrencyGate.Release();

    internal bool IsCurrentClient(AcpClient expectedClient)
    {
        lock (stateGate)
        {
            return ReferenceEquals(client, expectedClient) && !expectedClient.IsClosed;
        }
    }

    internal bool TryRegisterRoute(AcpClient expectedClient, string agentSessionId, IAcpSessionSink sink)
    {
        lock (stateGate)
        {
            if (!ReferenceEquals(client, expectedClient) || expectedClient.IsClosed)
            {
                return false;
            }

            router.Add(agentSessionId, sink);
            return true;
        }
    }

    internal void UnregisterRoute(AcpClient expectedClient, string agentSessionId, IAcpSessionSink sink)
    {
        lock (stateGate)
        {
            if (ReferenceEquals(client, expectedClient))
            {
                router.Remove(agentSessionId, sink);
            }
        }
    }

    internal void UnregisterRoute(string agentSessionId, IAcpSessionSink sink) => router.Remove(agentSessionId, sink);

    internal void NotePromptSucceeded() => Volatile.Write(ref consecutiveCancelTimeouts, 0);

    internal AcpClient? CurrentClient
    {
        get
        {
            lock (stateGate)
            {
                return client;
            }
        }
    }

    internal async Task<AcpClient> EnsureClientAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        var ct = linked.Token;

        await clientGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            lock (stateGate)
            {
                if (client is { IsClosed: false } existing)
                {
                    return existing;
                }
            }

            await KillClientLockedAsync(expectedClient: null, reason: "The ACP agent connection ended.").ConfigureAwait(false);
            var environment = ChildEnvironment(options);
            var hostWorkingDirectory = ResolveHostWorkingDirectory(options.DataDirectory, options.HostWorkingDirectory);
            var started = await (connect is null
                    ? AcpClient.StartAsync(
                        options.Command,
                        options.Arguments,
                        hostWorkingDirectory,
                        environment,
                        options.ClientVersion,
                        OnMessage,
                        ct)
                    : connect(OnMessage, ct))
                .ConfigureAwait(false);
            Volatile.Write(ref authMethods, started.AuthMethods);

            var disposeStarted = false;
            lock (stateGate)
            {
                if (IsDisposed)
                {
                    disposeStarted = true;
                }
                else
                {
                    client = started;
                    idleVersion++;
                    if (activeOperations == 0)
                    {
                        ArmIdleTimerLocked();
                    }
                }
            }

            if (disposeStarted)
            {
                await started.DisposeAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(AcpHost));
            }

            _ = ObserveClientClosedAsync(started);
            return started;
        }
        finally
        {
            ReleaseClientGateQuietly();
        }
    }

    /// <summary>
    /// Two-level cancel escalation: if other sessions share this host, detach and close only the stalled session;
    /// if this handle is the sole session on the host, kill the process tree.
    /// </summary>
    internal async Task HandleCancelTimeoutAsync(AcpSessionHandle stalledHandle, AcpClient started, string? sessionId)
    {
        bool shared;
        lock (stateGate)
        {
            shared = activeOperations > 1 || HasOtherHandleLocked(stalledHandle);
        }

        if (shared)
        {
            ForgeLog.Warn("acp", $"{options.ProviderId}: session '{stalledHandle.SessionId}' did not stop after session/cancel; detaching session without killing shared host");
            if (sessionId is { Length: > 0 })
            {
                router.Remove(sessionId, stalledHandle);
                stalledHandle.ClearAgentSessionId(sessionId);
                try
                {
                    using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await started.CloseSessionAsync(sessionId, closeTimeout.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or IOException or ObjectDisposedException or OperationCanceledException)
                {
                    ForgeLog.Info("acp", $"{options.ProviderId}: detached session '{sessionId}' could not be closed: {exception.Message}");
                }
            }

            if (Interlocked.Increment(ref consecutiveCancelTimeouts) >= UnresponsiveCancelThreshold)
            {
                ForgeLog.Warn("acp", $"{options.ProviderId}: {UnresponsiveCancelThreshold} consecutive cancel timeouts on shared host; retiring host for rolling replacement");
                Retire();
            }

            return;
        }

        ForgeLog.Warn("acp", $"{options.ProviderId}: the ACP agent did not stop after session/cancel; its process tree is killed");
        await KillClientAsync(started, "The ACP agent did not stop after session/cancel; its process tree was killed.").ConfigureAwait(false);
    }

    private bool HasOtherHandleLocked(AcpSessionHandle candidate)
    {
        foreach (var handle in handles)
        {
            if (!ReferenceEquals(handle, candidate))
            {
                return true;
            }
        }

        return false;
    }

    internal void OnMessage(AcpServerMessage message)
    {
        switch (message.Method)
        {
            case "session/update":
                router.TryDispatchUpdate(message.Params);
                return;

            case "session/request_permission":
                if (message.RequestId is { } id)
                {
                    var permissionSession = AcpJson.GetString(message.Params, "sessionId"u8);
                    var started = CurrentClient;
                    if (started is null)
                    {
                        return;
                    }

                    if (permissionSession is { Length: > 0 } && router.TryGetSink(permissionSession, out var sink))
                    {
                        _ = sink.AnswerPermissionAsync(started, message, id);
                    }
                    else
                    {
                        ForgeLog.Warn(
                            "acp",
                            $"{options.ProviderId}: rejected session/request_permission for unknown or missing sessionId '{permissionSession ?? "<missing>"}' with cancelled");
                        _ = RespondCancelledPermissionAsync(started, id);
                    }
                }

                return;

            default:
                if (message.RequestId is { } requestId && CurrentClient is { } current)
                {
                    _ = RespondUnsupportedAsync(current, message.Method, requestId);
                }

                return;
        }
    }

    private async Task ObserveClientClosedAsync(AcpClient watched)
    {
        try
        {
            await watched.Completion.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"{options.ProviderId}: error observing ACP client completion: {exception.Message}");
        }

        if (!ReferenceEquals(CurrentClient, watched))
        {
            return;
        }

        // Serialize client teardown/route cleanup/handle notification with EnsureClientAsync under clientGate so a late
        // disconnect notification from an old client can never clear routes or state belonging to a newly created client.
        try
        {
            await clientGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            var reason = watched.ClosedError?.Message ?? "The ACP agent connection ended.";
            await KillClientLockedAsync(expectedClient: watched, reason).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"{options.ProviderId}: cleaning up closed ACP client failed: {exception.Message}");
        }
        finally
        {
            ReleaseClientGateQuietly();
        }
    }

    internal async Task KillClientAsync(AcpClient? expectedClient, string reason)
    {
        try
        {
            await clientGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            await KillClientLockedAsync(expectedClient, reason).ConfigureAwait(false);
        }
        finally
        {
            ReleaseClientGateQuietly();
        }
    }

    private async Task KillClientLockedAsync(AcpClient? expectedClient, string reason)
    {
        AcpClient? current;
        AcpSessionHandle[] snapshot;
        lock (stateGate)
        {
            if (expectedClient is not null && !ReferenceEquals(client, expectedClient))
            {
                return;
            }

            current = client;
            client = null;
            DisableIdleTimerLocked();
            router.Clear();
            snapshot = [.. handles];
        }

        try
        {
            foreach (var handle in snapshot)
            {
                try
                {
                    handle.OnClientLost(reason);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn(
                        "acp",
                        $"{options.ProviderId}: notifying session handle '{handle.SessionId}' of ACP client loss failed: {exception.Message}");
                }
            }
        }
        finally
        {
            if (current is not null)
            {
                await current.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private void ReleaseClientGateQuietly()
    {
        try
        {
            clientGate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ArmIdleTimerLocked()
    {
        if (IsDisposed || IsRetiring || activeOperations > 0 || client is null)
        {
            DisableIdleTimerLocked();
            return;
        }

        var grace = handles.Count == 0 ? options.NoHandleIdleGrace : options.IdleWithHandlesGrace;
        if (grace == Timeout.InfiniteTimeSpan || grace < TimeSpan.Zero)
        {
            DisableIdleTimerLocked();
            return;
        }

        try
        {
            idleTimer.Change(grace, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void DisableIdleTimerLocked()
    {
        try
        {
            idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void OnIdleTimerFired(object? state)
    {
        var host = (AcpHost)state!;
        long expectedVersion;
        lock (host.stateGate)
        {
            if (host.IsDisposed || host.activeOperations > 0 || host.client is null)
            {
                return;
            }

            expectedVersion = host.idleVersion;
        }

        _ = host.ReclaimIfIdleAsync(expectedVersion);
    }

    private async Task ReclaimIfIdleAsync(long expectedVersion)
    {
        try
        {
            if (!await clientGate.WaitAsync(0).ConfigureAwait(false))
            {
                return;
            }
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var shouldNotifyReclaimed = false;
        try
        {
            AcpClient? toStop;
            lock (stateGate)
            {
                if (IsDisposed || activeOperations > 0 || idleVersion != expectedVersion || client is null)
                {
                    return;
                }

                toStop = client;
                shouldNotifyReclaimed = handles.Count == 0;
            }

            ForgeLog.Info("acp", $"{options.ProviderId}: reclaiming idle ACP host process (handles={HandleCount})");
            await KillClientLockedAsync(toStop, "The idle ACP agent process was reclaimed.").ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"{options.ProviderId}: idle ACP host reclamation failed: {exception.Message}");
        }
        finally
        {
            ReleaseClientGateQuietly();
        }

        if (shouldNotifyReclaimed)
        {
            onReclaimed?.Invoke(this);
        }
    }

    public void Shutdown() => _ = ShutdownAsync();

    private async Task ShutdownAsync()
    {
        try
        {
            await DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"{options.ProviderId}: the ACP host was not released cleanly: {exception.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref retiring, 1);
        try
        {
            lifetime.Cancel();
            lock (stateGate)
            {
                DisableIdleTimerLocked();
            }

            var acquiredClientGate = false;
            try
            {
                acquiredClientGate = await clientGate.WaitAsync(DisposeGrace).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                await KillClientLockedAsync(expectedClient: null, reason: "The ACP host was released.")
                    .WaitAsync(DisposeGrace)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                ForgeLog.Warn("acp", $"{options.ProviderId}: the ACP agent did not exit within the grace; its process tree is killed in the background");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("acp", $"{options.ProviderId}: stopping the ACP agent during dispose failed: {exception.Message}");
            }
            finally
            {
                if (acquiredClientGate)
                {
                    ReleaseClientGateQuietly();
                }
            }
        }
        finally
        {
            router.Clear();
            promptConcurrencyGate.Dispose();
            idleTimer.Dispose();
            clientGate.Dispose();
            lifetime.Dispose();
            onReclaimed?.Invoke(this);
        }
    }

    private async Task TryCancelTemporaryAsync(AcpClient started, string session)
    {
        using var timeout = new CancellationTokenSource(options.CancelGrace);
        try
        {
            await started.CancelAsync(session, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private static async Task RespondCancelledPermissionAsync(AcpClient started, AcpRequestId requestId)
    {
        try
        {
            await started.RespondPermissionAsync(requestId, optionId: null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException)
        {
        }
    }

    private static async Task RespondUnsupportedAsync(AcpClient started, string method, AcpRequestId id)
    {
        try
        {
            await started.RespondUnsupportedAsync(id, method, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException)
        {
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);

    internal static string ResolveHostWorkingDirectory(string? dataDirectory, string? hostWorkingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(hostWorkingDirectory) && Directory.Exists(hostWorkingDirectory))
        {
            return hostWorkingDirectory;
        }

        if (!string.IsNullOrWhiteSpace(dataDirectory) && Directory.Exists(dataDirectory))
        {
            return dataDirectory;
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile) && Directory.Exists(profile))
        {
            return profile;
        }

        return AppContext.BaseDirectory;
    }

    /// <summary>
    /// The environment one agent child inherits: the provider's own variables plus the data-directory isolation for the
    /// agent. A known agent gets its own configuration variable; every other agent gets the four XDG base directories under
    /// <c>config</c>, <c>data</c>, <c>cache</c> and <c>state</c> subfolders of the data directory. Injected variables win over
    /// an explicit variable of the same name.
    /// </summary>
    internal static Dictionary<string, string?> ChildEnvironment(AcpHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in options.Environment)
        {
            environment[name] = value;
        }

        foreach (var (name, value) in DataDirectoryEnvironment(options.DataDirectory, options.AgentId, options.Command))
        {
            environment[name] = value;
        }

        return environment;
    }

    /// <summary>
    /// The variables that isolate an agent's configuration under a data directory: the agent's own configuration variable
    /// when the agent or executable is known, otherwise the four XDG base directories. Empty when no data directory is set.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> DataDirectoryEnvironment(string? dataDirectory, string? agentId, string command)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return environment;
        }

        var directory = dataDirectory;
        switch (KnownAgentOf(agentId, command))
        {
            case AcpAgentIds.ClaudeCode:
                environment["CLAUDE_CONFIG_DIR"] = directory;
                break;
            case AcpAgentIds.Codex:
                environment["CODEX_HOME"] = directory;
                break;
            case AcpAgentIds.Gemini:
                environment["GEMINI_CLI_HOME"] = directory;
                break;
            case AcpAgentIds.GitHubCopilot:
                environment["COPILOT_HOME"] = directory;
                break;
            case AcpAgentIds.Cursor:
                environment["CURSOR_CONFIG_DIR"] = directory;
                break;
            default:
                environment["XDG_CONFIG_HOME"] = Path.Combine(directory, "config");
                environment["XDG_DATA_HOME"] = Path.Combine(directory, "data");
                environment["XDG_CACHE_HOME"] = Path.Combine(directory, "cache");
                environment["XDG_STATE_HOME"] = Path.Combine(directory, "state");
                break;
        }

        return environment;
    }

    private static string? KnownAgentOf(string? agentId, string command)
    {
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            return agentId.Trim().ToLowerInvariant() switch
            {
                AcpAgentIds.ClaudeCode => AcpAgentIds.ClaudeCode,
                AcpAgentIds.Codex => AcpAgentIds.Codex,
                AcpAgentIds.Gemini => AcpAgentIds.Gemini,
                AcpAgentIds.GitHubCopilot => AcpAgentIds.GitHubCopilot,
                AcpAgentIds.Cursor => AcpAgentIds.Cursor,
                _ => null,
            };
        }

        var name = Path.GetFileNameWithoutExtension(command.Trim()).ToLowerInvariant();
        return name switch
        {
            "claude" or "claude-acp" or "claude-agent-acp" or "claude-code-acp" or "claude-code" => AcpAgentIds.ClaudeCode,
            "codex" or "codex-acp" => AcpAgentIds.Codex,
            "gemini" or "gemini-cli" or "gemini-acp" => AcpAgentIds.Gemini,
            "copilot" or "copilot-cli" or "github-copilot-cli" => AcpAgentIds.GitHubCopilot,
            "cursor" or "cursor-agent" => AcpAgentIds.Cursor,
            _ => null,
        };
    }

    /// <summary>Collects the assistant text chunks of one temporary session; permission requests are always rejected without a card.</summary>
    private sealed class TemporarySessionSink : IAcpSessionSink
    {
        private readonly Lock gate = new();
        private readonly StringBuilder text = new();

        public string Text
        {
            get
            {
                lock (gate)
                {
                    return text.ToString();
                }
            }
        }

        public void OnUpdate(JsonElement parameters)
        {
            if (!AcpJson.TryGetObject(parameters, "update"u8, out var update)
                || !update.TryGetProperty("sessionUpdate"u8, out var updateKind)
                || updateKind.ValueKind != JsonValueKind.String
                || !updateKind.ValueEquals("agent_message_chunk"u8)
                || !AcpJson.TryGetObject(update, "content"u8, out var content)
                || !content.TryGetProperty("type"u8, out var contentType)
                || contentType.ValueKind != JsonValueKind.String
                || !contentType.ValueEquals("text"u8)
                || AcpJson.GetString(content, "text"u8) is not { Length: > 0 } chunk)
            {
                return;
            }

            lock (gate)
            {
                text.Append(chunk);
            }
        }

        public async Task AnswerPermissionAsync(AcpClient client, AcpServerMessage message, AcpRequestId requestId)
        {
            try
            {
                var option = AcpPermissions.SelectOption(message.Params, allow: false);
                await client.RespondPermissionAsync(requestId, option, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException)
            {
            }
        }

        public void OnClientLost(string reason)
        {
        }
    }
}
