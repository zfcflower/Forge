using System.Collections.Concurrent;
using System.Diagnostics;
using Forge.Abstractions.Logging;
using Forge.Worker.Contracts;

namespace Forge.WorkerHost;

/// <summary>
/// Owns plugin-mode and compile-mode workers. Compile workers are single-use; each plugin gets one lazy worker process
/// (one plugin per process) with a bounded number of live plugin workers, least-recently-used idle eviction and idle
/// disposal. All plugin code runs outside the AOT host behind the framed contract.
/// </summary>
public sealed class PluginWorkerSupervisor : IAsyncDisposable
{
    private static readonly TimeSpan CancellationGrace = TimeSpan.FromSeconds(4);

    private readonly string executable;
    private readonly string? dataDirectory;
    private readonly int maxLive;
    private readonly int maxConcurrentPerPlugin;
    private readonly TimeSpan idleTimeout;
    private readonly Lock sync = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ToolDispatch> active = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim compileGate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Timer idleTimer;
    private WorkerHandle? compileWorker;
    private long compileLastUsed;
    private bool compileBusy;
    private int disposed;

    public PluginWorkerSupervisor(
        string executable,
        string? dataDirectory = null,
        int maxLive = 4,
        TimeSpan? idleTimeout = null,
        int maxConcurrentPerPlugin = 4)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLive, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentPerPlugin, 1);
        this.executable = executable;
        this.dataDirectory = dataDirectory;
        this.maxLive = maxLive;
        this.maxConcurrentPerPlugin = maxConcurrentPerPlugin;
        this.idleTimeout = idleTimeout is { } timeout && timeout > TimeSpan.Zero ? timeout : TimeSpan.FromMinutes(5);
        idleTimer = new Timer(static state => ((PluginWorkerSupervisor)state!).OnIdleTick(), this, this.idleTimeout, this.idleTimeout);
    }

    public async Task<CompilePluginResponse> CompileAsync(CompilePluginRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        await compileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var handle = await GetCompileWorkerAsync(ct).ConfigureAwait(false);
                lock (sync)
                {
                    compileBusy = true;
                    compileLastUsed = Stopwatch.GetTimestamp();
                }

                try
                {
                    return await handle.Channel.RequestAsync<CompilePluginRequest, CompilePluginResponse>(
                        WorkerProtocol.OperationCompilePlugin,
                        request,
                        WorkerJsonContext.Default.CompilePluginRequest,
                        WorkerJsonContext.Default.CompilePluginResponse,
                        ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt == 0 &&
                    ex is WorkerProtocolException or IOException or ObjectDisposedException or WorkerHostException)
                {
                    await DropCompileWorkerAsync(handle).ConfigureAwait(false);
                }
                finally
                {
                    lock (sync)
                    {
                        compileBusy = false;
                        compileLastUsed = Stopwatch.GetTimestamp();
                    }
                }
            }
        }
        finally
        {
            compileGate.Release();
        }
    }

    private async Task<WorkerHandle> GetCompileWorkerAsync(CancellationToken ct)
    {
        WorkerHandle? stale;
        lock (sync)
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
            },
            static (type, _, _) => Task.FromException<WorkerPayload>(
                new WorkerRpcException("unsupported_operation", $"The compile worker sent an unexpected request '{type}'.")),
            ct).ConfigureAwait(false);
        WorkerHandle? replaced = null;
        lock (sync)
        {
            if (Volatile.Read(ref disposed) == 0)
            {
                replaced = compileWorker;
                compileWorker = created;
                compileLastUsed = Stopwatch.GetTimestamp();
            }
        }

        if (Volatile.Read(ref disposed) != 0)
        {
            await created.DisposeAsync().ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        }

        if (replaced is not null)
        {
            await replaced.DisposeAsync().ConfigureAwait(false);
        }

        return created;
    }

    private async Task DropCompileWorkerAsync(WorkerHandle handle)
    {
        lock (sync)
        {
            if (ReferenceEquals(compileWorker, handle))
            {
                compileWorker = null;
            }
        }

        await handle.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Loads an approved plugin into its own process; reuses an existing process for the same id and version.</summary>
    public async Task<LoadPluginResponse> LoadAsync(LoadPluginRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var manifest = request.Manifest ?? throw new WorkerHostException("A plugin manifest is required.");
        var pluginId = manifest.PluginId;
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            throw new WorkerHostException("A plugin manifest id is required.");
        }

        var entry = await GetOrCreateEntryAsync(pluginId, manifest, request, ct).ConfigureAwait(false);
        ClaimEntry(entry);
        try
        {
            await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ThrowIfEntryRemoved(entry, pluginId);
                await EnsureLoadedAsync(entry, pluginId, ct).ConfigureAwait(false);
            }
            finally
            {
                entry.Gate.Release();
            }
        }
        finally
        {
            ReleaseEntry(entry);
        }

        return new LoadPluginResponse { PluginId = pluginId, Version = manifest.Version };
    }

    public async Task<ExecutePluginToolResponse> InvokeToolAsync(
        string pluginId,
        string pluginVersion,
        ExecutePluginToolRequest request,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> hostToolCall,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(hostToolCall);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var context = request.Context ?? throw new WorkerHostException("A plugin tool invocation requires a run context.");
        if (string.IsNullOrWhiteSpace(context.RunId))
        {
            throw new WorkerHostException("A plugin tool invocation requires the run id assigned by the control plane.");
        }

        var dispatch = new ToolDispatch(context, hostToolCall);
        if (!active.TryAdd(context.RunId, dispatch))
        {
            return new ExecutePluginToolResponse { Content = $"Run '{context.RunId}' already has a live plugin call.", IsError = true };
        }

        Entry entry;
        try
        {
            entry = ClaimEntry(pluginId, pluginVersion);
        }
        catch
        {
            active.TryRemove(context.RunId, out _);
            throw;
        }

        return await ExecuteToolCoreAsync(entry, pluginId, context.RunId, request, hostToolCall, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Invokes a plugin tool while lazily materializing and loading its package only when no matching worker entry is
    /// already live. An invocation of a warm plugin never reads the assembly or resends it over the channel.
    /// </summary>
    public async Task<ExecutePluginToolResponse> InvokeToolAsync(
        string pluginId,
        string pluginVersion,
        PluginManifest manifest,
        Func<CancellationToken, ValueTask<LoadPluginRequest>> packageLoader,
        ExecutePluginToolRequest request,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> hostToolCall,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(packageLoader);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(hostToolCall);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var context = request.Context ?? throw new WorkerHostException("A plugin tool invocation requires a run context.");
        if (string.IsNullOrWhiteSpace(context.RunId))
        {
            throw new WorkerHostException("A plugin tool invocation requires the run id assigned by the control plane.");
        }

        var dispatch = new ToolDispatch(context, hostToolCall);
        if (!active.TryAdd(context.RunId, dispatch))
        {
            return new ExecutePluginToolResponse { Content = $"Run '{context.RunId}' already has a live plugin call.", IsError = true };
        }

        Entry entry;
        try
        {
            entry = await ClaimOrLoadEntryAsync(pluginId, pluginVersion, manifest, packageLoader, ct).ConfigureAwait(false);
        }
        catch
        {
            active.TryRemove(context.RunId, out _);
            throw;
        }

        return await ExecuteToolCoreAsync(entry, pluginId, context.RunId, request, hostToolCall, ct).ConfigureAwait(false);
    }

    private async Task<ExecutePluginToolResponse> ExecuteToolCoreAsync(
        Entry entry,
        string pluginId,
        string runId,
        ExecutePluginToolRequest request,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> hostToolCall,
        CancellationToken ct)
    {
        var executionHeld = false;
        try
        {
            await entry.Executions.WaitAsync(ct).ConfigureAwait(false);
            executionHeld = true;
            var handle = await GetLoadedHandleAsync(entry, pluginId, ct).ConfigureAwait(false);
            ExecutePluginToolResponse response;
            try
            {
                response = await handle.Channel.RequestWithCancellationGraceAsync<ExecutePluginToolRequest, ExecutePluginToolResponse>(
                    WorkerProtocol.OperationInvokePluginTool,
                    request,
                    WorkerJsonContext.Default.ExecutePluginToolRequest,
                    WorkerJsonContext.Default.ExecutePluginToolResponse,
                    CancellationGrace,
                    ct).ConfigureAwait(false);
            }
            catch (WorkerRequestCanceledException exception) when (!exception.RemoteCompleted)
            {
                await TerminateHandleAsync(entry, handle, pluginId, "plugin tool", request.ToolName).ConfigureAwait(false);
                throw;
            }

            if (response.RequiresTermination)
            {
                await TerminateHandleAsync(entry, handle, pluginId, "plugin tool", request.ToolName).ConfigureAwait(false);
            }

            return response;
        }
        catch (WorkerRpcException ex)
        {
            return new ExecutePluginToolResponse { Content = $"{ex.Code}: {ex.Message}", IsError = true };
        }
        catch (Exception ex) when (ex is WorkerProtocolException or IOException or WorkerHostException)
        {
            ForgeLog.Warn("worker.plugin", "a plugin tool invocation failed", ex);
            return new ExecutePluginToolResponse { Content = $"The plugin worker failed: {ex.Message}", IsError = true };
        }
        finally
        {
            if (executionHeld)
            {
                entry.Executions.Release();
            }

            active.TryRemove(runId, out _);
            ReleaseEntry(entry);
        }
    }

    public async Task<ExecutePluginCommandResponse> InvokeCommandAsync(
        string pluginId,
        string pluginVersion,
        ExecutePluginCommandRequest request,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> hostToolCall,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(hostToolCall);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var context = request.Context ?? throw new WorkerHostException("A plugin command invocation requires a run context.");
        if (string.IsNullOrWhiteSpace(context.RunId))
        {
            throw new WorkerHostException("A plugin command invocation requires the run id assigned by the control plane.");
        }

        var dispatch = new ToolDispatch(context, hostToolCall);
        if (!active.TryAdd(context.RunId, dispatch))
        {
            return new ExecutePluginCommandResponse { Output = $"Run '{context.RunId}' already has a live plugin call.", IsError = true };
        }

        Entry entry;
        try
        {
            entry = ClaimEntry(pluginId, pluginVersion);
        }
        catch
        {
            active.TryRemove(context.RunId, out _);
            throw;
        }

        return await ExecuteCommandCoreAsync(entry, pluginId, context.RunId, request, hostToolCall, ct).ConfigureAwait(false);
    }

    /// <summary>Invokes a plugin command with the same lazy package loading as <see cref="InvokeToolAsync(string, string, PluginManifest, Func{CancellationToken, ValueTask{LoadPluginRequest}}, ExecutePluginToolRequest, Func{ToolCallRequest, WorkerCallContext, CancellationToken, Task{ToolCallResponse}}, CancellationToken)"/>.</summary>
    public async Task<ExecutePluginCommandResponse> InvokeCommandAsync(
        string pluginId,
        string pluginVersion,
        PluginManifest manifest,
        Func<CancellationToken, ValueTask<LoadPluginRequest>> packageLoader,
        ExecutePluginCommandRequest request,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> hostToolCall,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(packageLoader);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(hostToolCall);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var context = request.Context ?? throw new WorkerHostException("A plugin command invocation requires a run context.");
        if (string.IsNullOrWhiteSpace(context.RunId))
        {
            throw new WorkerHostException("A plugin command invocation requires the run id assigned by the control plane.");
        }

        var dispatch = new ToolDispatch(context, hostToolCall);
        if (!active.TryAdd(context.RunId, dispatch))
        {
            return new ExecutePluginCommandResponse { Output = $"Run '{context.RunId}' already has a live plugin call.", IsError = true };
        }

        Entry entry;
        try
        {
            entry = await ClaimOrLoadEntryAsync(pluginId, pluginVersion, manifest, packageLoader, ct).ConfigureAwait(false);
        }
        catch
        {
            active.TryRemove(context.RunId, out _);
            throw;
        }

        return await ExecuteCommandCoreAsync(entry, pluginId, context.RunId, request, hostToolCall, ct).ConfigureAwait(false);
    }

    private async Task<ExecutePluginCommandResponse> ExecuteCommandCoreAsync(
        Entry entry,
        string pluginId,
        string runId,
        ExecutePluginCommandRequest request,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> hostToolCall,
        CancellationToken ct)
    {
        var executionHeld = false;
        try
        {
            await entry.Executions.WaitAsync(ct).ConfigureAwait(false);
            executionHeld = true;
            var handle = await GetLoadedHandleAsync(entry, pluginId, ct).ConfigureAwait(false);
            ExecutePluginCommandResponse response;
            try
            {
                response = await handle.Channel.RequestWithCancellationGraceAsync<ExecutePluginCommandRequest, ExecutePluginCommandResponse>(
                    WorkerProtocol.OperationInvokePluginCommand,
                    request,
                    WorkerJsonContext.Default.ExecutePluginCommandRequest,
                    WorkerJsonContext.Default.ExecutePluginCommandResponse,
                    CancellationGrace,
                    ct).ConfigureAwait(false);
            }
            catch (WorkerRequestCanceledException exception) when (!exception.RemoteCompleted)
            {
                await TerminateHandleAsync(entry, handle, pluginId, "plugin command", request.CommandName).ConfigureAwait(false);
                throw;
            }

            if (response.RequiresTermination)
            {
                await TerminateHandleAsync(entry, handle, pluginId, "plugin command", request.CommandName).ConfigureAwait(false);
            }

            return response;
        }
        catch (WorkerRpcException ex)
        {
            return new ExecutePluginCommandResponse { Output = $"{ex.Code}: {ex.Message}", IsError = true };
        }
        catch (Exception ex) when (ex is WorkerProtocolException or IOException or WorkerHostException)
        {
            ForgeLog.Warn("worker.plugin", "a plugin command invocation failed", ex);
            return new ExecutePluginCommandResponse { Output = $"The plugin worker failed: {ex.Message}", IsError = true };
        }
        finally
        {
            if (executionHeld)
            {
                entry.Executions.Release();
            }

            active.TryRemove(runId, out _);
            ReleaseEntry(entry);
        }
    }

    /// <summary>Stops one plugin's worker (disable, revoke or version switch); in-flight requests are not silently killed by eviction, this is explicit.</summary>
    public async Task StopPluginAsync(string pluginId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Entry? entry;
        WorkerHandle? handle;
        lock (sync)
        {
            if (!entries.Remove(pluginId, out entry))
            {
                return;
            }

            entry.Removed = true;
            handle = entry.Handle;
            entry.Handle = null;
        }

        if (handle is not null)
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }

        DisposeGateIfUnused(entry);
    }

    /// <summary>Number of registered plugin entries whose worker process is currently alive.</summary>
    public int LiveWorkers
    {
        get
        {
            lock (sync)
            {
                var live = 0;
                foreach (var entry in entries.Values)
                {
                    if (entry.Handle is { HasExited: false } handle && !handle.Channel.IsClosed)
                    {
                        live++;
                    }
                }

                return live;
            }
        }
    }

    private async Task<Entry> ClaimOrLoadEntryAsync(
        string pluginId,
        string pluginVersion,
        PluginManifest manifest,
        Func<CancellationToken, ValueTask<LoadPluginRequest>> packageLoader,
        CancellationToken ct)
    {
        lock (sync)
        {
            if (entries.TryGetValue(pluginId, out var existing) &&
                !existing.Removed &&
                string.Equals(existing.Manifest.Version, pluginVersion, StringComparison.Ordinal) &&
                string.Equals(existing.Manifest.AssemblySha256, manifest.AssemblySha256, StringComparison.OrdinalIgnoreCase))
            {
                existing.InFlight++;
                existing.LastUsed = Stopwatch.GetTimestamp();
                return existing;
            }
        }

        var load = await packageLoader(ct).ConfigureAwait(false);
        var loadedManifest = load.Manifest ?? throw new WorkerHostException("A plugin manifest is required.");
        if (!string.Equals(loadedManifest.Version, pluginVersion, StringComparison.Ordinal) ||
            !string.Equals(loadedManifest.AssemblySha256, manifest.AssemblySha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkerHostException(
                $"The verified package of '{pluginId}' does not match the active version '{pluginVersion}'.");
        }

        var entry = await GetOrCreateEntryAsync(pluginId, loadedManifest, load, ct).ConfigureAwait(false);
        lock (sync)
        {
            if (entry.Removed ||
                !string.Equals(entry.Manifest.Version, pluginVersion, StringComparison.Ordinal) ||
                !string.Equals(entry.Manifest.AssemblySha256, manifest.AssemblySha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkerHostException($"Plugin '{pluginId}' changed while its worker was being loaded.");
            }

            entry.InFlight++;
            entry.LastUsed = Stopwatch.GetTimestamp();
            return entry;
        }
    }

    private Entry ClaimEntry(string pluginId, string pluginVersion)
    {
        lock (sync)
        {
            if (!entries.TryGetValue(pluginId, out var entry) || entry.Removed)
            {
                throw new WorkerHostException($"Plugin '{pluginId}' is not loaded.");
            }

            if (!string.IsNullOrEmpty(pluginVersion) && !string.Equals(entry.Manifest.Version, pluginVersion, StringComparison.Ordinal))
            {
                throw new WorkerHostException(
                    $"Plugin '{pluginId}' is loaded at version '{entry.Manifest.Version}', not '{pluginVersion}'.");
            }

            entry.InFlight++;
            entry.LastUsed = Stopwatch.GetTimestamp();
            return entry;
        }
    }

    private void ClaimEntry(Entry entry)
    {
        lock (sync)
        {
            if (entry.Removed)
            {
                throw new WorkerHostException($"Plugin '{entry.Manifest.PluginId}' is being stopped.");
            }

            entry.InFlight++;
            entry.LastUsed = Stopwatch.GetTimestamp();
        }
    }

    private void ThrowIfEntryRemoved(Entry entry, string pluginId)
    {
        lock (sync)
        {
            if (entry.Removed)
            {
                throw new WorkerHostException($"Plugin '{pluginId}' is being stopped or was evicted.");
            }
        }
    }

    private async Task<WorkerHandle> GetLoadedHandleAsync(Entry entry, string pluginId, CancellationToken ct)
    {
        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfEntryRemoved(entry, pluginId);
            return await EnsureLoadedAsync(entry, pluginId, ct).ConfigureAwait(false);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private void ReleaseEntry(Entry entry)
    {
        SemaphoreSlim? gateToDispose = null;
        SemaphoreSlim? executionsToDispose = null;
        lock (sync)
        {
            entry.InFlight--;
            entry.LastUsed = Stopwatch.GetTimestamp();
            if (entry.Removed && entry.InFlight == 0 && !entry.GateDisposed)
            {
                entry.GateDisposed = true;
                gateToDispose = entry.Gate;
                executionsToDispose = entry.Executions;
            }
        }

        if (gateToDispose is not null)
        {
            gateToDispose.Dispose();
            executionsToDispose!.Dispose();
        }
    }

    private void DisposeGateIfUnused(Entry entry)
    {
        SemaphoreSlim? gateToDispose = null;
        SemaphoreSlim? executionsToDispose = null;
        lock (sync)
        {
            if (entry.InFlight == 0 && !entry.GateDisposed)
            {
                entry.GateDisposed = true;
                gateToDispose = entry.Gate;
                executionsToDispose = entry.Executions;
            }
        }

        if (gateToDispose is not null)
        {
            gateToDispose.Dispose();
            executionsToDispose!.Dispose();
        }
    }

    private async Task<Entry> GetOrCreateEntryAsync(
        string pluginId,
        PluginManifest manifest,
        LoadPluginRequest loadRequest,
        CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Entry? victim = null;
            WorkerHandle? victimHandle = null;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                if (entries.TryGetValue(pluginId, out var existing))
                {
                    if (!existing.Removed &&
                        string.Equals(existing.Manifest.Version, manifest.Version, StringComparison.Ordinal) &&
                        string.Equals(existing.Manifest.AssemblySha256, manifest.AssemblySha256, StringComparison.OrdinalIgnoreCase))
                    {
                        existing.LastUsed = Stopwatch.GetTimestamp();
                        return existing;
                    }

                    entries.Remove(pluginId);
                    existing.Removed = true;
                    victim = existing;
                    victimHandle = existing.Handle;
                    existing.Handle = null;
                }
                else
                {
                    if (entries.Count >= maxLive)
                    {
                        var candidate = entries.Values
                            .Where(static entry => entry.InFlight == 0 && !entry.Removed)
                            .OrderBy(static entry => entry.LastUsed)
                            .FirstOrDefault();
                        if (candidate is null)
                        {
                            throw new WorkerHostException(
                                $"All {maxLive} plugin worker slots are busy; wait for a plugin call to finish or raise the worker limit.");
                        }

                        entries.Remove(candidate.Manifest.PluginId);
                        candidate.Removed = true;
                        victim = candidate;
                        victimHandle = candidate.Handle;
                        candidate.Handle = null;
                    }

                    if (victim is null)
                    {
                        var created = new Entry(manifest, loadRequest, maxConcurrentPerPlugin);
                        entries[pluginId] = created;
                        return created;
                    }
                }
            }

            // Dispose the displaced entry outside the supervisor lock, then retry (replacing or inserting).
            if (victimHandle is not null)
            {
                await victimHandle.DisposeAsync().ConfigureAwait(false);
            }

            DisposeGateIfUnused(victim!);
        }
    }

    private async Task<WorkerHandle> EnsureLoadedAsync(Entry entry, string pluginId, CancellationToken ct)
    {
        WorkerHandle? current;
        lock (sync)
        {
            if (entry.Removed)
            {
                throw new WorkerHostException($"Plugin '{pluginId}' is being stopped or was evicted.");
            }

            current = entry.Handle;
        }

        if (current is { HasExited: false } existing && !existing.Channel.IsClosed)
        {
            return existing;
        }

        if (current is not null)
        {
            await current.DisposeAsync().ConfigureAwait(false);
            lock (sync)
            {
                if (ReferenceEquals(entry.Handle, current))
                {
                    entry.Handle = null;
                }
            }
        }

        var handle = await WorkerHandle.StartAsync(
            new WorkerHostOptions
            {
                PipeName = WorkerHostOptions.NewPipeName(),
                Mode = WorkerProtocol.ModePlugin,
                ExecutablePath = executable,
                DataDirectory = dataDirectory,
            },
            HandleHostCall,
            ct).ConfigureAwait(false);
        try
        {
            await handle.Channel.RequestAsync<LoadPluginRequest, LoadPluginResponse>(
                WorkerProtocol.OperationLoadPlugin,
                new LoadPluginRequest { Manifest = entry.Manifest, Assembly = entry.Assembly },
                WorkerJsonContext.Default.LoadPluginRequest,
                WorkerJsonContext.Default.LoadPluginResponse,
                ct).ConfigureAwait(false);
            lock (sync)
            {
                if (entry.Removed)
                {
                    throw new WorkerHostException($"Plugin '{pluginId}' is being stopped or was evicted.");
                }

                entry.Handle = handle;
                entry.LastUsed = Stopwatch.GetTimestamp();
            }

            return handle;
        }
        catch
        {
            await handle.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task TerminateHandleAsync(
        Entry entry,
        WorkerHandle expectedHandle,
        string pluginId,
        string kind,
        string subject)
    {
        WorkerHandle? handle;
        lock (sync)
        {
            if (!ReferenceEquals(entry.Handle, expectedHandle))
            {
                return;
            }

            handle = entry.Handle;
            entry.Handle = null;
        }

        if (handle is null)
        {
            return;
        }

        ForgeLog.Warn(
            "worker.plugin",
            $"the plugin {kind} '{subject}' of '{pluginId}' exceeded its deadline; its worker process is being stopped.");
        await handle.DisposeAsync().ConfigureAwait(false);
    }

    private Task<WorkerPayload> HandleHostCall(string type, WorkerPayload payload, CancellationToken token)
    {
        if (!string.Equals(type, WorkerProtocol.OperationHostToolCall, StringComparison.Ordinal))
        {
            throw new WorkerRpcException("unsupported_operation", $"The plugin worker sent an unknown request '{type}'.");
        }

        var call = payload.DeserializeToolCall();
        if (string.IsNullOrWhiteSpace(call.RunId) || !active.TryGetValue(call.RunId, out var dispatch))
        {
            return Task.FromResult(WorkerPayload.From(
                new ToolCallResponse
                {
                    Content = $"The control plane has no active run '{call.RunId}' for this plugin call.",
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
                ForgeLog.Report("worker.plugin.tool_call", ex);
                return WorkerPayload.From(
                    new ToolCallResponse { Content = $"The control plane failed '{call.ToolName}': {ex.Message}", IsError = true },
                    WorkerJsonContext.Default.ToolCallResponse);
            }
        }
    }

    private void OnIdleTick()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        var stale = new List<(Entry Entry, WorkerHandle? Handle)>();
        WorkerHandle? staleCompile = null;
        lock (sync)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            if (compileWorker is { } idleCompile &&
                !compileBusy &&
                Stopwatch.GetElapsedTime(compileLastUsed) >= idleTimeout)
            {
                staleCompile = idleCompile;
                compileWorker = null;
            }

            foreach (var entry in entries.Values)
            {
                if (entry.InFlight != 0 || entry.Removed ||
                    Stopwatch.GetElapsedTime(entry.LastUsed) < idleTimeout)
                {
                    continue;
                }

                entries.Remove(entry.Manifest.PluginId);
                entry.Removed = true;
                var handle = entry.Handle;
                entry.Handle = null;
                stale.Add((entry, handle));
            }
        }

        if (stale.Count == 0 && staleCompile is null)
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
                    ForgeLog.Warn("worker.plugin.evict", "an idle compile worker failed to stop cleanly", ex);
                }
            }

            foreach (var (entry, handle) in stale)
            {
                try
                {
                    if (handle is not null)
                    {
                        await handle.DisposeAsync().ConfigureAwait(false);
                    }

                    DisposeGateIfUnused(entry);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ForgeLog.Warn("worker.plugin.evict", $"An idle plugin worker of '{entry.Manifest.PluginId}' failed to stop cleanly.", ex);
                }
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        await idleTimer.DisposeAsync().ConfigureAwait(false);
        await lifetime.CancelAsync().ConfigureAwait(false);
        List<Entry> all;
        WorkerHandle? compile;
        lock (sync)
        {
            all = [.. entries.Values];
            entries.Clear();
            foreach (var entry in all)
            {
                entry.Removed = true;
            }

            compile = compileWorker;
            compileWorker = null;
        }

        if (compile is not null)
        {
            await compile.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var entry in all)
        {
            WorkerHandle? handle;
            lock (sync)
            {
                handle = entry.Handle;
                entry.Handle = null;
            }

            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }

            DisposeGateIfUnused(entry);
        }

        await compileGate.WaitAsync().ConfigureAwait(false);
        compileGate.Release();
        compileGate.Dispose();
        lifetime.Dispose();
    }

    private sealed record ToolDispatch(
        WorkerCallContext Context,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> Handler);

    private sealed class Entry
    {
        public Entry(PluginManifest manifest, LoadPluginRequest load, int maxConcurrentPerPlugin)
        {
            Manifest = manifest;
            Assembly = load.Assembly;
            Executions = new SemaphoreSlim(maxConcurrentPerPlugin, maxConcurrentPerPlugin);
            LastUsed = Stopwatch.GetTimestamp();
        }

        public PluginManifest Manifest { get; }

        public byte[] Assembly { get; }

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public SemaphoreSlim Executions { get; }

        public WorkerHandle? Handle;

        public long LastUsed;

        public int InFlight;

        public bool Removed;

        public bool GateDisposed;
    }
}
