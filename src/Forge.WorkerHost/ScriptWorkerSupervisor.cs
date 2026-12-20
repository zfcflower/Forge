using System.Collections.Concurrent;
using System.Diagnostics;
using Forge.Abstractions.Logging;
using Forge.Worker.Contracts;

namespace Forge.WorkerHost;

public sealed record ScriptRunRequest
{
    public string Code { get; init; } = string.Empty;

    public WorkerCallContext Context { get; init; } = new();

    public IReadOnlyList<WorkerToolDeclaration> Tools { get; init; } = [];

    public WorkerExecutionOptions Options { get; init; } = new();

    /// <summary>
    /// Hard deadline handed to the worker (the caller's execution budget plus the approval-wait allowance). The supervisor
    /// adds a short grace period before killing a wedged process tree.
    /// </summary>
    public int TimeoutMilliseconds { get; init; } = 60_000;
}

public sealed record ScriptRunResult(bool IsError, string Content, bool RequiresTermination = false);

/// <summary>
/// Owns the script-mode worker lifecycle: one single-use execution worker per script, bounded concurrency, one optional
/// blank pre-warmed worker created only after the first run, and idle disposal. Script compilation runs in a separate
/// long-lived compile worker so Roslyn stays warm and its bounded compilation cache survives across run_code calls while
/// every script still executes in a fresh single-use process. Every inner call is relayed to the supplied control-plane
/// callback with the run identity bound by the request.
/// </summary>
public sealed class ScriptWorkerSupervisor : IAsyncDisposable
{
    private const int MaxTimeoutMilliseconds = 1_200_000;
    private const int EscapeGraceMilliseconds = 2_000;
    private static readonly TimeSpan CompileCancellationGrace = TimeSpan.FromSeconds(4);

    private readonly string executable;
    private readonly string? dataDirectory;
    private readonly long? gcHeapHardLimitBytes;
    private readonly int maxConcurrent;
    private readonly int prewarmTarget;
    private readonly TimeSpan prewarmIdleTimeout;
    private readonly SemaphoreSlim slots;
    private readonly SemaphoreSlim compileStartGate = new(1, 1);
    private readonly Lock gate = new();
    private readonly Queue<WorkerHandle> ready = new();
    private readonly List<Prewarm> inflightPrewarms = [];
    private readonly List<WorkerHandle> activeHandles = [];
    private readonly List<RetiringWorker> retiringWorkers = [];
    private readonly HostCompileCache compileCache = new();
    private readonly ConcurrentDictionary<string, ToolDispatch> active = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Timer idleTimer;
    private WorkerHandle? compileWorker;
    private long compileLastUsed;
    private int compileBusy;
    private int used;
    private int activeRuns;
    private TaskCompletionSource? activeDrained;
    private long lastReadyAt;
    private int disposed;

    public ScriptWorkerSupervisor(
        string executable,
        string? dataDirectory = null,
        long? gcHeapHardLimitBytes = null,
        int maxConcurrent = 4,
        int prewarmTarget = 1,
        TimeSpan? prewarmIdleTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrent, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(prewarmTarget, 0);
        if (prewarmTarget > maxConcurrent)
        {
            throw new ArgumentOutOfRangeException(nameof(prewarmTarget), "prewarmTarget must not exceed maxConcurrent.");
        }

        this.executable = executable;
        this.dataDirectory = dataDirectory;
        this.gcHeapHardLimitBytes = gcHeapHardLimitBytes;
        this.maxConcurrent = maxConcurrent;
        this.prewarmTarget = prewarmTarget;
        this.prewarmIdleTimeout = prewarmIdleTimeout is { } idle && idle > TimeSpan.Zero
            ? idle
            : TimeSpan.FromMinutes(3);
        slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        idleTimer = new Timer(static state => ((ScriptWorkerSupervisor)state!).OnIdleTick(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public async Task<ScriptRunResult> ExecuteAsync(
        ScriptRunRequest request,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> toolHandler,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(toolHandler);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return new ScriptRunResult(true, "The script was not run: the source is empty.");
        }

        if (request.Context is null || string.IsNullOrWhiteSpace(request.Context.RunId))
        {
            return new ScriptRunResult(true, "The script was not run: the run context is missing.");
        }

        if (request.TimeoutMilliseconds <= 0)
        {
            return new ScriptRunResult(true, "The script was not run: the timeout must be positive.");
        }

        var timeout = Math.Clamp(request.TimeoutMilliseconds, 1, MaxTimeoutMilliseconds);
        using var runLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        var context = request.Context;
        var dispatch = new ToolDispatch(context, toolHandler);
        var accepted = false;
        var slotsHeld = false;
        var retireInBackground = false;
        var handle = default(WorkerHandle);
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                activeRuns++;
                accepted = true;
            }

            if (!active.TryAdd(context.RunId, dispatch))
            {
                return new ScriptRunResult(true, $"The script was not run: run '{context.RunId}' already has a live execution.");
            }

            using var hostDeadline = CancellationTokenSource.CreateLinkedTokenSource(runLifetime.Token);
            hostDeadline.CancelAfter(timeout + EscapeGraceMilliseconds);

            // Overlap blank script-worker startup with Roslyn compilation when the host compile cache misses.
            var options = request.Options ?? new WorkerExecutionOptions();
            var cacheKey = new CompileCacheKey(request.Code, options);
            CompileScriptResponse compile;
            if (options.CompilationCacheCapacity > 0 && compileCache.TryGet(cacheKey, out var cachedCompile))
            {
                compile = cachedCompile;
            }
            else
            {
                if (prewarmTarget > 0)
                {
                    Volatile.Write(ref used, 1);
                    EnsurePrewarmed();
                }

                compile = await CompileScriptAsync(request.Code, options, cacheKey, hostDeadline.Token).ConfigureAwait(false);
            }

            if (!compile.Ok)
            {
                return new ScriptRunResult(true, compile.Error ?? "The script did not compile.");
            }

            if (compile.Image is not { Length: > 0 } image || compile.Descriptor is null)
            {
                return new ScriptRunResult(true, "The script compiler returned no executable image.");
            }

            try
            {
                await slots.WaitAsync(runLifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                ObjectDisposedException.ThrowIf(lifetime.IsCancellationRequested, this);
                throw;
            }

            slotsHeld = true;
            handle = await AcquireAsync(runLifetime.Token).ConfigureAwait(false);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                activeHandles.Add(handle);
            }

            var payload = new ExecuteScriptRequest
            {
                Image = image,
                Descriptor = compile.Descriptor,
                Context = context,
                TimeoutMilliseconds = Math.Min(int.MaxValue - EscapeGraceMilliseconds, timeout),
                Tools = request.Tools ?? [],
                Options = request.Options ?? new WorkerExecutionOptions(),
            };
            try
            {
                var response = await handle.Channel.RequestAsync<ExecuteScriptRequest, ExecuteScriptResponse>(
                    WorkerProtocol.OperationExecuteScript,
                    payload,
                    WorkerJsonContext.Default.ExecuteScriptRequest,
                    WorkerJsonContext.Default.ExecuteScriptResponse,
                    hostDeadline.Token).ConfigureAwait(false);
                retireInBackground = !response.RequiresTermination;
                return new ScriptRunResult(response.IsError, response.Content, response.RequiresTermination);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                ObjectDisposedException.ThrowIf(lifetime.IsCancellationRequested, this);
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (hostDeadline.IsCancellationRequested)
            {
                return new ScriptRunResult(
                    true,
                    $"The script did not finish within {timeout} ms; its worker process tree was killed.",
                    RequiresTermination: true);
            }
            catch (WorkerRpcException ex)
            {
                return new ScriptRunResult(true, $"The script worker refused the run ({ex.Code}): {ex.Message}", ex.Code == "already_ran");
            }
            catch (Exception ex) when (ex is WorkerProtocolException or IOException or WorkerHostException)
            {
                ForgeLog.Warn("worker.script", "the script worker failed", ex);
                return new ScriptRunResult(true, $"The script run failed: {ex.Message}", RequiresTermination: true);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            ObjectDisposedException.ThrowIf(lifetime.IsCancellationRequested, this);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ScriptRunResult(
                true,
                $"The script did not finish within {timeout} ms; its worker process tree was killed.",
                RequiresTermination: true);
        }
        catch (WorkerRpcException ex)
        {
            return new ScriptRunResult(true, $"The script worker refused the run ({ex.Code}): {ex.Message}", ex.Code == "already_ran");
        }
        catch (Exception ex) when (ex is WorkerProtocolException or IOException or WorkerHostException)
        {
            ForgeLog.Warn("worker.script", "the script worker failed", ex);
            return new ScriptRunResult(true, $"The script run failed: {ex.Message}", RequiresTermination: true);
        }
        finally
        {
            active.TryRemove(context.RunId, out _);
            if (handle is not null)
            {
                lock (gate)
                {
                    activeHandles.Remove(handle);
                }

                if (!retireInBackground || !TryRetireWorkerInBackground(handle))
                {
                    await handle.DisposeAsync().ConfigureAwait(false);
                }
            }

            if (slotsHeld)
            {
                slots.Release();
            }

            lock (gate)
            {
                if (accepted)
                {
                    activeRuns--;
                    if (activeRuns == 0)
                    {
                        activeDrained?.TrySetResult();
                        activeDrained = null;
                    }
                }
            }

            Volatile.Write(ref used, 1);
            EnsurePrewarmed();
        }
    }

    private async Task<CompileScriptResponse> CompileScriptAsync(
        string code,
        WorkerExecutionOptions options,
        CompileCacheKey cacheKey,
        CancellationToken ct)
    {
        var compileRequest = new CompileScriptRequest
        {
            Code = code,
            Options = options,
        };
        for (var attempt = 0; ; attempt++)
        {
            var handle = await GetCompileWorkerAsync(ct).ConfigureAwait(false);
            lock (gate)
            {
                compileBusy++;
                compileLastUsed = Stopwatch.GetTimestamp();
            }

            try
            {
                try
                {
                    var response = await handle.Channel.RequestWithCancellationGraceAsync<CompileScriptRequest, CompileScriptResponse>(
                        WorkerProtocol.OperationCompileScript,
                        compileRequest,
                        WorkerJsonContext.Default.CompileScriptRequest,
                        WorkerJsonContext.Default.CompileScriptResponse,
                        CompileCancellationGrace,
                        ct).ConfigureAwait(false);
                    if (options.CompilationCacheCapacity > 0)
                    {
                        compileCache.Set(cacheKey, response, options.CompilationCacheCapacity);
                    }
                    else
                    {
                        compileCache.Clear();
                    }

                    return response;
                }
                catch (WorkerRequestCanceledException ex)
                {
                    if (!ex.RemoteCompleted)
                    {
                        await DropCompileWorkerAsync(handle).ConfigureAwait(false);
                    }

                    throw;
                }
                catch (WorkerRpcException ex)
                {
                    await DropCompileWorkerAsync(handle).ConfigureAwait(false);
                    return new CompileScriptResponse
                    {
                        Ok = false,
                        Error = $"The script compiler failed ({ex.Code}): {ex.Message}",
                    };
                }
            }
            catch (Exception ex) when (ex is WorkerProtocolException or IOException or WorkerHostException or ObjectDisposedException)
            {
                await DropCompileWorkerAsync(handle).ConfigureAwait(false);
                if (attempt == 0)
                {
                    continue;
                }

                throw;
            }
            finally
            {
                lock (gate)
                {
                    compileBusy--;
                    compileLastUsed = Stopwatch.GetTimestamp();
                    try
                    {
                        idleTimer.Change(prewarmIdleTimeout, Timeout.InfiniteTimeSpan);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }
    }

    private async Task<WorkerHandle> GetCompileWorkerAsync(CancellationToken ct)
    {
        await compileStartGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            WorkerHandle? stale;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                if (compileWorker is { HasExited: false } live && !live.Channel.IsClosed)
                {
                    return live;
                }

                stale = compileWorker;
                compileWorker = null;
            }

            if (stale is not null)
            {
                await stale.DisposeAsync().ConfigureAwait(false);
            }

            var created = await WorkerHandle.StartAsync(
                new WorkerHostOptions
                {
                    PipeName = WorkerHostOptions.NewPipeName(),
                    Mode = WorkerProtocol.ModeCompile,
                    ExecutablePath = executable,
                    DataDirectory = dataDirectory,
                    ScriptGcHeapHardLimitBytes = gcHeapHardLimitBytes,
                },
                static (type, _, _) => Task.FromException<WorkerPayload>(
                    new WorkerRpcException("unsupported_operation", $"The compile worker sent an unexpected request '{type}'.")),
                ct).ConfigureAwait(false);
            var disposedDuringStart = false;
            lock (gate)
            {
                if (Volatile.Read(ref disposed) == 0)
                {
                    compileWorker = created;
                    compileLastUsed = Stopwatch.GetTimestamp();
                    try
                    {
                        idleTimer.Change(prewarmIdleTimeout, Timeout.InfiniteTimeSpan);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
                else
                {
                    disposedDuringStart = true;
                }
            }

            if (disposedDuringStart)
            {
                await created.DisposeAsync().ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            }

            return created;
        }
        finally
        {
            compileStartGate.Release();
        }
    }

    private async Task DropCompileWorkerAsync(WorkerHandle handle)
    {
        lock (gate)
        {
            if (ReferenceEquals(compileWorker, handle))
            {
                compileWorker = null;
            }
        }

        await handle.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<WorkerHandle> AcquireAsync(CancellationToken ct)
    {
        if (TryTakeReady(out var taken))
        {
            EnsurePrewarmed();
            return taken;
        }

        // If a blank pre-warmed worker is already starting, wait for it instead of spawning a second cold process.
        Task? pendingPrewarm = null;
        lock (gate)
        {
            if (inflightPrewarms.Count > 0)
            {
                pendingPrewarm = inflightPrewarms[0].Task;
            }
        }

        if (pendingPrewarm is not null)
        {
            await pendingPrewarm.WaitAsync(ct).ConfigureAwait(false);
            if (TryTakeReady(out taken))
            {
                EnsurePrewarmed();
                return taken;
            }
        }

        return await StartScriptWorkerAsync(ct).ConfigureAwait(false);
    }

    private bool TryTakeReady(out WorkerHandle taken)
    {
        taken = null!;
        lock (gate)
        {
            while (ready.Count > 0)
            {
                var candidate = ready.Dequeue();
                if (!candidate.HasExited && !candidate.Channel.IsClosed)
                {
                    taken = candidate;
                    return true;
                }

                _ = candidate.DisposeAsync().AsTask();
            }
        }

        return false;
    }

    private bool TryRetireWorkerInBackground(WorkerHandle handle)
    {
        var retiring = new RetiringWorker();
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0 || retiringWorkers.Count >= maxConcurrent)
            {
                return false;
            }

            retiringWorkers.Add(retiring);
            retiring.Task = Task.Run(async () =>
            {
                try
                {
                    await handle.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ForgeLog.Warn("worker.script.retire", "a completed script worker failed to stop cleanly", ex);
                }
                finally
                {
                    lock (gate)
                    {
                        retiringWorkers.Remove(retiring);
                    }
                }
            });
            return true;
        }
    }

    private async Task<WorkerHandle> StartScriptWorkerAsync(CancellationToken ct)
    {
        Task<WorkerPayload> HandleHostCall(string type, WorkerPayload payload, CancellationToken token)
        {
            if (!string.Equals(type, WorkerProtocol.OperationHostToolCall, StringComparison.Ordinal))
            {
                throw new WorkerRpcException("unsupported_operation", $"The script worker sent an unknown request '{type}'.");
            }

            var call = payload.DeserializeToolCall();
            if (string.IsNullOrWhiteSpace(call.RunId) || !active.TryGetValue(call.RunId, out var dispatch))
            {
                return Task.FromResult(WorkerPayload.From(
                    new ToolCallResponse
                    {
                        Content = $"The control plane has no active run '{call.RunId}' for this tool call.",
                        IsError = true,
                    },
                    WorkerJsonContext.Default.ToolCallResponse));
            }

            return RelayAsync();

            async Task<WorkerPayload> RelayAsync()
            {
                try
                {
                    var answer = await dispatch.Handler(call, dispatch.Context, token).ConfigureAwait(false);
                    return WorkerPayload.From(answer, WorkerJsonContext.Default.ToolCallResponse);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ForgeLog.Report("worker.script.tool_call", ex);
                    return WorkerPayload.From(
                        new ToolCallResponse { Content = $"The control plane failed '{call.ToolName}': {ex.Message}", IsError = true },
                        WorkerJsonContext.Default.ToolCallResponse);
                }
            }
        }

        var options = new WorkerHostOptions
        {
            PipeName = WorkerHostOptions.NewPipeName(),
            Mode = WorkerProtocol.ModeScript,
            ExecutablePath = executable,
            DataDirectory = dataDirectory,
            ScriptGcHeapHardLimitBytes = gcHeapHardLimitBytes,
        };
        return await WorkerHandle.StartAsync(options, HandleHostCall, ct).ConfigureAwait(false);
    }

    private void EnsurePrewarmed()
    {
        if (Volatile.Read(ref used) == 0 || prewarmTarget <= 0 || Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0 ||
                ready.Count + inflightPrewarms.Count >= prewarmTarget)
            {
                return;
            }

            var started = new Prewarm();
            inflightPrewarms.Add(started);
            started.Task = RunPrewarmAsync(started);
        }
    }

    private async Task RunPrewarmAsync(Prewarm prewarm)
    {
        var started = false;
        try
        {
            var handle = await StartScriptWorkerAsync(lifetime.Token).ConfigureAwait(false);
            started = true;
            var keep = false;
            lock (gate)
            {
                if (Volatile.Read(ref disposed) == 0 && ready.Count < prewarmTarget)
                {
                    ready.Enqueue(handle);
                    lastReadyAt = Stopwatch.GetTimestamp();
                    keep = true;
                    try
                    {
                        idleTimer.Change(prewarmIdleTimeout, Timeout.InfiniteTimeSpan);
                    }
                    catch (ObjectDisposedException)
                    {
                        // The supervisor was disposed while this pre-warm finished; the handle is disposed below.
                    }
                }
            }

            if (!keep)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
            // Shutdown raced the pre-warm; nothing to keep.
        }
        catch (Exception ex) when (ex is WorkerHostException or IOException or System.ComponentModel.Win32Exception)
        {
            ForgeLog.Warn("worker.script.prewarm", "a blank script worker could not be pre-warmed", ex);
        }
        finally
        {
            lock (gate)
            {
                inflightPrewarms.Remove(prewarm);
            }

            if (started)
            {
                EnsurePrewarmed();
            }
        }
    }

    private void OnIdleTick()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        List<WorkerHandle>? staleReady = null;
        WorkerHandle? staleCompile = null;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            if (ready.Count > 0 && Stopwatch.GetElapsedTime(lastReadyAt) >= prewarmIdleTimeout)
            {
                staleReady = [.. ready];
                ready.Clear();
            }

            if (compileWorker is { } idleCompile &&
                compileBusy == 0 &&
                Stopwatch.GetElapsedTime(compileLastUsed) >= prewarmIdleTimeout)
            {
                staleCompile = idleCompile;
                compileWorker = null;
            }

            if (Volatile.Read(ref disposed) == 0)
            {
                var next = TimeSpan.MaxValue;
                if (ready.Count > 0)
                {
                    var remaining = prewarmIdleTimeout - Stopwatch.GetElapsedTime(lastReadyAt);
                    if (remaining < next)
                    {
                        next = remaining;
                    }
                }

                if (compileWorker is not null && compileBusy == 0)
                {
                    var remaining = prewarmIdleTimeout - Stopwatch.GetElapsedTime(compileLastUsed);
                    if (remaining < next)
                    {
                        next = remaining;
                    }
                }

                if (next != TimeSpan.MaxValue)
                {
                    try
                    {
                        idleTimer.Change(next > TimeSpan.Zero ? next : TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }

        if (staleReady is null && staleCompile is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            if (staleCompile is not null)
            {
                try
                {
                    await staleCompile.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ForgeLog.Warn("worker.script.idle", "an idle compile worker failed to stop cleanly", ex);
                }
            }

            if (staleReady is null)
            {
                return;
            }

            foreach (var handle in staleReady)
            {
                try
                {
                    await handle.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ForgeLog.Warn("worker.script.idle", "an idle script worker failed to stop cleanly", ex);
                }
            }
        });
    }

    private sealed record ToolDispatch(
        WorkerCallContext Context,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> Handler);

    private sealed class Prewarm
    {
        public Task Task { get; set; } = Task.CompletedTask;
    }

    private sealed class RetiringWorker
    {
        public Task Task { get; set; } = Task.CompletedTask;
    }

    private readonly record struct CompileCacheKey(string Code, WorkerExecutionOptions Options);

    private sealed class HostCompileCache
    {
        private readonly Lock gate = new();
        private readonly Dictionary<CompileCacheKey, LinkedListNode<Entry>> entries = new();
        private readonly LinkedList<Entry> order = new();

        public bool TryGet(CompileCacheKey key, out CompileScriptResponse value)
        {
            lock (gate)
            {
                if (entries.TryGetValue(key, out var node))
                {
                    order.Remove(node);
                    order.AddFirst(node);
                    value = node.Value.Value;
                    return true;
                }
            }

            value = default!;
            return false;
        }

        public void Set(CompileCacheKey key, CompileScriptResponse value, int capacity)
        {
            lock (gate)
            {
                if (capacity <= 0)
                {
                    entries.Clear();
                    order.Clear();
                    return;
                }

                if (entries.TryGetValue(key, out var existing))
                {
                    existing.Value = new Entry(key, value);
                    order.Remove(existing);
                    order.AddFirst(existing);
                }
                else
                {
                    var node = new LinkedListNode<Entry>(new Entry(key, value));
                    order.AddFirst(node);
                    entries[key] = node;
                }

                while (entries.Count > capacity && order.Last is { } oldest)
                {
                    order.RemoveLast();
                    entries.Remove(oldest.Value.Key);
                }
            }
        }

        public void Clear()
        {
            lock (gate)
            {
                entries.Clear();
                order.Clear();
            }
        }

        private readonly record struct Entry(CompileCacheKey Key, CompileScriptResponse Value);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        idleTimer.Dispose();
        compileCache.Clear();
        lock (gate)
        {
            if (activeRuns > 0)
            {
                activeDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        await lifetime.CancelAsync().ConfigureAwait(false);
        List<WorkerHandle> toDispose;
        WorkerHandle? compile;
        lock (gate)
        {
            toDispose = [.. ready, .. activeHandles];
            ready.Clear();
            compile = compileWorker;
            compileWorker = null;
        }

        if (compile is not null)
        {
            await compile.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var handle in toDispose)
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }

        Task[] tasks;
        lock (gate)
        {
            tasks = [.. inflightPrewarms.Select(static prewarm => prewarm.Task), .. retiringWorkers.Select(static worker => worker.Task)];
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WorkerHostException or IOException)
        {
            ForgeLog.Report("worker.script.shutdown", ex);
        }

        Task? drained;
        lock (gate)
        {
            drained = activeRuns == 0 ? null : activeDrained?.Task;
        }

        if (drained is not null)
        {
            await drained.ConfigureAwait(false);
        }

        await compileStartGate.WaitAsync().ConfigureAwait(false);
        compileStartGate.Release();
        compileStartGate.Dispose();
        slots.Dispose();
        lifetime.Dispose();
    }
}
