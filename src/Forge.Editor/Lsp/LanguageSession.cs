using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Forge.Editor.Folding;
using Forge.Editor.Text;

namespace Forge.Editor.Lsp;

public enum LanguageSessionState
{
    Stopped,
    Starting,
    Running,

    /// <summary>The server could not be started (missing executable or repeated crashes); editing continues without LSP.</summary>
    Unavailable,
    Disposed,
}

public sealed record LanguageSessionOptions
{
    public string WorkspacePath { get; init; } = Directory.GetCurrentDirectory();

    public IReadOnlyList<string> WorkspaceFolders { get; init; } = [];

    public string? LanguageId { get; init; }

    public JsonNode? InitializationOptions { get; init; }

    /// <summary>Where the server came from ("PATH", "VS Code"), or null for one the user configured.</summary>
    public string? ServerOrigin { get; init; }

    /// <summary>Server settings pushed after the handshake; see <see cref="LspClientOptions.Settings"/>.</summary>
    public JsonNode? Settings { get; init; }

    public RestartPolicy RestartPolicy { get; init; } = new();

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Clock for the session's own time windows (start backoff, readiness), injectable for deterministic tests.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public PositionEncoding PositionEncoding { get; init; } = PositionEncoding.Utf16;

    /// <summary>Supplies the session's server process; null uses <see cref="LanguageServerProcess.DefaultFactory"/>.</summary>
    public Func<LanguageServerLaunch, RestartPolicy, LanguageServerProcess>? ProcessFactory { get; init; }

    /// <summary>Diagnostics sink for server state messages; never throws.</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>
/// One language server bound to a workspace: lazy start with backoff restarts, document sync pushed from document
/// change events on a background pump, a stable diagnostics store and null-returning request helpers so callers can
/// degrade to lexer-only highlighting when the server is unavailable.
/// </summary>
public sealed class LanguageSession : IAsyncDisposable
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly object _gate = new();
    private readonly LanguageServerProcess _process;
    private readonly LanguageSessionOptions _options;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly SemaphoreSlim _openGate = new(1, 1);
    private readonly Channel<TextDocument> _syncQueue = Channel.CreateUnbounded<TextDocument>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<TextDocument, PendingSync> _pending = new();
    private readonly Dictionary<TextDocument, byte> _documents = new();
    private readonly Dictionary<TextDocument, long> _ephemeral = new();
    private readonly List<IDisposable> _subscriptions = [];

    private const int MaxIncrementalBatch = 32;

    /// <summary>How long disposal waits for in-flight requests to release their lease before tearing the server down anyway.</summary>
    internal static readonly TimeSpan LeaseDrainTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long the graceful LSP shutdown request may take during disposal before the process is stopped forcibly.</summary>
    internal static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan StartFailureInitialDelay = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan StartFailureMaxDelay = TimeSpan.FromMinutes(5);

    private LspClient? _client;
    private LspClient? _staleClient;
    private WorkspaceWatcher? _watcher;
    private Task? _syncPump;
    private LanguageSessionState _state = LanguageSessionState.Stopped;
    private bool _crashed;
    private int _handshakeCompleted;
    private int _restartCount;
    private int _disposed;
    private int _leases;
    private int _suspended;
    private int _startFailures;
    private long _retryAfterTicks;
    private long _lastUsedTicks;
    private TaskCompletionSource? _leasesDrained;
    private TaskCompletionSource? _resumed;

    public LanguageSession(LanguageServerLaunch launch, LanguageSessionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(launch);
        Launch = launch;
        _options = options ?? new LanguageSessionOptions();
        _process = (_options.ProcessFactory ?? LanguageServerProcess.DefaultFactory) is { } factory
            ? factory(launch, _options.RestartPolicy)
            : new LanguageServerProcess(launch, _options.RestartPolicy, new StderrRing());
        _process.Exited += OnProcessExited;
        _process.Stderr.LineAdded += OnServerStderr;
        Touch();
    }

    public LanguageServerLaunch Launch { get; }

    public LanguageSessionOptions Options => _options;

    public string WorkspacePath => _options.WorkspacePath;

    /// <summary>
    /// The encoding this session's positions are in: whatever the server negotiated during the handshake, or the configured
    /// preference before the handshake completed. Callers that turn a stored position back into an offset need this, because
    /// it is not always UTF-16.
    /// </summary>
    public PositionEncoding PositionEncoding => Client?.PositionEncoding ?? _options.PositionEncoding;

    public string? LanguageId => _options.LanguageId;

    public LanguageSessionState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public LspClient? Client => Volatile.Read(ref _client);

    public DiagnosticsStore Diagnostics { get; } = new();

    public DateTimeOffset LastUsedAt => new(Volatile.Read(ref _lastUsedTicks), TimeSpan.Zero);

    /// <summary>True while a request, open, close or sync is running, so an idle sweep must not dispose the session.</summary>
    public bool HasActiveWork => Volatile.Read(ref _leases) > 0;

    public int RestartCount => Volatile.Read(ref _restartCount);

    /// <summary>The running server's private bytes, or 0 when nothing is running (see <see cref="LanguageServerProcess.PrivateBytes"/>).</summary>
    internal long PrivateBytes => _process.PrivateBytes;

    public StderrRing Stderr => _process.Stderr;

    /// <summary>Message of the last start or request failure; null when the last operation succeeded.</summary>
    public string? LastError { get; private set; }

    public IReadOnlyList<TextDocument> OpenDocuments
    {
        get
        {
            lock (_gate)
            {
                return [.. _documents.Keys];
            }
        }
    }

    /// <summary>Count of open documents that belong to the editor (excludes tool-opened ephemeral documents).</summary>
    public int EditorOpenDocumentCount
    {
        get
        {
            lock (_gate)
            {
                var count = 0;
                foreach (var document in _documents.Keys)
                {
                    if (!_ephemeral.ContainsKey(document))
                    {
                        count++;
                    }
                }

                return count;
            }
        }
    }

    public event EventHandler? StateChanged;

    public event EventHandler<DiagnosticsChangedEventArgs>? DiagnosticsChanged;

    /// <summary>
    /// The server asked the client to re-read something it owns; <c>workspace/diagnostic/refresh</c> means "ask me for
    /// diagnostics again" and is the signal a pull-diagnostics editor re-pulls on.
    /// </summary>
    public event EventHandler? DiagnosticsRefreshRequested;

    /// <summary>
    /// The server asked for its semantic tokens to be re-read (<c>workspace/semanticTokens/refresh</c>): the classification
    /// it sent before is stale even though the text is not.
    /// </summary>
    public event EventHandler? SemanticTokensRefreshRequested;

    /// <summary>True while the server reports its own long-running work, e.g. loading a project.</summary>
    public event EventHandler<bool>? BusyChanged;

    /// <summary>
    /// The server asked for its inlay hints to be re-read (<c>workspace/inlayHint/refresh</c>): its analysis moved without the
    /// text changing.
    /// </summary>
    public event EventHandler? InlayHintsRefreshRequested;

    /// <summary>The server asked for its code actions to be re-read (<c>workspace/codeAction/refresh</c>).</summary>
    public event EventHandler? CodeActionsRefreshRequested;

    /// <summary>Starts a unit of work that keeps the session out of the idle sweep; pair with <see cref="ReleaseLease"/>.</summary>
    public bool TryLease()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _suspended) != 0)
        {
            return false;
        }

        Interlocked.Increment(ref _leases);
        if (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _suspended) == 0)
        {
            return true;
        }

        ReleaseLease();
        return false;
    }

    /// <summary>
    /// Acquires a lease like <see cref="TryLease"/>, waiting while a memory recycle swaps the connection (bounded by
    /// <paramref name="ct"/> and by disposal): a request that arrives in that window waits instead of failing.
    /// </summary>
    internal async ValueTask<bool> TryLeaseAsync(CancellationToken ct = default)
    {
        while (Volatile.Read(ref _disposed) == 0)
        {
            if (TryLease())
            {
                return true;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (Volatile.Read(ref _suspended) == 0)
            {
                // TryLease saw a recycle window that has already closed: try again rather than report a live session as gone.
                continue;
            }

            Task resumed;
            lock (_gate)
            {
                if (Volatile.Read(ref _suspended) == 0)
                {
                    continue;
                }

                _resumed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                resumed = _resumed.Task;
            }

            await resumed.WaitAsync(ct).ConfigureAwait(false);
        }

        return false;
    }

    public void ReleaseLease()
    {
        if (Interlocked.Decrement(ref _leases) == 0)
        {
            TaskCompletionSource? drained;
            lock (_gate)
            {
                drained = _leasesDrained;
                _leasesDrained = null;
            }

            drained?.TrySetResult();
        }
    }

    /// <summary>Lets waiting leases and requests in again: suspended is off and everyone waiting on the recycle wakes up.</summary>
    private void ResumeLeases()
    {
        TaskCompletionSource? resumed;
        lock (_gate)
        {
            Volatile.Write(ref _suspended, 0);
            resumed = _resumed;
            _resumed = null;
        }

        resumed?.TrySetResult();
    }

    public void Touch() => Volatile.Write(ref _lastUsedTicks, DateTimeOffset.UtcNow.UtcTicks);

    /// <summary>
    /// Waits until every request lease is released, or the bound passes: false means work is still running and the caller
    /// (an opportunistic recycle) must leave the session alone.
    /// </summary>
    private async Task<bool> WaitForLeaseDrainAsync(TimeSpan bound, CancellationToken ct)
    {
        Task drained;
        lock (_gate)
        {
            if (Volatile.Read(ref _leases) <= 0)
            {
                return true;
            }

            _leasesDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            drained = _leasesDrained.Task;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(bound);
        try
        {
            await drained.WaitAsync(timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Marks the session unusable and starts its retry backoff: a failed start is not attempted again on every request, which
    /// is what made a missing or crashing server block each call for the full start cost.
    /// </summary>
    private void MarkUnavailable(string reason)
    {
        LastError = reason;
        _crashed = true;
        var failures = Interlocked.Increment(ref _startFailures);
        var delay = StartFailureDelay(failures);
        Volatile.Write(ref _retryAfterTicks, DateTimeOffset.UtcNow.UtcTicks + delay.Ticks);
        SetState(LanguageSessionState.Unavailable);
    }

    private bool InStartBackoff() =>
        State == LanguageSessionState.Unavailable &&
        DateTimeOffset.UtcNow.UtcTicks < Volatile.Read(ref _retryAfterTicks);

    private static TimeSpan StartFailureDelay(int failures)
    {
        var milliseconds = StartFailureInitialDelay.TotalMilliseconds * Math.Pow(2, Math.Min(failures - 1, 16));
        return TimeSpan.FromMilliseconds(Math.Min(StartFailureMaxDelay.TotalMilliseconds, milliseconds));
    }

    /// <summary>Starts the server if needed; false means LSP is unavailable and the editor keeps the lexer layer only.</summary>
    public async Task<bool> TryStartAsync(CancellationToken ct = default)
    {
        var client = await EnsureClientAsync(ct).ConfigureAwait(false);
        return client is { IsAlive: true };
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        var client = await EnsureClientAsync(ct).ConfigureAwait(false);
        if (client is null)
        {
            throw new LanguageServerCrashedException(
                $"Language server '{Launch.Command}' is unavailable.{Environment.NewLine}{_process.Stderr.Text()}");
        }
    }

    public ValueTask OpenAsync(TextDocument document, CancellationToken ct = default) =>
        OpenCoreAsync(document, leaseHeld: false, ct);

    /// <summary>Opens the document for a caller that already holds this session's lease (the pool's document open).</summary>
    internal ValueTask OpenLeasedAsync(TextDocument document, CancellationToken ct = default) =>
        OpenCoreAsync(document, leaseHeld: true, ct);

    private async ValueTask OpenCoreAsync(TextDocument document, bool leaseHeld, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        Touch();
        if (!leaseHeld && !await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await _openGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                List<TextDocument>? superseded = null;
                if (!string.IsNullOrEmpty(document.Path))
                {
                    lock (_gate)
                    {
                        foreach (var ephemeral in _ephemeral.Keys)
                        {
                            if (!ReferenceEquals(ephemeral, document)
                                && ephemeral.Path is { } ephemeralPath
                                && string.Equals(ephemeralPath, document.Path, PathComparison))
                            {
                                (superseded ??= []).Add(ephemeral);
                            }
                        }
                    }
                }

                if (superseded is not null)
                {
                    foreach (var old in superseded)
                    {
                        await CloseCoreAsync(old, maxAllowedTick: null, leaseHeld: true, ct).ConfigureAwait(false);
                    }
                }

                var client = await EnsureClientAsync(ct).ConfigureAwait(false);
                if (client is null)
                {
                    return;
                }

                await OpenDocumentAsync(client, document, ephemeral: false, ct).ConfigureAwait(false);
            }
            finally
            {
                _openGate.Release();
            }
        }
        finally
        {
            if (!leaseHeld)
            {
                ReleaseLease();
            }
        }
    }

    /// <summary>
    /// Returns the open document for <paramref name="path"/> (syncing from <paramref name="text"/> unless dirty), or opens
    /// a bounded-LRU ephemeral document so consecutive tool queries avoid repeated <c>didOpen</c>/<c>didClose</c> churn.
    /// Returns null when the language server is unavailable or the session is disposed.
    /// </summary>
    public async ValueTask<TextDocument?> OpenOrReuseEphemeralAsync(
        string path,
        string text,
        int maxCached = 8,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(text);

        var existing = TryReuseOpenDocument(path, text);
        if (existing is not null)
        {
            return existing;
        }

        Touch();
        if (!await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            TextDocument created;
            List<TextDocument>? evicted = null;
            await _openGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                existing = TryReuseOpenDocument(path, text);
                if (existing is not null)
                {
                    return existing;
                }

                var client = await EnsureClientAsync(ct).ConfigureAwait(false);
                if (client is null)
                {
                    return null;
                }

                created = new TextDocument(text, path);
                await OpenDocumentAsync(client, created, ephemeral: true, ct).ConfigureAwait(false);

                lock (_gate)
                {
                    if (maxCached > 0 && _ephemeral.Count > maxCached)
                    {
                        var overflow = _ephemeral.Count - maxCached;
                        var candidates = _ephemeral
                            .Where(pair => !ReferenceEquals(pair.Key, created))
                            .OrderBy(static pair => pair.Value)
                            .Take(overflow);
                        foreach (var pair in candidates)
                        {
                            (evicted ??= []).Add(pair.Key);
                        }
                    }
                }

                if (evicted is not null)
                {
                    foreach (var old in evicted)
                    {
                        await CloseCoreAsync(old, maxAllowedTick: null, leaseHeld: true, ct).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _openGate.Release();
            }

            return created;
        }
        finally
        {
            ReleaseLease();
        }
    }

    private TextDocument? TryReuseOpenDocument(string path, string text)
    {
        TextDocument? existing = null;
        lock (_gate)
        {
            foreach (var document in _documents.Keys)
            {
                if (document.Path is { } openPath && string.Equals(openPath, path, PathComparison))
                {
                    existing = document;
                    if (_ephemeral.ContainsKey(document))
                    {
                        _ephemeral[document] = Environment.TickCount64;
                    }

                    break;
                }
            }
        }

        if (existing is null)
        {
            return null;
        }

        if (!existing.IsDirty && existing.Snapshot.GetText() != text)
        {
            existing.Replace(0, existing.Snapshot.Length, text);
            existing.MarkSaved();
        }

        return existing;
    }

    /// <summary>Closes any tool-opened ephemeral documents that have not been reused within <paramref name="ttl"/>.</summary>
    public async ValueTask EvictExpiredEphemeralAsync(TimeSpan ttl, CancellationToken ct = default)
    {
        var maxTick = Environment.TickCount64 - (long)Math.Max(0.0, ttl.TotalMilliseconds);
        List<TextDocument>? expired = null;
        lock (_gate)
        {
            foreach (var (document, lastTick) in _ephemeral)
            {
                if (lastTick <= maxTick)
                {
                    (expired ??= []).Add(document);
                }
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var document in expired)
        {
            await CloseCoreAsync(document, maxAllowedTick: maxTick, leaseHeld: false, ct).ConfigureAwait(false);
        }
    }

    public ValueTask CloseAsync(TextDocument document, CancellationToken ct = default) =>
        CloseCoreAsync(document, maxAllowedTick: null, leaseHeld: false, ct);

    private async ValueTask CloseCoreAsync(TextDocument document, long? maxAllowedTick, bool leaseHeld, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        PendingSync? pending;
        lock (_gate)
        {
            if (maxAllowedTick is { } limit
                && (!_ephemeral.TryGetValue(document, out var tick) || tick > limit))
            {
                return;
            }

            _ephemeral.Remove(document);
            if (!_documents.Remove(document))
            {
                return;
            }

            _pending.TryRemove(document, out pending);
            document.Changed -= OnDocumentChanged;
        }

        if (!leaseHeld && !await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var client = Client;
            if (client is null)
            {
                return;
            }

            if (pending is not null)
            {
                var acquired = false;
                try
                {
                    await pending.Gate.WaitAsync(ct).ConfigureAwait(false);
                    acquired = true;
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    if (acquired)
                    {
                        pending.Gate.Release();
                    }
                }
            }

            try
            {
                await client.DidCloseAsync(document, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LspProtocolException or IOException or OperationCanceledException)
            {
                // The server's own state for a closed editor is of no consequence to the session's outcome, so the swallow
                // stands. The missed notification is still traced: nothing else would say why the server's view went stale.
                if (!ct.IsCancellationRequested)
                {
                    Trace.TraceWarning($"[lsp] textDocument/didClose for '{document.Path}' was not delivered: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        finally
        {
            if (!leaseHeld)
            {
                ReleaseLease();
            }
        }
    }

    public async ValueTask SaveAsync(TextDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (Client is not { IsAlive: true } &&
                (State is LanguageSessionState.Unavailable or LanguageSessionState.Disposed ||
                 (State == LanguageSessionState.Stopped && !_crashed)))
            {
                return;
            }

            // Ensure queued didChange edits (and any in-flight/pending crash recovery) reach the server before textDocument/didSave.
            await SyncDocumentAsync(document, leaseHeld: true, ct).ConfigureAwait(false);
            var client = Client;
            if (client is not { IsAlive: true })
            {
                return;
            }

            try
            {
                await client.DidSaveAsync(document, includeText: false, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LspProtocolException or IOException or OperationCanceledException)
            {
                // A server that missed the save event simply re-syncs on the next open; the editor holds the truth, so the
                // swallow stands. The miss is still traced: until that reopen the user sees only stale diagnostics.
                if (!ct.IsCancellationRequested)
                {
                    Trace.TraceWarning($"[lsp] textDocument/didSave for '{document.Path}' was not delivered: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        finally
        {
            ReleaseLease();
        }
    }

    public async Task RestartAsync(CancellationToken ct = default)
    {
        _crashed = true;
        Volatile.Write(ref _handshakeCompleted, 0);
        var client = Client;
        if (client is not null)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            Volatile.Write(ref _client, null);
        }

        await _process.StopAsync(ct).ConfigureAwait(false);
        var streams = await _process.RestartAsync(ct).ConfigureAwait(false);
        await ConnectAsync(streams, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces the server process with a fresh one: the connection is closed, the process is asked to exit, and the start that
    /// follows hands the new process the workspace and every open document — the path a crash recovery takes, except that a
    /// memory high-water is not a failure, so this does not count against <see cref="RestartPolicy"/> and the session (its slot,
    /// its diagnostics store and its documents) is the same one afterwards.
    /// </summary>
    internal async Task<bool> RecycleAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _suspended, 1) != 0)
        {
            return false;
        }

        CancellationTokenSource cancelled;
        try
        {
            cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        }
        catch (ObjectDisposedException)
        {
            ResumeLeases();
            return false;
        }

        using var linked = cancelled;
        var token = cancelled.Token;
        var resumed = false;
        try
        {
            // The recycle itself counts as activity: a server that comes back still above the high water (a threshold set below what
            // the server needs, a workspace no fresh process can carry) waits a full quiet period again instead of being replaced on
            // every sweep.
            Touch();

            // No request may be inside the old connection while it is replaced: wait for the running leases to end, and give
            // this round up (the next sweep retries) when one is still going instead of cutting it off.
            if (!await WaitForLeaseDrainAsync(LeaseDrainTimeout, token).ConfigureAwait(false))
            {
                return false;
            }

            // The connection and the process go down inside the start gate. Outside it, a request arriving between the two would find
            // the old process still running and take the crash-recovery path — a backoff delay and a counted crash — for what is a
            // deliberate recycle.
            await _startGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var client = Client;
                if (client is not null)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    Volatile.Write(ref _client, null);
                }

                await _process.StopAsync(token).ConfigureAwait(false);
            }
            finally
            {
                // The old connection is gone: waiting requests come back in and serialize with the fresh start on the start
                // gate, instead of being rejected for the whole handshake and solution load.
                ResumeLeases();
                resumed = true;
                _startGate.Release();
            }

            var fresh = await EnsureClientAsync(ct).ConfigureAwait(false);
            return fresh is { IsAlive: true };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The session was disposed while the recycle ran (or the sweep is ending): the recycle is simply abandoned.
            return false;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            // Disposal tore the lifetime or the start gate down while the recycle was on its way in.
            return false;
        }
        finally
        {
            if (!resumed)
            {
                ResumeLeases();
            }
        }
    }

    public async Task<SemanticTokensResult?> RequestSemanticTokensAsync(TextDocument document, CancellationToken ct = default) =>
        await InvokeAsync(document, client => client.RequestSemanticTokensAsync(document, ct), ct).ConfigureAwait(false);

    /// <summary>
    /// Requests semantic tokens together with the exact snapshot synced to the server before the request went out, so the
    /// caller maps tokens against the matching document version instead of a pre-sync snapshot.
    /// </summary>
    public async Task<(SemanticTokensResult Result, TextSnapshot Snapshot)?> RequestSemanticTokensWithSnapshotAsync(
        TextDocument document,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        Touch();
        if (!await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var client = await EnsureClientAsync(ct).ConfigureAwait(false);
            if (client is null)
            {
                return null;
            }

            var synced = await SyncDocumentAsync(document, leaseHeld: true, ct).ConfigureAwait(false);
            client = Client;
            if (client is not { IsAlive: true })
            {
                return null;
            }

            try
            {
                var result = await client.RequestSemanticTokensAsync(document, ct).ConfigureAwait(false);
                return (result, synced);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is LspProtocolException or LanguageServerCrashedException or IOException or InvalidOperationException)
            {
                LastError = ex.Message;
                _options.Log?.Invoke($"Language server request failed: {ex.Message}");
                return null;
            }
        }
        finally
        {
            ReleaseLease();
        }
    }

    public async Task<CompletionResult?> RequestCompletionAsync(
        TextDocument document,
        int offset,
        string? triggerCharacter = null,
        CancellationToken ct = default) =>
        await InvokeAsync(document, client => client.RequestCompletionAsync(document, offset, triggerCharacter, ct), ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<DocumentSymbol>?> RequestDocumentSymbolsAsync(TextDocument document, CancellationToken ct = default) =>
        await InvokeAsync(document, client => client.RequestDocumentSymbolsAsync(document, ct), ct).ConfigureAwait(false);

    /// <summary>
    /// Records a set the editor pulled itself and raises <see cref="DiagnosticsChanged"/> exactly like a server push, so
    /// pull and push land in one pipeline (rendering, ordering, replay to a view that attaches later).
    /// </summary>
    public void PublishDiagnostics(string uri, int? version, IReadOnlyList<LspDiagnostic> diagnostics)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        Diagnostics.Update(uri, version, diagnostics ?? []);
        if (Diagnostics.Get(uri) is { } snapshot)
        {
            DiagnosticsChanged?.Invoke(this, new DiagnosticsChangedEventArgs(snapshot));
        }
    }

    /// <summary>
    /// The document's diagnostics from <c>textDocument/diagnostic</c>, or null when the session is not ready. A server
    /// without pull support reports "unchanged" with no items, so callers fall back to the push notifications.
    /// </summary>
    public async Task<PulledDiagnostics?> RequestDiagnosticsAsync(
        TextDocument document,
        string? previousResultId = null,
        CancellationToken ct = default) =>
        await InvokeNullableAsync(document, client => client.RequestDiagnosticsAsync(document, previousResultId, ct), ct).ConfigureAwait(false);

    /// <summary>The extra edits (an auto-import) of a completion item the server withheld, or null when it has none or cannot resolve.</summary>
    public async Task<CompletionItem?> ResolveCompletionAsync(CompletionItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        Touch();
        if (!await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var client = await EnsureClientAsync(ct).ConfigureAwait(false);
            if (client is null)
            {
                return null;
            }

            try
            {
                return await client.ResolveCompletionAsync(item, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is LspProtocolException or LanguageServerCrashedException or IOException or InvalidOperationException)
            {
                LastError = ex.Message;
                _options.Log?.Invoke($"Language server request failed: {ex.Message}");
                return null;
            }
        }
        finally
        {
            ReleaseLease();
        }
    }

    public async Task<SignatureHelp?> RequestSignatureHelpAsync(
        TextDocument document,
        int offset,
        string? triggerCharacter,
        bool retrigger,
        CancellationToken ct = default) =>
        await InvokeNullableAsync(document, client => client.RequestSignatureHelpAsync(document, offset, triggerCharacter, retrigger, ct), ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<DocumentHighlight>?> RequestDocumentHighlightsAsync(TextDocument document, int offset, CancellationToken ct = default) =>
        await InvokeAsync(document, client => client.RequestDocumentHighlightsAsync(document, offset, ct), ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<LspTextEdit>?> RequestFormattingAsync(
        TextDocument document,
        LspRange? range,
        int tabSize,
        bool insertSpaces,
        CancellationToken ct = default) =>
        await InvokeNullableAsync(document, client => client.RequestFormattingAsync(document, range, tabSize, insertSpaces, ct), ct).ConfigureAwait(false);

    /// <summary>Workspace symbols matching <paramref name="query"/>; no document is synced, the question is about the whole workspace.</summary>
    public async Task<IReadOnlyList<WorkspaceSymbolInfo>?> RequestWorkspaceSymbolsAsync(string query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        Touch();
        if (!await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var client = await EnsureClientAsync(ct).ConfigureAwait(false);
            if (client is null)
            {
                return null;
            }

            try
            {
                return await client.RequestWorkspaceSymbolsAsync(query, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is LspProtocolException or LanguageServerCrashedException or IOException or InvalidOperationException)
            {
                LastError = ex.Message;
                _options.Log?.Invoke($"Language server request failed: {ex.Message}");
                return null;
            }
        }
        finally
        {
            ReleaseLease();
        }
    }

    /// <summary>Foldable ranges from the server, or null when the session is not ready or the server cannot fold.</summary>
    public async Task<IReadOnlyList<FoldingRange>?> RequestFoldingRangesAsync(TextDocument document, CancellationToken ct = default) =>
        await InvokeAsync(document, client => client.RequestFoldingRangesAsync(document, ct), ct).ConfigureAwait(false);

    /// <summary>What the server declared in <c>initialize</c>; null before the handshake. Used to pick completion triggers and the folding source.</summary>
    public LspServerCapabilities? Capabilities
    {
        get
        {
            lock (_gate)
            {
                return _client?.Capabilities;
            }
        }
    }

    public Task<HoverInfo?> RequestHoverAsync(TextDocument document, int offset, CancellationToken ct = default) =>
        InvokeNullableAsync(document, client => client.RequestHoverAsync(document, offset, ct), ct);

    public async Task<IReadOnlyList<LspLocation>?> RequestDefinitionAsync(TextDocument document, int offset, CancellationToken ct = default) =>
        await InvokeAsync(document, client => client.RequestDefinitionAsync(document, offset, ct), ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<LspLocation>?> RequestImplementationAsync(TextDocument document, int offset, CancellationToken ct = default) =>
        await InvokeAsync(document, client => client.RequestImplementationAsync(document, offset, ct), ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<LspLocation>?> RequestReferencesAsync(
        TextDocument document,
        int offset,
        bool includeDeclaration = true,
        CancellationToken ct = default) =>
        await InvokeAsync(document, client => client.RequestReferencesAsync(document, offset, includeDeclaration, ct), ct).ConfigureAwait(false);

    /// <summary>
    /// The code actions the server offers for <paramref name="range"/>, or null when the session is not ready or the server
    /// declares no <c>codeActionProvider</c> (an editor without the feature, not an error).
    /// </summary>
    public async Task<CodeActionResult?> RequestCodeActionsAsync(
        TextDocument document,
        LspRange range,
        IReadOnlyList<LspDiagnostic>? diagnostics = null,
        CancellationToken ct = default) =>
        await InvokeAsync(document, client => client.RequestCodeActionsAsync(document, range, diagnostics, ct), ct).ConfigureAwait(false);

    /// <summary>
    /// Runs <c>codeAction/resolve</c> for an action that only carried <c>data</c>; null when the server does not resolve
    /// actions or the answer is not an action. No document is synced: resolve takes the action back, not a position.
    /// </summary>
    public async Task<LspCodeAction?> ResolveCodeActionAsync(LspCodeAction action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        Touch();
        if (!await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var client = await EnsureClientAsync(ct).ConfigureAwait(false);
            if (client is null)
            {
                return null;
            }

            try
            {
                return await client.ResolveCodeActionAsync(action, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is LspProtocolException or LanguageServerCrashedException or IOException or InvalidOperationException)
            {
                LastError = ex.Message;
                _options.Log?.Invoke($"Language server request failed: {ex.Message}");
                return null;
            }
        }
        finally
        {
            ReleaseLease();
        }
    }

    /// <summary>The range a rename at <paramref name="offset"/> would replace, or null when the server cannot prepare renames or refuses.</summary>
    public async Task<RenamePreparation?> RequestPrepareRenameAsync(TextDocument document, int offset, CancellationToken ct = default) =>
        await InvokeNullableAsync(document, client => client.RequestPrepareRenameAsync(document, offset, ct), ct).ConfigureAwait(false);

    /// <summary>The edit that renames the symbol at <paramref name="offset"/>; null when the session is not ready, the server cannot rename, or it refused.</summary>
    public async Task<WorkspaceEdit?> RequestRenameAsync(
        TextDocument document,
        int offset,
        string newName,
        CancellationToken ct = default) =>
        await InvokeNullableAsync(document, client => client.RequestRenameAsync(document, offset, newName, ct), ct).ConfigureAwait(false);

    /// <summary>Inline hints for <paramref name="range"/>, or null when the session is not ready or the server declares no <c>inlayHintProvider</c>.</summary>
    public async Task<IReadOnlyList<InlayHint>?> RequestInlayHintsAsync(
        TextDocument document,
        LspRange range,
        CancellationToken ct = default) =>
        await InvokeAsync(document, client => client.RequestInlayHintsAsync(document, range, ct), ct).ConfigureAwait(false);

    /// <summary>Runs <c>inlayHint/resolve</c> for a hint whose label the server withheld. No document is synced: resolve takes the hint back.</summary>
    public async Task<InlayHint?> ResolveInlayHintAsync(InlayHint hint, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hint);
        Touch();
        if (!await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var client = await EnsureClientAsync(ct).ConfigureAwait(false);
            if (client is null)
            {
                return null;
            }

            try
            {
                return await client.ResolveInlayHintAsync(hint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is LspProtocolException or LanguageServerCrashedException or IOException or InvalidOperationException)
            {
                LastError = ex.Message;
                _options.Log?.Invoke($"Language server request failed: {ex.Message}");
                return null;
            }
        }
        finally
        {
            ReleaseLease();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        SetState(LanguageSessionState.Disposed);
        _syncQueue.Writer.TryComplete();

        // Waiting or recycling work observes the disposal through the lifetime token and wakes on the resumed leases.
        ResumeLeases();
        _lifetime.Cancel();

        // Requests already holding a lease get the drain bound to finish before the connection and process go down under them;
        // a start or recycle inside the start gate is waited for before the gate and lifetime it uses are disposed.
        await WaitForLeaseDrainAsync(LeaseDrainTimeout, CancellationToken.None).ConfigureAwait(false);
        await _startGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var client = Client;
            if (client is not null)
            {
                try
                {
                    using var shutdown = new CancellationTokenSource(ShutdownTimeout);
                    await client.ShutdownAsync(shutdown.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is LspProtocolException or IOException or OperationCanceledException)
                {
                    // The session is being disposed; the server process is killed by its owner right after.
                }
            }

            lock (_gate)
            {
                foreach (var document in _documents.Keys)
                {
                    document.Changed -= OnDocumentChanged;
                }

                _documents.Clear();
                _ephemeral.Clear();
                foreach (var subscription in _subscriptions)
                {
                    subscription.Dispose();
                }

                _subscriptions.Clear();
            }

            var activeClient = Interlocked.Exchange(ref _client, null);
            if (activeClient is not null)
            {
                await activeClient.DisposeAsync().ConfigureAwait(false);
            }

            var staleClient = Interlocked.Exchange(ref _staleClient, null);
            if (staleClient is not null && !ReferenceEquals(staleClient, activeClient))
            {
                await staleClient.DisposeAsync().ConfigureAwait(false);
            }

            await _process.DisposeAsync().ConfigureAwait(false);
            if (_syncPump is not null)
            {
                try
                {
                    await _syncPump.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            _watcher?.Dispose();
        }
        finally
        {
            _process.Exited -= OnProcessExited;
            _process.Stderr.LineAdded -= OnServerStderr;
            _startGate.Release();
            _startGate.Dispose();
            _lifetime.Dispose();
        }
    }

    /// <summary>
    /// Kills the server process at once without the shutdown handshake: the last-resort teardown when the host process itself
    /// is going away and nothing can wait for the server's exit.
    /// </summary>
    public void Abort()
    {
        // Always attempt the kill, even when a graceful DisposeAsync is already in flight: on a platform without parent-death
        // notification this is the only thing that reaps the child process during a forced exit.
        Interlocked.Exchange(ref _disposed, 1);
        _syncQueue.Writer.TryComplete();
        ResumeLeases();
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down by DisposeAsync; the kill below is still attempted.
        }

        _process.Kill();
    }

    private async Task<T?> InvokeNullableAsync<T>(TextDocument document, Func<LspClient, Task<T?>> action, CancellationToken ct)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(document);
        Touch();
        if (!await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var client = await EnsureClientAsync(ct).ConfigureAwait(false);
            if (client is null)
            {
                return null;
            }

            await SyncDocumentAsync(document, leaseHeld: true, ct).ConfigureAwait(false);
            client = Client;
            if (client is not { IsAlive: true })
            {
                return null;
            }

            try
            {
                return await action(client).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is LspProtocolException or LanguageServerCrashedException or IOException or InvalidOperationException)
            {
                LastError = ex.Message;
                _options.Log?.Invoke($"Language server request failed: {ex.Message}");
                return null;
            }
        }
        finally
        {
            ReleaseLease();
        }
    }

    private async Task<T?> InvokeAsync<T>(TextDocument document, Func<LspClient, Task<T>> action, CancellationToken ct)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(document);
        Touch();
        if (!await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var client = await EnsureClientAsync(ct).ConfigureAwait(false);
            if (client is null)
            {
                return null;
            }

            await SyncDocumentAsync(document, leaseHeld: true, ct).ConfigureAwait(false);
            client = Client;
            if (client is not { IsAlive: true })
            {
                return null;
            }

            try
            {
                return await action(client).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is LspProtocolException or LanguageServerCrashedException or IOException or InvalidOperationException)
            {
                LastError = ex.Message;
                _options.Log?.Invoke($"Language server request failed: {ex.Message}");
                return null;
            }
        }
        finally
        {
            ReleaseLease();
        }
    }

    private async Task<LspClient?> EnsureClientAsync(CancellationToken ct)
    {
        var existing = Client;
        if (existing is { IsAlive: true })
        {
            return existing;
        }

        if (Volatile.Read(ref _disposed) != 0 || InStartBackoff())
        {
            return null;
        }

        CancellationTokenSource cancelled;
        try
        {
            cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        using var linked = cancelled;
        var token = cancelled.Token;
        try
        {
            await _startGate.WaitAsync(token).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        try
        {
            existing = Client;
            if (existing is { IsAlive: true })
            {
                return existing;
            }

            if (Volatile.Read(ref _disposed) != 0 || InStartBackoff())
            {
                return null;
            }

            if (existing is not null)
            {
                await existing.DisposeAsync().ConfigureAwait(false);
                Volatile.Write(ref _client, null);
            }

            var stale = Interlocked.Exchange(ref _staleClient, null);
            if (stale is not null && !ReferenceEquals(stale, existing))
            {
                await stale.DisposeAsync().ConfigureAwait(false);
            }

            SetState(LanguageSessionState.Starting);
            Volatile.Write(ref _handshakeCompleted, 0);
            ProcessStreams streams;
            try
            {
                streams = _crashed || _process.IsRunning
                    ? await _process.RestartAsync(token).ConfigureAwait(false)
                    : _process.Start();
            }
            catch (LanguageServerNotFoundException ex)
            {
                _options.Log?.Invoke(ex.Message);
                MarkUnavailable(ex.Message);
                return null;
            }
            catch (LanguageServerCrashedException ex)
            {
                _options.Log?.Invoke(ex.Message);
                MarkUnavailable(ex.Message);
                return null;
            }
            catch (InvalidOperationException ex)
            {
                LastError = ex.Message;
                await _process.StopAsync(token).ConfigureAwait(false);
                streams = _process.Start();
            }

            return await ConnectAsync(streams, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0 || !ct.IsCancellationRequested)
        {
            // Disposal cancelled the linked token (or the caller's token is not the reason): the session is going away and
            // there is no client to hand out.
            return null;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            // Disposal tore the gate or the lifetime down while this start was on its way in.
            return null;
        }
        catch (OperationCanceledException)
        {
            // The caller gave up while the server was starting: nothing is running, so the session is stopped, not Starting.
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetState(LanguageSessionState.Stopped);
            }

            throw;
        }
        finally
        {
            _startGate.Release();
        }
    }

    private async Task<LspClient?> ConnectAsync(ProcessStreams streams, CancellationToken ct)
    {
        // The watcher belongs to one connection: a restarted server registers its watchers again.
        var watcher = new WorkspaceWatcher(
            _options.WorkspacePath,
            changes => Client is { } live ? live.DidChangeWatchedFilesAsync(changes) : ValueTask.CompletedTask,
            _options.Log is { } log ? message => log($"[{_options.LanguageId}] {message}") : null);
        Interlocked.Exchange(ref _watcher, watcher)?.Dispose();
        LspClient client;
        try
        {
            client = await LspClient.ConnectAsync(
                _process,
                streams,
                new LspClientOptions
                {
                    WorkspacePath = _options.WorkspacePath,
                    WorkspaceFolders = _options.WorkspaceFolders,
                    LanguageId = _options.LanguageId,
                    InitializationOptions = _options.InitializationOptions,
                    Settings = _options.Settings,
                    LogMessage = OnServerLog,
                    WatchersRegistered = watcher.Register,
                    WatchersUnregistered = watcher.Unregister,
                    RequestTimeout = _options.RequestTimeout,
                    TimeProvider = _options.TimeProvider,
                    PreferredPositionEncoding = _options.PositionEncoding,
                },
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller gave up while the server was still initializing: that says nothing about the server itself, so the
            // start is not a failure (and must not back off the next request) — stop the half-started process and rethrow.
            await _process.StopAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is LspProtocolException or IOException or OperationCanceledException or LanguageServerCrashedException)
        {
            _options.Log?.Invoke($"Language server '{Launch.Command}' failed to initialize: {ex.Message}");
            // The handshake gave up while the process may still be running: stop it so nothing lingers behind an
            // unavailable session until the next retry.
            await _process.StopAsync(CancellationToken.None).ConfigureAwait(false);
            MarkUnavailable(ex.Message);
            return null;
        }

        Volatile.Write(ref _handshakeCompleted, 1);
        _crashed = false;
        LastError = null;
        Interlocked.Exchange(ref _startFailures, 0);
        Volatile.Write(ref _retryAfterTicks, 0);
        client.Diagnostics.Changed += OnClientDiagnostics;
        client.RefreshRequested += OnClientRefreshRequested;
        client.BusyChanged += OnClientBusyChanged;

        // Open the Roslyn workspace and reopen previously tracked documents before publishing _client / Running so
        // listeners (such as ResumeLspLoopsAfterRecovery) never race ahead of textDocument/didOpen or solution/open.
        try
        {
            await OpenRoslynWorkspaceAsync(client).ConfigureAwait(false);
            await ReopenDocumentsAsync(client, _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        Volatile.Write(ref _client, client);
        client.Closed += OnClientClosed;
        if (client.IsClosed)
        {
            OnClientClosed(client, new LspClientClosedEventArgs(null));
            return null;
        }

        // None is explicit: the pump belongs to the session's own lifetime token, not to the request that started
        // the server - a cancelled init request must not kill the pump of a session that is already running.
        _syncPump ??= Task.Run(() => SyncLoopAsync(_lifetime.Token), CancellationToken.None);

        SetState(LanguageSessionState.Running);
        return client;
    }

    /// <summary>Names the solution (or projects) to Roslyn's server; any other server ignores this and finds its own project.</summary>
    private async Task OpenRoslynWorkspaceAsync(LspClient client)
    {
        if (!RoslynWorkspace.IsRoslyn(Launch))
        {
            return;
        }

        // Not the caller's token: the session is already live, and a request that was cancelled while it started the server
        // must not leave the server without a project for good.
        var ct = _lifetime.Token;
        var workspace = RoslynWorkspace.Locate(_options.WorkspacePath);
        try
        {
            if (workspace.Solution is { } solution)
            {
                _options.Log?.Invoke($"opening solution {solution}");
                await client.OpenSolutionAsync(LspUri.FromPath(solution), ct).ConfigureAwait(false);
            }
            else if (workspace.Projects.Count > 0)
            {
                _options.Log?.Invoke($"opening {workspace.Projects.Count} project(s) under {_options.WorkspacePath}");
                await client.OpenProjectsAsync([.. workspace.Projects.Select(LspUri.FromPath)], ct).ConfigureAwait(false);
            }
            else
            {
                _options.Log?.Invoke($"no solution or project found under {_options.WorkspacePath}; .cs files stay miscellaneous");
            }
        }
        catch (Exception ex) when (ex is LspProtocolException or IOException or OperationCanceledException)
        {
            _options.Log?.Invoke($"opening the C# workspace failed: {ex.Message}");
        }
    }

    private async Task ReopenDocumentsAsync(LspClient client, CancellationToken ct)
    {
        TextDocument[] documents;
        lock (_gate)
        {
            documents = [.. _documents.Keys];
        }

        foreach (var document in documents)
        {
            try
            {
                await ReopenDocumentAsync(client, document, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LspProtocolException or IOException)
            {
                _options.Log?.Invoke($"Failed to reopen '{document.Path}': {ex.Message}");
            }
        }
    }

    private async ValueTask ReopenDocumentAsync(LspClient client, TextDocument document, CancellationToken ct)
    {
        if (!_pending.TryGetValue(document, out var pending))
        {
            return;
        }

        await pending.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = document.Snapshot;
            await client.DidOpenAsync(document, snapshot, ct).ConfigureAwait(false);
            lock (pending)
            {
                pending.ServerVersion = snapshot.Version;
                pending.Client = client;
                pending.Count = 0;
                pending.Changes.Clear();
                pending.ForceFull = false;
                pending.Latest = snapshot;
            }

            if (document.Version != snapshot.Version)
            {
                RequestFullSync(document, pending);
            }
        }
        finally
        {
            pending.Gate.Release();
        }
    }

    private async ValueTask OpenDocumentAsync(LspClient client, TextDocument document, bool ephemeral, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_documents.ContainsKey(document))
            {
                return;
            }
        }

        var pending = new PendingSync();
        await pending.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_documents.ContainsKey(document))
                {
                    return;
                }

                _documents[document] = 0;
                if (ephemeral)
                {
                    _ephemeral[document] = Environment.TickCount64;
                }

                _pending[document] = pending;
            }

            var snapshot = document.Snapshot;
            lock (pending)
            {
                pending.Latest = snapshot;
                pending.ServerVersion = -1;
            }

            document.Changed -= OnDocumentChanged;
            document.Changed += OnDocumentChanged;
            try
            {
                await client.DidOpenAsync(document, snapshot, ct).ConfigureAwait(false);
            }
            catch
            {
                lock (_gate)
                {
                    _documents.Remove(document);
                    _ephemeral.Remove(document);
                    _pending.TryRemove(document, out _);
                    document.Changed -= OnDocumentChanged;
                }

                throw;
            }

            lock (pending)
            {
                pending.ServerVersion = snapshot.Version;
                pending.Client = client;
            }

            if (document.Version != snapshot.Version)
            {
                RequestFullSync(document, pending);
            }
        }
        finally
        {
            pending.Gate.Release();
        }
    }

    /// <summary>Queues a full-text sync of the document's current snapshot, used when queued deltas no longer align.</summary>
    private void RequestFullSync(TextDocument document, PendingSync pending)
    {
        lock (pending)
        {
            if (pending.Count == 0)
            {
                pending.Count = 1;
                pending.Latest = document.Snapshot;
            }

            pending.ForceFull = true;
            pending.Changes.Clear();
        }

        _syncQueue.Writer.TryWrite(document);
    }

    private void OnDocumentChanged(object? sender, TextChangedEventArgs change)
    {
        if (sender is not TextDocument document || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!_documents.ContainsKey(document) || !_pending.TryGetValue(document, out var pending))
            {
                return;
            }

            lock (pending)
            {
                pending.Count++;
                pending.Latest = change.New;
                if (!pending.ForceFull &&
                    pending.Changes.Count < MaxIncrementalBatch &&
                    (pending.Changes.Count == 0 || pending.Changes[^1].New.Version == change.Old.Version))
                {
                    pending.Changes.Add(change);
                }
                else
                {
                    pending.ForceFull = true;
                    pending.Changes.Clear();
                }
            }
        }

        Touch();
        _syncQueue.Writer.TryWrite(document);
    }

    private async ValueTask<TextSnapshot> SyncDocumentAsync(TextDocument document, bool leaseHeld, CancellationToken ct)
    {
        if (!_pending.TryGetValue(document, out var pending))
        {
            return document.Snapshot;
        }

        // The lease comes first: it is what keeps a recycle from swapping the client out from under the client read and
        // the crash recovery below.
        if (!leaseHeld && !await TryLeaseAsync(ct).ConfigureAwait(false))
        {
            return document.Snapshot;
        }

        try
        {
            var client = Client;
            if (client is not { IsAlive: true })
            {
                if (State is LanguageSessionState.Unavailable or LanguageSessionState.Disposed ||
                    (State == LanguageSessionState.Stopped && !_crashed))
                {
                    return document.Snapshot;
                }

                client = await EnsureClientAsync(ct).ConfigureAwait(false);
                if (client is not { IsAlive: true })
                {
                    return document.Snapshot;
                }
            }

            try
            {
                return await SendPendingAsync(document, pending, client, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is LspProtocolException or IOException or InvalidOperationException)
            {
                _options.Log?.Invoke($"Language server sync failed: {ex.Message}");
                return document.Snapshot;
            }
        }
        finally
        {
            if (!leaseHeld)
            {
                ReleaseLease();
            }
        }
    }

    /// <summary>Sends one immutable cutoff batch: contiguous incremental deltas when they still align, otherwise the cutoff snapshot's full text.</summary>
    private async ValueTask<TextSnapshot> SendPendingAsync(TextDocument document, PendingSync pending, LspClient client, CancellationToken ct)
    {
        await pending.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_pending.TryGetValue(document, out var current) || !ReferenceEquals(current, pending))
            {
                return document.Snapshot;
            }

            TextChangedEventArgs[]? batch;
            TextSnapshot snapshot;
            lock (pending)
            {
                if (pending.Count == 0 || !ReferenceEquals(pending.Client, client))
                {
                    return pending.Latest;
                }

                batch = !pending.ForceFull &&
                    pending.Changes.Count > 0 &&
                    pending.Changes[0].Old.Version == pending.ServerVersion
                    ? [.. pending.Changes]
                    : null;
                snapshot = pending.Latest;
                pending.Count = 0;
                pending.Changes.Clear();
                pending.ForceFull = false;
            }

            Touch();
            try
            {
                if (batch is not null && client.Capabilities.SupportsIncrementalSync)
                {
                    await client.DidChangeBatchAsync(document, batch, ct).ConfigureAwait(false);
                    var finalSnapshot = batch[^1].New;
                    lock (pending)
                    {
                        pending.ServerVersion = finalSnapshot.Version;
                    }

                    return finalSnapshot;
                }
                else
                {
                    await client.DidChangeFullAsync(document, snapshot, ct).ConfigureAwait(false);
                    lock (pending)
                    {
                        pending.ServerVersion = snapshot.Version;
                    }

                    return snapshot;
                }
            }
            catch
            {
                lock (pending)
                {
                    pending.ForceFull = true;
                    pending.Changes.Clear();
                    if (pending.Count == 0)
                    {
                        pending.Count = 1;
                        pending.Latest = document.Snapshot;
                    }
                }

                throw;
            }
        }
        finally
        {
            pending.Gate.Release();
        }
    }

    private async Task SyncLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var document in _syncQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!_pending.TryGetValue(document, out var pending))
                {
                    continue;
                }

                try
                {
                    await SyncDocumentAsync(document, leaseHeld: false, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnClientDiagnostics(object? sender, DiagnosticsChangedEventArgs e)
    {
        if (e.Removed)
        {
            Diagnostics.Remove(e.Snapshot.Uri);
        }
        else
        {
            Diagnostics.Update(e.Snapshot.Uri, e.Snapshot.Version, e.Snapshot.Diagnostics);
        }

        DiagnosticsChanged?.Invoke(this, e);
    }

    private void OnClientBusyChanged(bool busy) => BusyChanged?.Invoke(this, busy);

    private void OnClientRefreshRequested(string method)
    {
        if (string.Equals(method, "workspace/diagnostic/refresh", StringComparison.Ordinal))
        {
            DiagnosticsRefreshRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (string.Equals(method, "workspace/semanticTokens/refresh", StringComparison.Ordinal))
        {
            SemanticTokensRefreshRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (string.Equals(method, "workspace/inlayHint/refresh", StringComparison.Ordinal))
        {
            InlayHintsRefreshRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (string.Equals(method, "workspace/codeAction/refresh", StringComparison.Ordinal))
        {
            CodeActionsRefreshRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnClientClosed(object? sender, LspClientClosedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // LspClient.DisposeAsync unsubscribes before closing, so any Closed event reaching here while the session is alive
        // — including a clean stdout EOF where e.Reason is null — means the server exited unexpectedly.
        if (sender is LspClient closed && ReferenceEquals(Interlocked.CompareExchange(ref _client, null, closed), closed))
        {
            Interlocked.Exchange(ref _staleClient, closed);
        }

        _crashed = true;
        Interlocked.Increment(ref _restartCount);
        _options.Log?.Invoke($"Language server '{Launch.Command}' stopped: {e.Reason?.Message ?? "connection closed"}");
        SetState(LanguageSessionState.Stopped);
    }

    private void OnServerLog(string message) => _options.Log?.Invoke($"[{_options.LanguageId}] {message}");

    /// <summary>Most stderr lines of one session that reach the host's log; a chatty server (one line per request) must not flood it, the ring keeps the recent ones for error reports.</summary>
    private const int MaxLoggedStderrLines = 200;

    private int _loggedStderrLines;

    private void OnServerStderr(string line)
    {
        if (Interlocked.Increment(ref _loggedStderrLines) <= MaxLoggedStderrLines)
        {
            _options.Log?.Invoke($"[{_options.LanguageId}] stderr: {line}");
        }
    }

    private void OnProcessExited(object? sender, LanguageServerExitedEventArgs e)
    {
        if (e.Expected || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _crashed = true;
        if (Volatile.Read(ref _handshakeCompleted) == 0)
        {
            var reason = $"the server exited with code {e.ExitCode} before the initialize handshake completed";
            _options.Log?.Invoke($"Language server '{Launch.Command}' failed to initialize: {reason}");
            MarkUnavailable(reason);
            return;
        }

        SetState(LanguageSessionState.Stopped);
    }

    private void SetState(LanguageSessionState state)
    {
        lock (_gate)
        {
            if (_state == state)
            {
                return;
            }

            _state = state;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class PendingSync
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>The latest snapshot observed for the document; the cutoff of the next batch.</summary>
        public TextSnapshot Latest { get; set; } = TextSnapshot.Empty;

        /// <summary>Ordered contiguous deltas since <see cref="ServerVersion"/>; flushed as one incremental batch when aligned.</summary>
        public List<TextChangedEventArgs> Changes { get; } = [];

        /// <summary>Version of the snapshot the server currently has for this document; -1 when unknown.</summary>
        public int ServerVersion { get; set; } = -1;

        /// <summary>The client the document is currently open on; deltas are never sent to another client.</summary>
        public LspClient? Client { get; set; }

        public int Count { get; set; }

        public bool ForceFull { get; set; }
    }
}
