using System.Diagnostics;
using System.Globalization;
using Forge.Ipc;
using Forge.Ipc.Protocol;
using Forge.Plugin.Sdk;
using Forge.ScriptRuntime;
using Forge.Scripting;

namespace Forge.ExtensionHost;

/// <summary>
/// The single-use script executor supervisor. One <c>run_code</c> call compiles with the host's own
/// <see cref="ScriptCodeCompiler"/> (the single owner of the compilation cache), acquires a fresh, never-loaded
/// <c>Forge.ScriptExecutor</c> (from the Take-only pre-warmed blank pool or spawned on demand) under the same
/// per-process containment plugin workers use, delivers the artifact in memory (<c>executor.load</c>), runs it once
/// (<c>executor.run</c>) and then kills and waits for the whole process tree before it returns. An executed process is
/// never returned or reused: once run it is dead, and no call can inherit another call's image, thread, static state
/// or handle.
/// <para>
/// The request's budget is one absolute deadline taken at request entry: the wait for a slot, the compilation, the spawn,
/// the load and the run all draw from it, and the executor is handed only what is left. The host keeps the hard deadline
/// and the kill for itself, so it may win before the executor reports anything - and then it says the tree was killed
/// instead of claiming the script stopped.
/// </para>
/// <para>
/// The supervisor is fenced by the host's shutdown signal, exactly like the plugin worker pool: a call that arrives after
/// the fence starts nothing, an in-flight spawn or load is cancelled and its process is killed by whoever started it, and
/// <see cref="DisposeAsync"/> waits (bounded) for those in-flight starts and then kills whatever is left, so no executor
/// created around the shutdown can escape the drain.
/// </para>
/// </summary>
internal sealed class ScriptExecutorSupervisor : IAsyncDisposable
{
    /// <summary>
    /// Largest timeout the main program may send for a script run; larger values are clamped to it. It is larger than the
    /// largest budget a run may have (600 s) because the number the main program sends is a safety net - budget plus the
    /// approval waiting it forgives - and the host must never be the timer that ends a script whose card was answered.
    /// </summary>
    internal const int MaxScriptTimeoutMilliseconds = 1_200_000;

    /// <summary>Budget used when a request carries none.</summary>
    internal const int DefaultScriptTimeoutMilliseconds = 60_000;

    /// <summary>How long a cancelled script gets to stop on its own before its process tree is killed.</summary>
    internal static readonly TimeSpan CancelGraceWindow = TimeSpan.FromSeconds(2);

    /// <summary>How long shutdown waits for leased script calls and in-flight executor starts to unwind.</summary>
    private static readonly TimeSpan ShutdownDrainWindow = TimeSpan.FromSeconds(10);

    /// <summary>How long the load acknowledgement may take; bounded so a wedged executor cannot eat the whole budget.</summary>
    private static readonly TimeSpan LoadWindow = TimeSpan.FromSeconds(30);

    private readonly HostOptions options;
    private readonly string? executorPath;
    private readonly ScriptCodeCompiler compiler;
    private readonly Func<HostToolCallForward, CancellationToken, Task<ToolResult>> forwardToolCall;
    private readonly HostStopSignal stop;
    private readonly HostCleanupReport cleanup;
    private readonly SemaphoreSlim slots;
    private readonly int prewarmTarget;
    private readonly TimeSpan prewarmIdleTimeout;
    private readonly Lock sync = new();

    /// <summary>Executions whose process exists and is leased to a running call: registered from the moment the
    /// operating system created the process, so the shutdown drain kills what it finds.</summary>
    private readonly List<ScriptExecution> live = [];

    /// <summary>Take-only pool of blank, never-loaded script executors. An executor taken here moves into
    /// <see cref="live"/> for one single run and is killed afterwards; nothing is ever returned here.</summary>
    private readonly Queue<ScriptExecution> ready = new();

    /// <summary>Background pre-warm spawns currently in flight; callers can claim one to avoid a second cold spawn.</summary>
    private readonly List<PrewarmSlot> inflightPrewarms = [];

    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationTokenSource compilerWarmup = new();
    private readonly Timer? idleShrinkTimer;
    private long lastActivityTicks = Stopwatch.GetTimestamp();
    private int inFlight;
    private int starts;
    private TaskCompletionSource? idleAll;
    private TaskCompletionSource? startsIdle;
    private Task? disposal;
    private int disposed;

    public ScriptExecutorSupervisor(
        HostOptions options,
        ScriptCodeCompiler compiler,
        Func<HostToolCallForward, CancellationToken, Task<ToolResult>> forwardToolCall,
        HostStopSignal stop,
        HostCleanupReport cleanup)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(compiler);
        ArgumentNullException.ThrowIfNull(forwardToolCall);
        ArgumentNullException.ThrowIfNull(stop);
        ArgumentNullException.ThrowIfNull(cleanup);
        this.options = options;

        // An in-process host (an embedder) may leave the path unset; the same discovery the command line uses
        // then applies, so a host never silently loses its executor. A path that was named explicitly (--executor or the
        // environment variable) never falls back to discovery: when it does not exist the call fails closed instead of
        // running an executor nobody asked for.
        executorPath = options.ExecutorPath ??
            (options.RequestedExecutorPath is null ? HostOptions.FindExecutorExecutable() : null);
        this.compiler = compiler;
        this.forwardToolCall = forwardToolCall;
        this.stop = stop;
        this.cleanup = cleanup;
        var count = Math.Clamp(options.ScriptWorkerCount, 1, HostOptions.MaxScriptWorkers);
        slots = new SemaphoreSlim(count, count);
        prewarmTarget = executorPath is null ? 0 : Math.Clamp(options.PrewarmedScriptExecutors, 0, count);
        prewarmIdleTimeout = options.PrewarmIdleTimeout;
        if (prewarmTarget > 0 && prewarmIdleTimeout > TimeSpan.Zero)
        {
            idleShrinkTimer = new Timer(static state => ((ScriptExecutorSupervisor)state!).OnIdleShrinkTick(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The host's single compilation-cache owner.</summary>
    internal ScriptCodeCompiler Compiler => compiler;

    /// <summary>
    /// Starts background warmup of the Roslyn compiler and the Take-only pre-warmed blank executor pool so the first
    /// <c>run_code</c> does not pay cold reference loading, JIT compilation or process startup on the critical path.
    /// </summary>
    internal void WarmUp()
    {
        if (Volatile.Read(ref disposed) != 0 || stop.IsStopping)
        {
            return;
        }

        _ = WarmUpCompilerAsync();
        EnsurePrewarmed();
    }

    public async Task<CodeExecutionResult> ExecuteAsync(CodeExecutionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        stop.ThrowIfStopping("the script");
        if (Volatile.Read(ref disposed) != 0)
        {
            throw new HostOperationException("host_stopping", "The extension host is stopping; the script was not started.");
        }

        var budget = ClampBudget(request.TimeoutMilliseconds);
        var elapsed = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(budget);
        using var queueWait = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ct, lifetime.Token, stop.Token);
        try
        {
            await slots.WaitAsync(queueWait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref disposed) != 0 || stop.IsStopping)
            {
                throw new HostOperationException("host_stopping", "The extension host is stopping; the script was not started.");
            }

            return new CodeExecutionResult(
                $"The script was not started: its {Seconds(budget)} s budget ended while it waited for a free script slot.",
                IsError: true);
        }

        if (Volatile.Read(ref disposed) != 0 || stop.IsStopping)
        {
            slots.Release();
            throw new HostOperationException("host_stopping", "The extension host is stopping; the script was not started.");
        }

        BeginExecution();
        try
        {
            return await ExecuteCoreAsync(request, budget, elapsed, deadline.Token, ct).ConfigureAwait(false);
        }
        catch (HostOperationException)
        {
            throw;
        }
        catch (OperationCanceledException) when (
            !ct.IsCancellationRequested &&
            (Volatile.Read(ref disposed) != 0 || stop.IsStopping || lifetime.IsCancellationRequested))
        {
            throw new HostOperationException(
                "host_stopping",
                "The extension host is stopping; the script executor that was starting was killed and the call ended.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The budget ended while the executor was starting. This is the call's own deadline, not a caller
            // cancellation, so it is reported as a budget expiry and no script was charged for it; whatever process the
            // start had created is already killed by the start path.
            return new CodeExecutionResult(
                $"The script was not started: its {Seconds(budget)} s budget ended while a script executor was starting.",
                IsError: true);
        }
        finally
        {
            slots.Release();
            EndExecution();
        }
    }

    /// <summary>
    /// Shuts the supervisor down and waits for the <em>whole</em> shutdown. Disposal is single-flight: every caller awaits
    /// the same completion instead of the losers returning while the winner is still killing processes.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (sync)
        {
            disposal ??= DisposeCoreAsync();
            return new ValueTask(disposal);
        }
    }

    private async Task<CodeExecutionResult> ExecuteCoreAsync(
        CodeExecutionRequest request,
        int budget,
        Stopwatch elapsed,
        CancellationToken deadlineToken,
        CancellationToken ct)
    {
        using var acquire = CancellationTokenSource.CreateLinkedTokenSource(deadlineToken, ct, lifetime.Token, stop.Token);

        // Stop any background compiler probe that is still running so the real script owns the CPU immediately.
        if (!compilerWarmup.IsCancellationRequested)
        {
            try
            {
                await compilerWarmup.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The supervisor is shutting down; the lifetime token below handles it.
            }
        }

        // The host compiles in-process and owns the cache; a malformed script never spawns anything.
        var compiled = await compiler.CompileAsync(request.Code, request.Options ?? new CodeExecutionOptions(), acquire.Token)
            .ConfigureAwait(false);
        if (!compiled.Ok)
        {
            return new CodeExecutionResult(compiled.Error!, IsError: true);
        }

        var execution = await AcquireExecutionAsync(acquire.Token).ConfigureAwait(false);
        var result = new CodeExecutionResult("The script executor returned no result.", IsError: true);
        ActiveRun? run = null;
        var dispatched = false;
        try
        {
            var context = request.Context!;
            run = execution.Runs.Begin(context.RunId, CallBinding.RunCodeIdentity, CallBinding.RootOf(context), context);

            await LoadAsync(execution, compiled, acquire.Token).ConfigureAwait(false);

            // The executor gets exactly the time that is left after the queue, the compilation, the spawn and the load, so
            // a short budget that is still runnable stays runnable. The host keeps the hard deadline.
            var remaining = TimeSpan.FromMilliseconds(budget) - elapsed.Elapsed;
            var wireLimit = remaining <= TimeSpan.Zero
                ? 1
                : (int)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, MaxScriptTimeoutMilliseconds);
            var payload = new ScriptRunRequest(
                context,
                wireLimit,
                request.Tools ?? [],
                request.Options ?? new CodeExecutionOptions());

            dispatched = true;
            var response = await DispatchAsync(execution, payload, deadlineToken, ct).ConfigureAwait(false);
            result = ReadResult(response);
            run.End();
            run = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The grace window is honoured, but the call's own deadline can end it early, so the text follows whichever of
            // the two ended the wait.
            var grace = deadlineToken.IsCancellationRequested
                ? "The script was cancelled and its budget ended before it stopped; its executor process tree was killed."
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"The script was cancelled and did not stop within {CancelGraceWindow.TotalSeconds:0.#} s; its executor process tree was killed.");
            throw new OperationCanceledException(
                dispatched
                    ? grace
                    : "The script was cancelled before its run started; its executor process tree was killed.");
        }
        catch (OperationCanceledException) when (Volatile.Read(ref disposed) != 0 || stop.IsStopping || lifetime.IsCancellationRequested)
        {
            throw new HostOperationException(
                "host_stopping",
                "The extension host is stopping; the script executor was killed and the call ended.");
        }
        catch (OperationCanceledException)
        {
            // Wording follows `dispatched`: before `executor.run` went out the script never started running, so a budget
            // that ends during the load is reported as exactly that.
            result = new CodeExecutionResult(
                dispatched
                    ? $"The script did not finish within {Seconds(budget)} s; its whole executor process tree was killed."
                    : $"The script was not started: its {Seconds(budget)} s budget ended while the script image was loading; its whole executor process tree was killed.",
                IsError: true);
        }
        catch (IpcRemoteException exception)
        {
            result = new CodeExecutionResult(
                $"The script executor refused the run: {exception.Message}{execution.Process.LogSuffix()}",
                IsError: true);
        }
        catch (ScriptArtifactException exception)
        {
            result = new CodeExecutionResult($"The script artifact was refused: {exception.Message}", IsError: true);
        }
        catch (Exception exception) when (exception is IpcConnectionClosedException or IpcTimeoutException or IOException or InvalidOperationException)
        {
            result = new CodeExecutionResult(
                $"The script executor failed: {exception.Message}{execution.Process.LogSuffix()}",
                IsError: true);
        }
        finally
        {
            run?.End();

            // Nothing outlives the call: the whole tree is killed and waited for before this returns, whatever the
            // outcome was, and the execution leaves the registry so no call and no shutdown sees it again. A tree that is
            // still alive afterwards is appended to the result and never returned as success.
            var problem = await execution.DisposeAsync().ConfigureAwait(false);
            lock (sync)
            {
                live.Remove(execution);
            }

            if (problem is not null)
            {
                result = new CodeExecutionResult(
                    $"{result.Content}\nIts executor process could not be verified as stopped: {problem}",
                    IsError: true,
                    result.RequiresTermination);
            }
        }

        return result;
    }

    /// <summary>
    /// Takes a blank, never-loaded executor from the pre-warmed pool (or claims an in-flight pre-warm spawn), triggering
    /// an asynchronous refill, and falls back to an on-demand spawn when the pool is empty or pre-warming is disabled.
    /// Taken executors are never returned to the pool: <see cref="ExecuteCoreAsync"/> always kills and waits for the
    /// whole process tree before returning.
    /// </summary>
    private async Task<ScriptExecution> AcquireExecutionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ScriptExecution? taken = null;
        PrewarmSlot? claimed = null;
        List<ScriptExecution>? dead = null;

        lock (sync)
        {
            if (Volatile.Read(ref disposed) != 0 || stop.IsStopping)
            {
                throw new HostOperationException("host_stopping", "The extension host is stopping; no script executor was started.");
            }

            while (ready.TryDequeue(out var candidate))
            {
                if (candidate.Process.IsAlive)
                {
                    live.Add(candidate);
                    taken = candidate;
                    break;
                }

                (dead ??= []).Add(candidate);
            }

            if (taken is null)
            {
                foreach (var slot in inflightPrewarms)
                {
                    if (!slot.Claimed)
                    {
                        slot.Claimed = true;
                        claimed = slot;
                        break;
                    }
                }
            }
        }

        if (dead is not null)
        {
            foreach (var expired in dead)
            {
                await expired.DisposeAsync().ConfigureAwait(false);
            }
        }

        EnsurePrewarmed();

        if (taken is not null)
        {
            return taken;
        }

        if (claimed is not null)
        {
            ScriptExecution? handoff;
            try
            {
                handoff = await claimed.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                ScriptExecution? orphan = null;
                lock (sync)
                {
                    claimed.Claimed = false;
                    if (claimed.Completion.Task.IsCompletedSuccessfully && claimed.Completion.Task.Result is { } arrived)
                    {
                        live.Remove(arrived);
                        orphan = arrived;
                    }
                }

                if (orphan is not null)
                {
                    await orphan.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }

            if (handoff is not null)
            {
                return handoff;
            }

            if (Volatile.Read(ref disposed) != 0 || stop.IsStopping)
            {
                throw new HostOperationException("host_stopping", "The extension host is stopping; no script executor was started.");
            }
        }

        ct.ThrowIfCancellationRequested();
        var started = await StartExecutionAsync(ct).ConfigureAwait(false);
        EnsurePrewarmed();
        return started;
    }

    private async Task WarmUpCompilerAsync()
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, stop.Token, compilerWarmup.Token);
            await compiler.WarmUpAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Host shutdown or the first real compile cancelled the background compiler probe.
        }
        catch (Exception exception)
        {
            // Opportunistic warmup must never crash the host; an actual compile will surface any real error.
            Console.Error.WriteLine($"forge-extension-host: background script compiler warmup failed: {exception.Message}");
        }
    }

    private void EnsurePrewarmed()
    {
        if (prewarmTarget <= 0 || executorPath is null)
        {
            return;
        }

        List<PrewarmSlot>? toStart = null;
        lock (sync)
        {
            if (Volatile.Read(ref disposed) != 0 || stop.IsStopping)
            {
                return;
            }

            var unclaimedInFlight = 0;
            foreach (var slot in inflightPrewarms)
            {
                if (!slot.Claimed)
                {
                    unclaimedInFlight++;
                }
            }

            var deficit = prewarmTarget - (ready.Count + unclaimedInFlight);
            if (deficit <= 0)
            {
                return;
            }

            toStart = new List<PrewarmSlot>(deficit);
            for (var index = 0; index < deficit; index++)
            {
                var slot = new PrewarmSlot();
                inflightPrewarms.Add(slot);
                toStart.Add(slot);
            }
        }

        foreach (var slot in toStart)
        {
            _ = PrewarmOneAsync(slot);
        }
    }

    private async Task PrewarmOneAsync(PrewarmSlot slot)
    {
        ScriptExecution? execution = null;
        Process? process = null;
        var started = false;
        var adopted = false;
        try
        {
            if (!TryBeginStart())
            {
                return;
            }

            started = true;
            using var prewarmStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, stop.Token, slot.Token);
            execution = await StartWorkerAsync(
                p =>
                {
                    process = p;
                    lock (sync)
                    {
                        if (Volatile.Read(ref disposed) == 0)
                        {
                            spawning.Add(p);
                        }
                    }
                },
                prewarmStop.Token).ConfigureAwait(false);

            lock (sync)
            {
                spawning.Remove(execution.Process.Process);
                inflightPrewarms.Remove(slot);
                if (!slot.Cancelled && Volatile.Read(ref disposed) == 0 && !stop.IsStopping && execution.Process.IsAlive)
                {
                    if (slot.Claimed)
                    {
                        live.Add(execution);
                        slot.Completion.TrySetResult(execution);
                        adopted = true;
                    }
                    else if (ready.Count < prewarmTarget)
                    {
                        ready.Enqueue(execution);
                        slot.Completion.TrySetResult(null);
                        adopted = true;
                        ArmIdleShrinkLocked();
                    }
                }
            }

            if (!adopted)
            {
                slot.Completion.TrySetResult(null);
                await execution.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Pre-warming is opportunistic: shutdown cancellation or a start failure drops the attempt without
            // retrying in a loop; an actual run_code call will start on demand and report any genuine error.
            if (execution is not null && !adopted)
            {
                try
                {
                    await execution.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeException)
                {
                    cleanup.Record("a pre-warmed script executor could not be stopped cleanly", disposeException);
                }
            }
        }
        finally
        {
            lock (sync)
            {
                inflightPrewarms.Remove(slot);
            }

            slot.Completion.TrySetResult(null);
            if (started)
            {
                EndStart(process);
            }

            slot.Dispose();
            slot.Finished.TrySetResult();
        }
    }

    /// <summary>
    /// Starts one executor and adopts it into <see cref="live"/>. The attempt is registered under the same lock that sets
    /// the shutdown fence, so once the fence is up no new start can begin; the raw process is registered with the
    /// supervisor the moment it exists, so the shutdown can kill an executor that was never published.
    /// </summary>
    private async Task<ScriptExecution> StartExecutionAsync(CancellationToken ct)
    {
        ScriptExecution? execution = null;
        Process? process = null;
        var adopted = false;
        if (!TryBeginStart())
        {
            throw new HostOperationException("host_stopping", "The extension host is stopping; no script executor was started.");
        }

        try
        {
            execution = await StartWorkerAsync(
                started =>
                {
                    process = started;
                    lock (sync)
                    {
                        if (Volatile.Read(ref disposed) == 0)
                        {
                            spawning.Add(started);
                        }
                    }
                },
                ct).ConfigureAwait(false);

            lock (sync)
            {
                spawning.Remove(execution.Process.Process);
                if (Volatile.Read(ref disposed) == 0 && !stop.IsStopping)
                {
                    live.Add(execution);
                    adopted = true;
                }
            }

            if (!adopted)
            {
                // Outside the lock: killing a process must never happen while the registry lock is held.
                await execution.DisposeAsync().ConfigureAwait(false);
                throw new HostOperationException(
                    "host_stopping",
                    "The extension host is stopping; the script executor that was starting was discarded.");
            }

            return execution;
        }
        finally
        {
            EndStart(process);
        }
    }

    private async Task<ScriptExecution> StartWorkerAsync(Action<Process> onProcessStarted, CancellationToken ct)
    {
        if (executorPath is not { } path)
        {
            throw new HostOperationException(
                "executor_missing",
                options.RequestedExecutorPath is { } requested
                    ? $"The script executor '{requested}' does not exist or is not a file; pass --executor <path> or set {HostOptions.ExecutorEnvironmentVariable}."
                    : $"No script executor executable was found; pass --executor <path> or set {HostOptions.ExecutorEnvironmentVariable}.");
        }

        ScriptExecution? execution = null;
        await WorkerProcess.StartAsync(
            options,
            "script",
            [],
            created =>
            {
                execution = new ScriptExecution(created, cleanup);
                var current = execution;
                created.Peer.RequestReceived += (message, token) =>
                    BoundToolCallHandler.ServeAsync(created, current.Runs, message, forwardToolCall, token);
            },
            ct,
            onProcessStarted,
            cleanup,
            path,
            stopOperation: null).ConfigureAwait(false);

        return execution ?? throw new HostOperationException("worker_start_failed", "The script executor produced no session.");
    }

    /// <summary>Delivers the artifact over the executor's pipe and waits for the acknowledgement. A refusal is the
    /// executor's error reply, so it is turned into <c>executor_load_failed</c> here instead of travelling out as an
    /// unclassified IPC failure.</summary>
    private static async Task LoadAsync(ScriptExecution execution, ScriptCompilation compiled, CancellationToken ct)
    {
        // The cached image travels as-is (MessagePack bin); it is shared with the compilation cache and never mutated.
        var image = compiled.Image!;
        ScriptArtifact.EnsureImageWithinBounds(image.Length);
        var payload = new ScriptArtifactLoadRequest(image, compiled.Descriptor!);
        using var deadline = new CancellationTokenSource(LoadWindow);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            await execution.Process.Peer
                .RequestAsync(ScriptExecutorProtocol.Load, payload, wait.Token)
                .ConfigureAwait(false);
        }
        catch (IpcRemoteException exception)
        {
            throw new HostOperationException(
                "executor_load_failed",
                $"The script executor refused the image: {exception.Message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HostOperationException(
                "executor_load_failed",
                $"The script executor did not load the image within {LoadWindow.TotalSeconds:0.#} s.");
        }
    }

    /// <summary>
    /// Sends <c>executor.run</c> and supervises it under both tokens: the caller's cancellation gets a cooperative grace
    /// window before the tree is killed, the shutdown fence ends the call without blaming the script, and the call's
    /// absolute deadline - which no executor can overrun because its own peer has no default timeout - stops the wait at
    /// once and leaves the kill to the caller's finally.
    /// </summary>
    private async Task<IpcMessage> DispatchAsync(
        ScriptExecution execution,
        ScriptRunRequest payload,
        CancellationToken deadlineToken,
        CancellationToken ct)
    {
        using var dispatch = new CancellationTokenSource();
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(deadlineToken, ct, lifetime.Token, stop.Token);
        ct.ThrowIfCancellationRequested();
        var pending = execution.Process.Peer.RequestAsync(ScriptExecutorProtocol.Run, payload, dispatch.Token);
        try
        {
            try
            {
                return await pending.WaitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Graceful first: a script that stops by itself inside the window is reported normally. One that does not
                // is killed with its whole tree by the caller's finally, and its slot is never reused. The grace stays
                // bounded by the call's deadline; an ordinary completion still propagates as before.
                try
                {
                    return await pending.WaitAsync(CancelGraceWindow, deadlineToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
                catch (OperationCanceledException) when (!deadlineToken.IsCancellationRequested)
                {
                    throw;
                }

                await dispatch.CancelAsync().ConfigureAwait(false);
                await DrainAsync(pending).ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException)
            {
                // The budget or the shutdown fence ended the wait. The host owns the hard deadline, so the wait stops here
                // and the caller's finally kills the tree; no grace window, because the executor was never asked to stop.
                await dispatch.CancelAsync().ConfigureAwait(false);
                await DrainAsync(pending).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            if (!pending.IsCompleted)
            {
                await dispatch.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    private static CodeExecutionResult ReadResult(IpcMessage response)
    {
        if (!response.HasPayload)
        {
            return new CodeExecutionResult("The script executor returned no result.", IsError: true);
        }

        try
        {
            var result = response.Read<CodeExecutionResult>();
            return result with { Content = result.Content ?? string.Empty };
        }
        catch (IpcProtocolException exception)
        {
            return new CodeExecutionResult(
                $"The script executor returned an unreadable result: {exception.Message}",
                IsError: true);
        }
    }

    private async Task DisposeCoreAsync()
    {
        // The fence is raised under the same lock that guards the spawn bookkeeping, so a spawn that reached the supervisor
        // either registered before this point or sees the fence and refuses to start at all: no process is created after
        // the drain began.
        lock (sync)
        {
            disposed = 1;
        }

        idleShrinkTimer?.Dispose();
        await compilerWarmup.CancelAsync().ConfigureAwait(false);
        await lifetime.CancelAsync().ConfigureAwait(false);

        // In-flight starts are cancelled through the lifetime token; give them a bounded window to unwind, so the ordinary
        // path kills and disposes its own process and only a start that cannot observe the cancellation is left over.
        await WaitForStartsAsync(ShutdownDrainWindow).ConfigureAwait(false);

        ScriptExecution[] executions;
        Process[] stragglers;
        PrewarmSlot[] pendingPrewarms;
        lock (sync)
        {
            executions = [.. live, .. ready];
            live.Clear();
            ready.Clear();
            stragglers = [.. spawning];
            spawning.Clear();
            pendingPrewarms = [.. inflightPrewarms];
            inflightPrewarms.Clear();
        }

        foreach (var slot in pendingPrewarms)
        {
            slot.Completion.TrySetResult(null);
        }

        foreach (var execution in executions)
        {
            try
            {
                // The problem itself is recorded once by the single-flight disposal this call shares with the executing
                // path; only an exception is recorded here.
                await execution.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                cleanup.Record("a script executor could not be stopped cleanly", exception);
            }
        }

        // A start that is still running past the window may be blocked where it cannot observe the cancellation. Its
        // process is owned here from the moment it was created, so killing it here is what makes "disposed" mean no script
        // executor is left alive; the start path then fails on the dead process and disposes its own wrapper.
        foreach (var process in stragglers)
        {
            if (KillStraggler(process) is { } problem)
            {
                cleanup.Record($"a script executor whose start outlived the shutdown window was not verified as stopped: {problem}");
            }
        }

        await WaitForIdleAsync(ShutdownDrainWindow).ConfigureAwait(false);
    }

    /// <summary>Kills a process whose start never reached the registry, together with anything it started. Returns a
    /// description when the process could not be verified as gone.</summary>
    private static string? KillStraggler(Process process)
    {
        var pid = TryGetProcessId(process);
        string? problem = null;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException or AggregateException)
        {
            // A wrapper that was already disposed by its own start path is not a survivor: the pid is what decides.
            if (!ProcessRunning(pid))
            {
                return null;
            }

            problem = exception.Message;
        }

        var exited = false;
        try
        {
            exited = process.WaitForExit(5000);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException)
        {
            problem ??= exception.Message;
        }

        if (!exited)
        {
            exited = !ProcessRunning(pid);
        }

        return exited
            ? null
            : problem is null
                ? "the process was still alive 5 s after the kill"
                : $"{problem}; the process was still alive 5 s after the kill";
    }

    private static int TryGetProcessId(Process process)
    {
        try
        {
            return process.Id;
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or ObjectDisposedException)
        {
            return -1;
        }
    }

    private static bool ProcessRunning(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static int ClampBudget(int requested) =>
        requested <= 0
            ? DefaultScriptTimeoutMilliseconds
            : Math.Min(requested, MaxScriptTimeoutMilliseconds);

    private static string Seconds(int milliseconds) =>
        (milliseconds / 1000d).ToString("0.###", CultureInfo.InvariantCulture);

    private static async Task DrainAsync(Task pending)
    {
        try
        {
            await pending.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The drained task was cancelled or already answered through its own channel; this only keeps it observed.
        }
    }

    private void BeginExecution()
    {
        lock (sync)
        {
            inFlight++;
            lastActivityTicks = Stopwatch.GetTimestamp();
        }
    }

    private void EndExecution()
    {
        TaskCompletionSource? complete = null;
        lock (sync)
        {
            inFlight--;
            lastActivityTicks = Stopwatch.GetTimestamp();
            if (inFlight == 0 && ready.Count > 0)
            {
                ArmIdleShrinkLocked();
            }

            if (inFlight == 0 && idleAll is { } waiting)
            {
                complete = waiting;
                idleAll = null;
            }
        }

        complete?.TrySetResult();
    }

    private static readonly TimeSpan MaxIdleTimerDelay = TimeSpan.FromDays(45);

    private void ArmIdleShrinkLocked(TimeSpan? delay = null)
    {
        if (idleShrinkTimer is null || Volatile.Read(ref disposed) != 0 || stop.IsStopping)
        {
            return;
        }

        var due = delay ?? prewarmIdleTimeout;
        if (due <= TimeSpan.Zero)
        {
            due = TimeSpan.FromMilliseconds(1);
        }
        else if (due > MaxIdleTimerDelay)
        {
            due = MaxIdleTimerDelay;
        }

        try
        {
            idleShrinkTimer.Change(due, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Shutdown disposed the timer concurrently.
        }
    }

    private void OnIdleShrinkTick()
    {
        ScriptExecution[]? toDrain = null;
        lock (sync)
        {
            if (Volatile.Read(ref disposed) != 0 || stop.IsStopping || inFlight > 0 || ready.Count == 0)
            {
                return;
            }

            var idleFor = Stopwatch.GetElapsedTime(lastActivityTicks);
            if (idleFor < prewarmIdleTimeout)
            {
                ArmIdleShrinkLocked(prewarmIdleTimeout - idleFor);
                return;
            }

            toDrain = [.. ready];
            ready.Clear();
            // Keep retiring executors visible in live until their single-flight DisposeAsync finishes so a concurrent
            // DisposeCoreAsync awaits the same completion instead of returning before the OS processes are gone.
            live.AddRange(toDrain);
        }

        _ = DrainIdlePrewarmedAsync(toDrain);
    }

    /// <summary>
    /// Stops the idle pre-warmed blank executors under memory pressure, including pre-warm starts still in flight so a
    /// pre-warm that was already connecting cannot refill the pool right after the sweep. A run that needs an executor
    /// starts one on demand; the next execution or prewarm refill recreates the pool.
    /// </summary>
    internal Task RelieveMemoryAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ScriptExecution[] toDrain;
        PrewarmSlot[] pendingPrewarms;
        lock (sync)
        {
            if (Volatile.Read(ref disposed) != 0 || stop.IsStopping)
            {
                return Task.CompletedTask;
            }

            toDrain = [.. ready];
            ready.Clear();
            live.AddRange(toDrain);
            // A pre-warm claimed by a waiting script call is no longer idle: that call is about to use it. Only the
            // unclaimed pool is cancelled, so an in-flight run is never disturbed by the sweep.
            pendingPrewarms = [.. inflightPrewarms.Where(static slot => !slot.Claimed)];
            inflightPrewarms.RemoveAll(static slot => !slot.Claimed);
            foreach (var slot in pendingPrewarms)
            {
                slot.Cancelled = true;
            }

            lastActivityTicks = Stopwatch.GetTimestamp();
        }

        foreach (var slot in pendingPrewarms)
        {
            slot.Cancel();
        }

        var drains = new List<Task>(pendingPrewarms.Length + 1) { DrainIdlePrewarmedAsync(toDrain) };
        foreach (var slot in pendingPrewarms)
        {
            drains.Add(slot.Finished.Task);
        }

        return drains.Count == 1
            ? drains[0].WaitAsync(ct)
            : Task.WhenAll(drains).WaitAsync(ct);
    }

    private async Task DrainIdlePrewarmedAsync(ScriptExecution[] executions)
    {
        foreach (var execution in executions)
        {
            try
            {
                await execution.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                cleanup.Record("an idle pre-warmed script executor could not be stopped cleanly", exception);
            }
            finally
            {
                lock (sync)
                {
                    live.Remove(execution);
                }
            }
        }
    }

    private bool TryBeginStart()
    {
        lock (sync)
        {
            if (Volatile.Read(ref disposed) != 0 || stop.IsStopping)
            {
                return false;
            }

            starts++;
            return true;
        }
    }

    private void EndStart(Process? process)
    {
        TaskCompletionSource? complete = null;
        lock (sync)
        {
            if (process is not null)
            {
                spawning.Remove(process);
            }

            if (--starts == 0 && startsIdle is { } waiting)
            {
                complete = waiting;
                startsIdle = null;
            }
        }

        complete?.TrySetResult();
    }

    private async Task WaitForStartsAsync(TimeSpan bound)
    {
        Task pending;
        lock (sync)
        {
            if (starts == 0)
            {
                return;
            }

            startsIdle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = startsIdle.Task;
        }

        // WaitAsync instead of WhenAny + Task.Delay: no timer is left running when the wait ends, and a signal that
        // never comes leaves nothing behind but the elapsed bound.
        try
        {
            await pending.WaitAsync(bound).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The bound ran out; the idle state is re-checked by the caller.
        }
    }

    private async Task WaitForIdleAsync(TimeSpan bound)
    {
        Task pending;
        lock (sync)
        {
            if (inFlight == 0)
            {
                return;
            }

            idleAll ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = idleAll.Task;
        }

        // WaitAsync instead of WhenAny + Task.Delay: no timer is left running when the wait ends.
        try
        {
            await pending.WaitAsync(bound).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The bound ran out; the idle state is re-checked by the caller.
        }
    }

    /// <summary>Processes of executors that are being started right now: created by the operating system inside
    /// <see cref="WorkerProcess.StartAsync"/> but not yet adopted into <see cref="live"/> or <see cref="ready"/>.</summary>
    private readonly HashSet<Process> spawning = [];

    private sealed class PrewarmSlot : IDisposable
    {
        private readonly Lock gate = new();
        private CancellationTokenSource? cancellation = new();

        public PrewarmSlot()
        {
            Token = cancellation!.Token;
        }

        public CancellationToken Token { get; }

        public TaskCompletionSource<ScriptExecution?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes after the pre-warm attempt has fully unwound and disposed any process it started.</summary>
        public TaskCompletionSource Finished { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Claimed;

        /// <summary>Set under <see cref="ScriptExecutorSupervisor.sync"/> when memory relief drops this start.</summary>
        public bool Cancelled;

        public void Cancel()
        {
            CancellationTokenSource? source;
            lock (gate)
            {
                source = cancellation;
            }

            if (source is null)
            {
                return;
            }

            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The pre-warm finished and closed its token source concurrently; there is nothing left to cancel.
            }
        }

        public void Dispose()
        {
            CancellationTokenSource? source;
            lock (gate)
            {
                source = cancellation;
                cancellation = null;
            }

            source?.Dispose();
        }
    }

    /// <summary>One executor process and the runs it holds (at most one). Disposal kills the whole tree, waits for it and
    /// reports whether it could verify the process is gone.</summary>
    private sealed class ScriptExecution(WorkerProcess process, HostCleanupReport? cleanup)
    {
        private readonly Lock disposeSync = new();

        private Task<string?>? disposal;

        public WorkerProcess Process { get; } = process;

        public ActiveRunTable Runs { get; } = new();

        /// <summary>Kills the tree once; a second caller awaits the same completion. Returns what could not be verified as
        /// stopped, or <c>null</c> once the process is observed gone.</summary>
        public ValueTask<string?> DisposeAsync()
        {
            lock (disposeSync)
            {
                disposal ??= DisposeCoreAsync();
                return new ValueTask<string?>(disposal);
            }
        }

        private async Task<string?> DisposeCoreAsync()
        {
            var pid = -1;
            try
            {
                pid = Process.Process.Id;
            }
            catch (InvalidOperationException)
            {
            }

            Runs.EndAll();
            await Process.DisposeAsync().ConfigureAwait(false);
            if (StillRunning(pid) is not { } problem)
            {
                return null;
            }

            cleanup?.Record($"a script executor (pid {pid}) could not be verified as stopped: {problem}");
            return problem;
        }

        /// <summary>What could not be verified as stopped: a process that is still running, or a state that could not be
        /// read at all. <c>null</c> once the process is observed gone; a probe failure is never reported as "gone".</summary>
        private static string? StillRunning(int pid)
        {
            if (pid <= 0)
            {
                return null;
            }

            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                return process.HasExited ? null : $"its process (pid {pid}) was still running after the kill";
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                return $"the state of its process (pid {pid}) could not be read: {exception.Message}";
            }
        }
    }
}
