using Forge.Editor.Lsp;
using Forge.Editor.Text;
using Forge.IO;

namespace Forge.Editor.Languages;

public sealed record LanguageSessionPoolOptions
{
    /// <summary>A session with no open documents, no active work and no activity for this long is shut down by the background sweep.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(4);

    /// <summary>
    /// Most Roslyn language-server processes kept alive at once. Roslyn starts one process per worktree and each holds
    /// hundreds of megabytes; starting another recycles the least recently used quiet Roslyn session. Zero or less
    /// turns the cap off.
    /// </summary>
    public int MaxRoslynSessions { get; init; } = 2;

    /// <summary>
    /// A server holding more private memory than this is replaced by a fresh process while it is quiet (see
    /// <see cref="LanguageSessionPool.RecycleBloatedSessionsAsync"/>); zero or less turns the rule off. Roslyn has no cap of its
    /// own and a long session with many files open has been measured at over a gigabyte, against a ~300 MB baseline.
    /// </summary>
    public long HighWaterBytes { get; init; } = 700L * 1024 * 1024;

    /// <summary>How long a server must have had no request before its high water may replace it: never in the middle of a keystroke. The recycle itself counts as activity, so this is also the interval between two recycles. Zero allows the next sweep.</summary>
    public TimeSpan RecycleQuiet { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Clock for the sessions' time windows (readiness, backoff), injectable so tests need no real waiting.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public RestartPolicy RestartPolicy { get; init; } = new();

    public Action<string>? Log { get; init; }

    /// <summary>
    /// Resolves the language registry for a specific workspace (global config + that workspace's <c>.forge/languages.json</c>
    /// + discovered servers). When null, every workspace shares the pool's default <see cref="LanguageSessionPool.Registry"/>.
    /// </summary>
    public Func<string, CancellationToken, ValueTask<LanguageRegistry>>? RegistryForWorkspace { get; init; }

    /// <summary>Optional process factory for every session created by this pool; null uses <see cref="LanguageServerProcess.DefaultFactory"/>.</summary>
    public Func<LanguageServerLaunch, RestartPolicy, LanguageServerProcess>? ProcessFactory { get; init; }
}

/// <summary>
/// Lazy per-workspace language server sessions keyed by (workspace, language). Sessions start on first use, are reused
/// afterwards and are shut down when they stay idle past <see cref="LanguageSessionPoolOptions.IdleTimeout"/>.
/// </summary>
public sealed class LanguageSessionPool : IAsyncDisposable
{
    private (string Failed, string Reason)? _lastFailure;

    private readonly object _gate = new();
    private readonly Dictionary<SessionKey, SessionSlot> _sessions = [];
    private readonly Dictionary<SessionKey, StartFailure> _startFailures = [];
    private readonly Dictionary<string, LanguageRegistry> _workspaceRegistries = new(WorkspacePath.Comparer);
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly LanguageSessionPoolOptions _options;
    private readonly Task? _sweep;

    private int _disposed;

    public LanguageSessionPool(LanguageRegistry registry, LanguageSessionPoolOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        Registry = registry;
        _options = options ?? new LanguageSessionPoolOptions();
        if (_options.SweepInterval > TimeSpan.Zero && (_options.IdleTimeout > TimeSpan.Zero || _options.HighWaterBytes > 0))
        {
            _sweep = Task.Run(() => SweepAsync(_lifetime.Token));
        }
    }

    public LanguageRegistry Registry { get; }

    /// <summary>
    /// A session was created and stored, so it now owns a diagnostics store and a document set. Raised outside the pool's
    /// lock, on the thread that started the session.
    /// </summary>
    public event EventHandler<LanguageSession>? SessionStarted;

    /// <summary>
    /// A session was shut down and forgotten — closed on request, retired by the idle sweep or disposed with the pool.
    /// </summary>
    public event EventHandler<LanguageSession>? SessionClosed;

    /// <summary>
    /// The server discovered for a language could not start, so the one the user configured serves it instead. Raised outside
    /// the pool's lock, once per session start.
    /// </summary>
    public event EventHandler<ServerFallbackEventArgs>? ServerFellBack;

    public IReadOnlyList<LanguageSession> Sessions
    {
        get
        {
            lock (_gate)
            {
                return [.. _sessions.Values.Where(static slot => !slot.Retired).Select(static slot => slot.Session)];
            }
        }
    }

    public int SessionCount
    {
        get
        {
            lock (_gate)
            {
                return _sessions.Count;
            }
        }
    }

    /// <summary>Returns the cached registry for <paramref name="workspacePath"/>, or the default registry before it has been resolved.</summary>
    public LanguageRegistry GetRegistry(string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || _options.RegistryForWorkspace is null)
        {
            return Registry;
        }

        var normalized = NormalizeWorkspace(workspacePath);
        lock (_gate)
        {
            return _workspaceRegistries.TryGetValue(normalized, out var cached) ? cached : Registry;
        }
    }

    /// <summary>
    /// The workspace-specific registry (including its <c>.forge/languages.json</c>) as composed, without touching the cache.
    /// A caller that must see the file as it is now asks this: the cache lives for as long as the workspace is open, so a
    /// config written while it runs is invisible to <see cref="GetRegistryAsync"/>. The path is normalized here, so no caller
    /// can ask about a directory spelled one way while the editor uses another.
    /// </summary>
    public async ValueTask<LanguageRegistry> ComposeRegistryAsync(string? workspacePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || _options.RegistryForWorkspace is not { } resolver)
        {
            return Registry;
        }

        return await resolver(NormalizeWorkspace(workspacePath), ct).ConfigureAwait(false);
    }

    /// <summary>Resolves and caches the workspace-specific registry (including its <c>.forge/languages.json</c>).</summary>
    public async ValueTask<LanguageRegistry> GetRegistryAsync(string? workspacePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || _options.RegistryForWorkspace is null)
        {
            return Registry;
        }

        var normalized = NormalizeWorkspace(workspacePath);
        lock (_gate)
        {
            if (_workspaceRegistries.TryGetValue(normalized, out var cached))
            {
                return cached;
            }
        }

        var resolved = await ComposeRegistryAsync(normalized, ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed == 0)
            {
                _workspaceRegistries[normalized] = resolved;
            }
        }

        return resolved;
    }

    public async Task<LanguageSession?> GetSessionAsync(string? languageId, string workspacePath, CancellationToken ct = default)
    {
        var registry = await GetRegistryAsync(workspacePath, ct).ConfigureAwait(false);
        var language = registry.GetById(languageId);
        return language is null ? null : await GetSessionAsync(language, workspacePath, ct).ConfigureAwait(false);
    }

    public async Task<LanguageSession?> GetSessionAsync(LanguageDefinition language, string workspacePath, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(language);
        if (language.Server is null || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        var key = new SessionKey(NormalizeWorkspace(workspacePath), language.Id);
        var existing = Find(key);
        if (existing is not null)
        {
            return existing;
        }

        if (InStartBackoff(key))
        {
            return null;
        }

        LanguageSession? created = null;
        ServerFallbackEventArgs? fellBack = null;
        List<LanguageSession>? evicted = null;
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            existing = Find(key);
            if (existing is not null)
            {
                return existing;
            }

            if (InStartBackoff(key))
            {
                return null;
            }

            var session = await StartAsync(language, key.Workspace, ct).ConfigureAwait(false);
            if (session is null && language.Fallback is { Server: not null } fallback &&
                !(fallback.Server.Command == language.Server.Command && fallback.Server.Arguments.SequenceEqual(language.Server.Arguments)))
            {
                var (failed, reason) = _lastFailure ?? (language.Server.Command, string.Empty);
                _options.Log?.Invoke($"discovered server '{failed}' for {language.Id} did not start ({reason}); using the configured '{fallback.Server!.Command}'");
                session = await StartAsync(fallback, key.Workspace, ct).ConfigureAwait(false);
                if (session is not null)
                {
                    fellBack = new ServerFallbackEventArgs(language.Id, failed, fallback.Server.Command, reason);
                }
            }

            if (session is null)
            {
                RecordStartFailure(key);
                return null;
            }

            var kept = false;
            lock (_gate)
            {
                if (_disposed == 0)
                {
                    _sessions[key] = new SessionSlot(session);
                    _startFailures.Remove(key);
                    kept = true;
                    evicted = EvictRoslynOverLimitLocked(key);
                }
            }

            if (!kept)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            created = session;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is LanguageServerNotFoundException or LanguageServerCrashedException or IOException)
        {
            _options.Log?.Invoke($"Language session for '{language.Id}' is unavailable: {ex.Message}");
            return null;
        }
        finally
        {
            _startGate.Release();
        }

        // Raised after the start gate is released: a subscriber may start another language's session from its handler, and
        // SemaphoreSlim is not reentrant.
        if (created is not null)
        {
            NotifySessionStarted(created);
            if (fellBack is not null)
            {
                NotifyServerFellBack(fellBack);
            }
        }

        if (evicted is not null)
        {
            foreach (var doomed in evicted)
            {
                NotifySessionClosed(doomed);
                try
                {
                    await doomed.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _options.Log?.Invoke($"Failed to dispose an evicted language session: {ex.Message}");
                }
            }
        }

        return created;
    }

    /// <summary>Shuts the least recently used quiet Roslyn sessions beyond the configured cap. Called under the gate.</summary>
    private List<LanguageSession>? EvictRoslynOverLimitLocked(SessionKey keep)
    {
        var cap = _options.MaxRoslynSessions;
        if (cap <= 0)
        {
            return null;
        }

        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        List<(SessionKey Key, SessionSlot Slot)>? roslyn = null;
        foreach (var (key, slot) in _sessions)
        {
            if (!slot.Retired && RoslynWorkspace.IsRoslyn(slot.Session.Launch))
            {
                (roslyn ??= []).Add((key, slot));
            }
        }

        if (roslyn is null || roslyn.Count <= cap)
        {
            return null;
        }

        roslyn.Sort(static (left, right) => left.Slot.Session.LastUsedAt.CompareTo(right.Slot.Session.LastUsedAt));
        List<LanguageSession>? evicted = null;
        foreach (var (key, slot) in roslyn)
        {
            if (roslyn.Count - (evicted?.Count ?? 0) <= cap)
            {
                break;
            }

            var session = slot.Session;
            if (key.Equals(keep)
                || session.HasActiveWork
                || session.EditorOpenDocumentCount > 0
                || nowTicks - slot.HandoffTicks < HandoffGrace.Ticks)
            {
                continue;
            }

            slot.Retired = true;
            _sessions.Remove(key);
            (evicted ??= []).Add(session);
        }

        return evicted;
    }

    /// <summary>A started session for <paramref name="language"/>, or null (the reason is kept for the caller) when its server does not come up.</summary>
    private async Task<LanguageSession?> StartAsync(LanguageDefinition language, string workspace, CancellationToken ct)
    {
        var server = language.Server!;
        var session = new LanguageSession(
            new LanguageServerLaunch(server.Command, server.Arguments, server.Environment, workspace),
            new LanguageSessionOptions
            {
                WorkspacePath = workspace,
                LanguageId = language.Id,
                InitializationOptions = language.InitializationOptions,
                Settings = language.Settings,
                ServerOrigin = language.ServerOrigin,
                RestartPolicy = _options.RestartPolicy,
                RequestTimeout = _options.RequestTimeout,
                TimeProvider = _options.TimeProvider,
                ProcessFactory = _options.ProcessFactory,
                Log = _options.Log,
            });

        bool started;
        try
        {
            started = await session.TryStartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // The session was never stored: every exceptional exit (cancellation or a process that could not be started at all)
            // releases it so its gate, lifetime and process subscriptions do not survive the request.
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (started)
        {
            return session;
        }

        _lastFailure = (server.Command, session.LastError ?? string.Empty);
        await session.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>Detects the language of a document, marks it and opens it in its session.</summary>
    public async Task<LanguageSession?> OpenDocumentAsync(string workspacePath, TextDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var registry = await GetRegistryAsync(workspacePath, ct).ConfigureAwait(false);
        var languageId = document.LanguageId ?? registry.DetectLanguageId(document.Path);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var session = await GetSessionAsync(languageId, workspacePath, ct).ConfigureAwait(false);
            if (session is null)
            {
                return null;
            }

            if (!await session.TryLeaseAsync(ct).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                document.LanguageId ??= languageId;
                await session.OpenLeasedAsync(document, ct).ConfigureAwait(false);
                return session;
            }
            finally
            {
                session.ReleaseLease();
            }
        }

        return null;
    }

    public async ValueTask CloseDocumentAsync(string workspacePath, TextDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var languageId = document.LanguageId ?? GetRegistry(workspacePath).DetectLanguageId(document.Path);
        var key = new SessionKey(NormalizeWorkspace(workspacePath), languageId ?? string.Empty);
        LanguageSession? session;
        lock (_gate)
        {
            session = _sessions.TryGetValue(key, out var slot) && !slot.Retired ? slot.Session : null;
        }

        if (session is null)
        {
            return;
        }

        // CloseAsync always runs: it drops the document from the session's tracking and subscriptions before it even tries a
        // lease for didClose, so a detached or recycling session does not keep the document alive as an open editor document.
        await session.CloseAsync(document, ct).ConfigureAwait(false);
    }

    /// <summary>Shuts one session down and forgets it, e.g. when a workspace closes.</summary>
    public async ValueTask CloseSessionAsync(string? languageId, string workspacePath)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        LanguageSession? session = null;
        var key = new SessionKey(NormalizeWorkspace(workspacePath), languageId ?? string.Empty);
        await _startGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                _startFailures.Remove(key);
                if (!_sessions.Remove(key, out var slot))
                {
                    return;
                }

                slot.Retired = true;
                session = slot.Session;
            }
        }
        finally
        {
            _startGate.Release();
        }

        NotifySessionClosed(session);
        await session.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Stops every session of a workspace, serializing with any in-flight session start for that workspace.</summary>
    public async ValueTask CloseWorkspaceAsync(string workspacePath)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var workspace = NormalizeWorkspace(workspacePath);
        List<LanguageSession> sessions = [];
        await _startGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                _workspaceRegistries.Remove(workspace);
                List<SessionKey>? failedKeys = null;
                foreach (var failedKey in _startFailures.Keys)
                {
                    if (string.Equals(failedKey.Workspace, workspace, WorkspacePath.Comparison))
                    {
                        (failedKeys ??= []).Add(failedKey);
                    }
                }

                if (failedKeys is not null)
                {
                    foreach (var failedKey in failedKeys)
                    {
                        _startFailures.Remove(failedKey);
                    }
                }

                List<SessionKey>? keys = null;
                foreach (var (key, slot) in _sessions)
                {
                    if (!string.Equals(key.Workspace, workspace, WorkspacePath.Comparison))
                    {
                        continue;
                    }

                    slot.Retired = true;
                    sessions.Add(slot.Session);
                    (keys ??= []).Add(key);
                }

                if (keys is not null)
                {
                    foreach (var key in keys)
                    {
                        _sessions.Remove(key);
                    }
                }
            }
        }
        finally
        {
            _startGate.Release();
        }

        foreach (var session in sessions)
        {
            NotifySessionClosed(session);
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lifetime.Cancel();
        if (_sweep is not null)
        {
            try
            {
                await _sweep.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        List<LanguageSession> sessions;
        lock (_gate)
        {
            sessions = [.. _sessions.Values.Select(static slot => slot.Session)];
            foreach (var slot in _sessions.Values)
            {
                slot.Retired = true;
            }
        }

        foreach (var session in sessions)
        {
            NotifySessionClosed(session);
        }

        await Task.WhenAll(sessions.Select(static session => session.DisposeAsync().AsTask())).ConfigureAwait(false);

        lock (_gate)
        {
            // The slots stay reachable for Abort() until every graceful shutdown has finished: a forced exit during that wait
            // must still find and kill the child processes.
            _sessions.Clear();
            _startFailures.Clear();
            _workspaceRegistries.Clear();
        }

        _startGate.Dispose();
        _lifetime.Dispose();
    }

    /// <summary>
    /// Kills every running server at once without the LSP shutdown handshake: the last-resort teardown for a process that is
    /// already going away and cannot wait for a graceful exit.
    /// </summary>
    public void Abort()
    {
        Interlocked.Exchange(ref _disposed, 1);
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // DisposeAsync already completed its teardown.
        }

        List<LanguageSession> sessions;
        lock (_gate)
        {
            sessions = [.. _sessions.Values.Select(static slot => slot.Session)];
            foreach (var slot in _sessions.Values)
            {
                slot.Retired = true;
            }

            _sessions.Clear();
        }

        // Every process dies before any subscriber runs: a throwing subscriber must not leave the rest running.
        foreach (var session in sessions)
        {
            session.Abort();
        }

        foreach (var session in sessions)
        {
            NotifySessionClosed(session);
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                // One session that fails to stop must not end the sweep for the rest of the process: this timer is the only thing
                // that ever retires an idle server or replaces a bloated one.
                try
                {
                    await SweepIdleSessionsAsync(ct).ConfigureAwait(false);
                    await RecycleBloatedSessionsAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _options.Log?.Invoke($"the language server sweep failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Replaces the servers that have grown past <see cref="LanguageSessionPoolOptions.HighWaterBytes"/> while quiet. Roslyn has no
    /// memory cap and keeps what it analyzed, so a long editing session grows to a size the OS pages around and only a new
    /// process gives it back; the cost is one cold start (seconds of re-analysis) paid while nobody is asking. The session, its
    /// slot, its diagnostics store and its open documents all survive: only the process is new.
    /// </summary>
    internal async Task RecycleBloatedSessionsAsync(CancellationToken ct = default)
    {
        var highWater = _options.HighWaterBytes;
        if (highWater <= 0)
        {
            return;
        }

        ct.ThrowIfCancellationRequested();
        var quiet = _options.RecycleQuiet > TimeSpan.Zero ? _options.RecycleQuiet : TimeSpan.Zero;
        var cutoff = DateTimeOffset.UtcNow - quiet;
        List<LanguageSession>? bloated = null;
        lock (_gate)
        {
            foreach (var slot in _sessions.Values)
            {
                if (slot.Retired)
                {
                    continue;
                }

                var session = slot.Session;
                if (session.HasActiveWork || session.LastUsedAt > cutoff || session.PrivateBytes < highWater)
                {
                    continue;
                }

                (bloated ??= []).Add(session);
            }
        }

        if (bloated is null)
        {
            return;
        }

        foreach (var session in bloated)
        {
            var before = session.PrivateBytes;
            try
            {
                var recycled = await session.RecycleAsync(ct).ConfigureAwait(false);
                _options.Log?.Invoke(recycled
                    ? $"recycled {(session.LanguageId ?? "language")} server at {before / (1024 * 1024)} MB private, {session.OpenDocuments.Count} document(s) reopened"
                    : $"recycled {(session.LanguageId ?? "language")} server at {before / (1024 * 1024)} MB private left it unavailable");
            }
            catch (Exception ex) when (ex is LspProtocolException or IOException or InvalidOperationException)
            {
                _options.Log?.Invoke($"recycling the {(session.LanguageId ?? "language")} server failed: {ex.Message}");
            }
        }
    }

    private static readonly TimeSpan EphemeralDocumentTtl = TimeSpan.FromSeconds(60);

    /// <summary>Shuts down sessions idle past the idle timeout; the pool also does this on its own schedule.</summary>
    public async Task SweepIdleSessionsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        List<LanguageSession>? active = null;
        lock (_gate)
        {
            foreach (var slot in _sessions.Values)
            {
                if (!slot.Retired)
                {
                    (active ??= []).Add(slot.Session);
                }
            }
        }

        if (active is not null)
        {
            foreach (var session in active)
            {
                await session.EvictExpiredEphemeralAsync(EphemeralDocumentTtl, ct).ConfigureAwait(false);
            }
        }

        var cutoff = DateTimeOffset.UtcNow - _options.IdleTimeout;
        List<LanguageSession>? idle = null;
        lock (_gate)
        {
            List<SessionKey>? keys = null;
            foreach (var (key, slot) in _sessions)
            {
                if (slot.Retired)
                {
                    continue;
                }

                var session = slot.Session;
                if (session.HasActiveWork || session.EditorOpenDocumentCount > 0)
                {
                    continue;
                }

                // A server that gave up cannot answer again until a request retries it: with no document holding it open there
                // is nothing to keep, so it leaves at once instead of outliving the idle grace.
                if (session.LastUsedAt > cutoff && session.State != LanguageSessionState.Unavailable)
                {
                    continue;
                }

                slot.Retired = true;
                (keys ??= []).Add(key);
                (idle ??= []).Add(session);
            }

            if (keys is not null)
            {
                foreach (var key in keys)
                {
                    _sessions.Remove(key);
                }
            }
        }

        if (idle is null)
        {
            return;
        }

        foreach (var session in idle)
        {
            NotifySessionClosed(session);
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LspProtocolException or IOException or InvalidOperationException)
            {
                _options.Log?.Invoke($"Failed to dispose an idle language session: {ex.Message}");
            }
        }
    }

    private LanguageSession? Find(SessionKey key)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(key, out var slot))
            {
                return null;
            }

            if (!slot.Retired && slot.Session.State != LanguageSessionState.Disposed)
            {
                slot.Session.Touch();
                slot.HandoffTicks = DateTimeOffset.UtcNow.UtcTicks;
                return slot.Session;
            }

            _sessions.Remove(key);
            return null;
        }
    }

    private bool InStartBackoff(SessionKey key)
    {
        lock (_gate)
        {
            return _startFailures.TryGetValue(key, out var failure) && DateTimeOffset.UtcNow.UtcTicks < failure.NextAttemptTicks;
        }
    }

    private void RecordStartFailure(SessionKey key)
    {
        lock (_gate)
        {
            var count = _startFailures.TryGetValue(key, out var existing) ? existing.Count + 1 : 1;
            var delay = StartFailureDelay(count);
            _startFailures[key] = new StartFailure(count, DateTimeOffset.UtcNow.UtcTicks + delay.Ticks);
        }
    }

    private static readonly TimeSpan StartFailureInitialDelay = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan StartFailureMaxDelay = TimeSpan.FromMinutes(5);

    private static TimeSpan StartFailureDelay(int count)
    {
        var milliseconds = StartFailureInitialDelay.TotalMilliseconds * Math.Pow(2, Math.Min(count - 1, 16));
        return TimeSpan.FromMilliseconds(Math.Min(StartFailureMaxDelay.TotalMilliseconds, milliseconds));
    }

    private static string NormalizeWorkspace(string workspacePath) =>
        WorkspacePath.ResolveRealPath(string.IsNullOrWhiteSpace(workspacePath)
            ? Directory.GetCurrentDirectory()
            : workspacePath);

    private sealed class SessionSlot(LanguageSession session)
    {
        public LanguageSession Session { get; } = session;

        public bool Retired { get; set; }

        /// <summary>When <see cref="GetSessionAsync"/> last handed the session to a caller that has not leased it yet.</summary>
        public long HandoffTicks { get; set; }
    }

    private static readonly TimeSpan HandoffGrace = TimeSpan.FromSeconds(1);

    private void NotifySessionStarted(LanguageSession session)
    {
        try
        {
            SessionStarted?.Invoke(this, session);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _options.Log?.Invoke($"the session-started handler failed: {exception.Message}");
        }
    }

    private void NotifySessionClosed(LanguageSession session)
    {
        try
        {
            SessionClosed?.Invoke(this, session);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _options.Log?.Invoke($"the session-closed handler failed: {exception.Message}");
        }
    }

    private void NotifyServerFellBack(ServerFallbackEventArgs args)
    {
        try
        {
            ServerFellBack?.Invoke(this, args);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _options.Log?.Invoke($"the server-fallback handler failed: {exception.Message}");
        }
    }

    private readonly record struct StartFailure(int Count, long NextAttemptTicks);

    private readonly record struct SessionKey(string Workspace, string LanguageId)
    {
        public bool Equals(SessionKey other) =>
            string.Equals(Workspace, other.Workspace, WorkspacePath.Comparison) &&
            string.Equals(LanguageId, other.LanguageId, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() => HashCode.Combine(
            WorkspacePath.Comparer.GetHashCode(Workspace),
            StringComparer.OrdinalIgnoreCase.GetHashCode(LanguageId));
    }
}

/// <summary>A discovered language server did not start and the one the user configured took its place.</summary>
public sealed class ServerFallbackEventArgs(string languageId, string failedCommand, string usedCommand, string reason) : EventArgs
{
    public string LanguageId { get; } = languageId;

    public string FailedCommand { get; } = failedCommand;

    public string UsedCommand { get; } = usedCommand;

    public string Reason { get; } = reason;
}
