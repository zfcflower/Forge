using System.Diagnostics;
using Forge.Logging;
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
    private readonly Lock gate = new();
    private readonly Queue<WorkerHandle> ready = new();
    private readonly List<Prewarm> inflightPrewarms = [];
    private readonly List<WorkerHandle> activeHandles = [];
    private readonly List<RetiringWorker> retiringWorkers = [];
    private readonly HostCompileCache compileCache = new();
    private readonly HostToolRelay hostTools = new("script", "tool call", "worker.script.tool_call");
    private readonly ICompileWorkerSlot compileSlot;
    private readonly bool ownsCompileSlot;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Timer idleTimer;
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
        TimeSpan? prewarmIdleTimeout = null,
        CompileWorkerPool? sharedCompileWorkers = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrent, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(prewarmTarget, 0);
        if (prewarmTarget > maxConcurrent)
        {
            throw new ArgumentOutOfRangeException(nameof(prewarmTarget), "prewarmTarget must not exceed maxConcurrent.");
        }

        if (gcHeapHardLimitBytes is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(gcHeapHardLimitBytes), "gcHeapHardLimitBytes must be positive or null.");
        }

        if (prewarmIdleTimeout is { } prewarmIdle && prewarmIdle <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(prewarmIdleTimeout), "prewarmIdleTimeout must be positive or null.");
        }

        this.executable = executable;
        this.dataDirectory = dataDirectory;
        this.gcHeapHardLimitBytes = gcHeapHardLimitBytes;
        this.maxConcurrent = maxConcurrent;
        this.prewarmTarget = prewarmTarget;
        this.prewarmIdleTimeout = prewarmIdleTimeout ?? TimeSpan.FromMinutes(3);
        slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        idleTimer = new Timer(static state => ((ScriptWorkerSupervisor)state!).OnIdleTick(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (sharedCompileWorkers is not null)
        {
            compileSlot = sharedCompileWorkers;
            ownsCompileSlot = false;
        }
        else
        {
            compileSlot = new CompileWorkerSlot(
                gate,
                this,
                () => Volatile.Read(ref disposed) != 0,
                executable,
                dataDirectory,
                CompileWorkerPool.DefaultGcHeapHardLimitBytes,
                ArmIdleTimerLocked);
            ownsCompileSlot = true;
        }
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

            if (!hostTools.TryRegister(context, toolHandler))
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
            hostTools.Unregister(context.RunId);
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
            var handle = await compileSlot.AcquireAsync(ct).ConfigureAwait(false);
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
                        await compileSlot.DropAsync(handle).ConfigureAwait(false);
                    }

                    throw;
                }
                catch (WorkerRpcException ex)
                {
                    await compileSlot.DropAsync(handle).ConfigureAwait(false);
                    return new CompileScriptResponse
                    {
                        Ok = false,
                        Error = $"The script compiler failed ({ex.Code}): {ex.Message}",
                    };
                }
            }
            catch (Exception ex) when (ex is WorkerProtocolException or IOException or WorkerHostException or ObjectDisposedException)
            {
                await compileSlot.DropAsync(handle).ConfigureAwait(false);
                if (attempt == 0)
                {
                    continue;
                }

                throw;
            }
            finally
            {
                compileSlot.Release();
            }
        }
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
        var options = new WorkerHostOptions
        {
            PipeName = WorkerHostOptions.NewPipeName(),
            Mode = WorkerProtocol.ModeScript,
            ExecutablePath = executable,
            DataDirectory = dataDirectory,
            GcHeapHardLimitBytes = gcHeapHardLimitBytes,
        };
        return await WorkerHandle.StartAsync(options, hostTools.HandleRequest, ct).ConfigureAwait(false);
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
            started.Task = Task.Run(() => RunPrewarmAsync(started));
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

    private void ArmIdleTimerLocked()
    {
        try
        {
            idleTimer.Change(prewarmIdleTimeout, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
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

            if (ownsCompileSlot)
            {
                staleCompile = compileSlot.TryTakeIdle(prewarmIdleTimeout);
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

                if (ownsCompileSlot && compileSlot.TryGetIdleRemaining(prewarmIdleTimeout, out var compileRemaining) && compileRemaining < next)
                {
                    next = compileRemaining;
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
                await WorkerDisposal.SafeDisposeAsync(staleCompile, "worker.script.idle", "an idle compile worker failed to stop cleanly").ConfigureAwait(false);
            }

            if (staleReady is null)
            {
                return;
            }

            foreach (var handle in staleReady)
            {
                await WorkerDisposal.SafeDisposeAsync(handle, "worker.script.idle", "an idle script worker failed to stop cleanly").ConfigureAwait(false);
            }
        });
    }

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
            compile = ownsCompileSlot ? compileSlot.TakeForDispose() : null;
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

        if (ownsCompileSlot)
        {
            await compileSlot.DisposeAsync().ConfigureAwait(false);
        }

        slots.Dispose();
        lifetime.Dispose();
    }
}
