using System.Collections.Concurrent;
using System.Diagnostics;
using Forge.Logging;
using Forge.Worker.Contracts;

namespace Forge.WorkerHost;

/// <summary>
/// Relays <see cref="WorkerProtocol.OperationHostToolCall"/> requests from worker processes back to the
/// control-plane handler registered for the call's <see cref="WorkerCallContext.RunId"/>.
/// Shared by <see cref="PluginWorkerSupervisor"/> and <see cref="ScriptWorkerSupervisor"/>.
/// </summary>
internal sealed class HostToolRelay(string workerKind, string callKind, string logCategory)
{
    private readonly ConcurrentDictionary<string, ToolDispatch> active = new(StringComparer.Ordinal);

    public bool TryRegister(
        WorkerCallContext context,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> handler) =>
        active.TryAdd(context.RunId, new ToolDispatch(context, handler));

    public void Unregister(string runId) => active.TryRemove(runId, out _);

    public Task<WorkerPayload> HandleRequest(string type, WorkerPayload payload, CancellationToken token)
    {
        if (!string.Equals(type, WorkerProtocol.OperationHostToolCall, StringComparison.Ordinal))
        {
            throw new WorkerRpcException("unsupported_operation", $"The {workerKind} worker sent an unknown request '{type}'.");
        }

        var call = payload.DeserializeToolCall();
        if (string.IsNullOrWhiteSpace(call.RunId) || !active.TryGetValue(call.RunId, out var dispatch))
        {
            return Task.FromResult(WorkerPayload.From(
                new ToolCallResponse
                {
                    Content = $"The control plane has no active run '{call.RunId}' for this {callKind}.",
                    IsError = true,
                },
                WorkerJsonContext.Default.ToolCallResponse));
        }

        return RelayAsync(dispatch, call, token);
    }

    private async Task<WorkerPayload> RelayAsync(ToolDispatch dispatch, ToolCallRequest call, CancellationToken token)
    {
        try
        {
            var answer = await dispatch.Handler(call, dispatch.Context, token).ConfigureAwait(false);
            return WorkerPayload.From(answer, WorkerJsonContext.Default.ToolCallResponse);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ForgeLog.Report(logCategory, ex);
            return WorkerPayload.From(
                new ToolCallResponse { Content = $"The control plane failed '{call.ToolName}': {ex.Message}", IsError = true },
                WorkerJsonContext.Default.ToolCallResponse);
        }
    }

    private sealed record ToolDispatch(
        WorkerCallContext Context,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> Handler);
}

/// <summary>
/// Manages one long-lived compile-mode worker process shared across compilation requests, including lazy start,
/// failure drop, idle eviction, and synchronized shutdown.
/// </summary>
internal sealed class CompileWorkerSlot : IAsyncDisposable
{
    private readonly Lock sync;
    private readonly Func<bool> isDisposed;
    private readonly object owner;
    private readonly string executable;
    private readonly string? dataDirectory;
    private readonly long? scriptGcHeapHardLimitBytes;
    private readonly Action? onActivityLocked;
    private readonly SemaphoreSlim startGate = new(1, 1);
    private WorkerHandle? worker;
    private long lastUsed;
    private int busyCount;

    public CompileWorkerSlot(
        Lock sync,
        object owner,
        Func<bool> isDisposed,
        string executable,
        string? dataDirectory,
        long? scriptGcHeapHardLimitBytes = null,
        Action? onActivityLocked = null)
    {
        this.sync = sync;
        this.owner = owner;
        this.isDisposed = isDisposed;
        this.executable = executable;
        this.dataDirectory = dataDirectory;
        this.scriptGcHeapHardLimitBytes = scriptGcHeapHardLimitBytes;
        this.onActivityLocked = onActivityLocked;
    }

    public async Task<WorkerHandle> AcquireAsync(CancellationToken ct)
    {
        var handle = await EnsureStartedAsync(ct).ConfigureAwait(false);
        lock (sync)
        {
            busyCount++;
            lastUsed = Stopwatch.GetTimestamp();
        }

        return handle;
    }

    public void Release()
    {
        lock (sync)
        {
            busyCount--;
            lastUsed = Stopwatch.GetTimestamp();
            onActivityLocked?.Invoke();
        }
    }

    public async Task DropAsync(WorkerHandle handle)
    {
        lock (sync)
        {
            if (ReferenceEquals(worker, handle))
            {
                worker = null;
            }
        }

        await handle.DisposeAsync().ConfigureAwait(false);
    }

    public WorkerHandle? TryTakeIdleLocked(TimeSpan idleTimeout)
    {
        if (worker is { } idle && busyCount == 0 && Stopwatch.GetElapsedTime(lastUsed) >= idleTimeout)
        {
            worker = null;
            return idle;
        }

        return null;
    }

    public bool TryGetIdleRemainingLocked(TimeSpan idleTimeout, out TimeSpan remaining)
    {
        if (worker is not null && busyCount == 0)
        {
            remaining = idleTimeout - Stopwatch.GetElapsedTime(lastUsed);
            return true;
        }

        remaining = default;
        return false;
    }

    public WorkerHandle? TakeForDisposeLocked()
    {
        var current = worker;
        worker = null;
        return current;
    }

    public async ValueTask DisposeAsync()
    {
        await startGate.WaitAsync().ConfigureAwait(false);
        startGate.Release();
        startGate.Dispose();
    }

    private async Task<WorkerHandle> EnsureStartedAsync(CancellationToken ct)
    {
        await startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            WorkerHandle? stale;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(isDisposed(), owner);
                if (worker is { HasExited: false } live && !live.Channel.IsClosed)
                {
                    return live;
                }

                stale = worker;
                worker = null;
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
                    ScriptGcHeapHardLimitBytes = scriptGcHeapHardLimitBytes,
                },
                static (type, _, _) => Task.FromException<WorkerPayload>(
                    new WorkerRpcException("unsupported_operation", $"The compile worker sent an unexpected request '{type}'.")),
                ct).ConfigureAwait(false);

            var disposedDuringStart = false;
            WorkerHandle? replaced = null;
            lock (sync)
            {
                if (!isDisposed())
                {
                    replaced = worker;
                    worker = created;
                    lastUsed = Stopwatch.GetTimestamp();
                    onActivityLocked?.Invoke();
                }
                else
                {
                    disposedDuringStart = true;
                }
            }

            if (disposedDuringStart)
            {
                await created.DisposeAsync().ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(isDisposed(), owner);
            }

            if (replaced is not null)
            {
                await replaced.DisposeAsync().ConfigureAwait(false);
            }

            return created;
        }
        finally
        {
            startGate.Release();
        }
    }
}

internal static class WorkerDisposal
{
    public static async Task SafeDisposeAsync(WorkerHandle handle, string logCategory, string failureMessage)
    {
        try
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ForgeLog.Warn(logCategory, failureMessage, ex);
        }
    }
}
