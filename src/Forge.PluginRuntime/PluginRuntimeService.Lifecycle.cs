using Forge.Abstractions.Logging;
using Forge.Approval;
using Forge.Worker.Contracts;

namespace Forge.PluginRuntime;

public sealed partial class PluginRuntimeService
{
    /// <summary>Lists every installed plugin, ordered by plugin id ordinal, with verified package metadata and status.</summary>
    public async Task<IReadOnlyList<InstalledPlugin>> ListInstalledAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ListInstalledCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>Lists tools of every runnable plugin, deterministically sorted by <c>(PluginId, ToolName)</c> ordinal.</summary>
    public async Task<IReadOnlyList<PluginToolDescriptor>> ListAvailableToolsAsync(CancellationToken ct = default) =>
        (await ReadCatalogAsync(ct).ConfigureAwait(false)).Tools;

    /// <summary>
    /// Reads one verified snapshot of the installed plugin surface: runnable tools sorted by <c>(PluginId, ToolName)</c>
    /// ordinal, the installed plugin count and the runnable command count. Catalog refreshes and inventory reads share
    /// this one scan instead of verifying every package twice.
    /// </summary>
    public async Task<PluginCatalogSnapshot> ReadCatalogAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var installed = await ListInstalledCoreAsync(ct).ConfigureAwait(false);
            var tools = new List<PluginToolDescriptor>();
            var commands = 0;
            foreach (var plugin in installed)
            {
                if (!plugin.IsRunnable)
                {
                    continue;
                }

                commands += plugin.Manifest.Commands.Count;
                foreach (var tool in plugin.Manifest.Tools)
                {
                    tools.Add(new PluginToolDescriptor
                    {
                        PluginId = plugin.PluginId,
                        Version = plugin.Version,
                        Tool = tool,
                    });
                }
            }

            tools.Sort(static (left, right) =>
            {
                var byPlugin = string.CompareOrdinal(left.PluginId, right.PluginId);
                return byPlugin != 0 ? byPlugin : string.CompareOrdinal(left.Tool.Name, right.Tool.Name);
            });
            return new PluginCatalogSnapshot
            {
                Tools = tools,
                PluginCount = installed.Count,
                CommandCount = commands,
            };
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>Marks the active version disabled, stops its worker and persists the block.</summary>
    public async Task<InstalledPlugin> DisablePluginAsync(string pluginId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var id = RequirePluginId(pluginId);
        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await GetPluginGate(id).EnterWriteAsync(ct).ConfigureAwait(false);
            var state = await ReadStateAsync(id, ct).ConfigureAwait(false)
                ?? throw new PluginRuntimeException("unknown_plugin", $"No plugin '{id}' is installed.");
            var active = state.Active
                ?? throw new PluginRuntimeException("invalid_state", $"The state of '{id}' has no active version.");
            _ = approvals.Get(id, active.Version)
                ?? throw new PluginRuntimeException("unknown_plugin", $"No approval record exists for plugin '{id}' {active.Version}.");
            await supervisor.StopPluginAsync(id, ct).ConfigureAwait(false);
            var disabled = approvals.Disable(id, active.Version, CancellationToken.None)
                ?? throw new PluginRuntimeException("unknown_plugin", $"No approval record exists for plugin '{id}' {active.Version}.");
            return await BuildInstalledViewAsync(id, active, disabled, ct).ConfigureAwait(false);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>Lifts a disabled status; the plugin runs again only when its approval still covers the installed bytes.</summary>
    public async Task<InstalledPlugin> EnablePluginAsync(string pluginId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var id = RequirePluginId(pluginId);
        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await GetPluginGate(id).EnterWriteAsync(ct).ConfigureAwait(false);
            var state = await ReadStateAsync(id, ct).ConfigureAwait(false)
                ?? throw new PluginRuntimeException("unknown_plugin", $"No plugin '{id}' is installed.");
            var active = state.Active
                ?? throw new PluginRuntimeException("invalid_state", $"The state of '{id}' has no active version.");
            var record = approvals.Get(id, active.Version)
                ?? throw new PluginRuntimeException("unknown_plugin", $"No approval record exists for plugin '{id}' {active.Version}.");
            var loaded = await LoadVersionPackageAsync(id, active, "invalid_package", ct).ConfigureAwait(false);
            await EnsureNoActivationCollisionsAsync(id, loaded.Staged.Manifest, ct).ConfigureAwait(false);
            var enabled = approvals.Enable(id, active.Version, CancellationToken.None) ?? record;
            return await BuildInstalledViewAsync(id, active, enabled, ct).ConfigureAwait(false);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>
    /// Uninstalls a plugin for good: stops its worker, marks every installed version uninstalled (a permanent block)
    /// and removes its package directory and pending draft.
    /// </summary>
    public async Task DeletePluginAsync(string pluginId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var id = RequirePluginId(pluginId);
        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await GetPluginGate(id).EnterWriteAsync(ct).ConfigureAwait(false);
            var state = await ReadStateAsync(id, ct).ConfigureAwait(false)
                ?? throw new PluginRuntimeException("unknown_plugin", $"No plugin '{id}' is installed.");
            var active = state.Active
                ?? throw new PluginRuntimeException("invalid_state", $"The state of '{id}' has no active version.");
            var pointers = new List<PluginVersionPointer> { active };
            if (state.History is { } history)
            {
                pointers.AddRange(history);
            }

            await supervisor.StopPluginAsync(id, ct).ConfigureAwait(false);
            var markedVersions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in approvals.List())
            {
                if (!string.Equals(record.PluginId, id, StringComparison.Ordinal))
                {
                    continue;
                }

                markedVersions.Add(record.Version);
                approvals.Upsert(
                    record with { Status = PluginStatus.Uninstalled, ApprovedHash = null },
                    CancellationToken.None);
            }

            foreach (var pointer in pointers)
            {
                if (!markedVersions.Add(pointer.Version))
                {
                    continue;
                }

                approvals.Upsert(
                    new PluginRecord
                    {
                        PluginId = id,
                        Version = pointer.Version,
                        SourceHash = pointer.SourceHash,
                        DependencyHash = pointer.DependencyHash,
                        SdkVersion = pointer.SdkVersion,
                        Status = PluginStatus.Uninstalled,
                    },
                    CancellationToken.None);
            }

            DeleteTreeStrict(PendingDirectory(id), "delete_failed", $"The staged draft of '{id}'");
            DeleteTreeStrict(PluginDirectory(id), "delete_failed", $"The plugin directory of '{id}'");
            InvalidateVerifiedPackages(id);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>Invokes one declared tool through the plugin's worker, lazily starting it and verifying its approved hashes.</summary>
    public async Task<ExecutePluginToolResponse> InvokeToolAsync(
        string pluginId,
        ExecutePluginToolRequest request,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> hostToolCall,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var id = RequirePluginId(pluginId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(hostToolCall);
        if (request.Context is null || string.IsNullOrWhiteSpace(request.Context.RunId))
        {
            throw new PluginRuntimeException("invalid_request", "A plugin tool invocation requires the run context assigned by the control plane.");
        }

        if (request.TimeoutMilliseconds <= 0)
        {
            throw new PluginRuntimeException("invalid_request", "The plugin tool timeout must be positive.");
        }

        var timeout = Math.Clamp(request.TimeoutMilliseconds, 1, MaxTimeoutMilliseconds);
        var invocation = request with
        {
            ArgumentsJson = request.ArgumentsJson ?? "{}",
            TimeoutMilliseconds = timeout,
        };
        using var lease = await GetPluginGate(id).EnterReadAsync(ct).ConfigureAwait(false);
        var prepared = await PrepareActiveForInvocationAsync(id, ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout + HostDeadlineGraceMilliseconds);
        try
        {
            return await supervisor.InvokeToolAsync(
                id,
                prepared.Staged.Version,
                prepared.Staged.Manifest,
                token => LoadWorkerPackageAsync(id, prepared.Pointer, prepared.Staged.Manifest, token),
                invocation,
                hostToolCall,
                deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await StopWorkerAfterInterruptionAsync(id).ConfigureAwait(false);
            return new ExecutePluginToolResponse
            {
                Content = $"Tool '{request.ToolName}' did not finish within {timeout} ms; the plugin worker was stopped.",
                IsError = true,
            };
        }
        catch (OperationCanceledException exception)
        {
            if (exception is not WorkerRequestCanceledException { RemoteCompleted: true })
            {
                await StopWorkerAfterInterruptionAsync(id).ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>Invokes one declared command through the plugin's worker, with the same verification and timeout handling as tools.</summary>
    public async Task<ExecutePluginCommandResponse> InvokeCommandAsync(
        string pluginId,
        ExecutePluginCommandRequest request,
        Func<ToolCallRequest, WorkerCallContext, CancellationToken, Task<ToolCallResponse>> hostToolCall,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var id = RequirePluginId(pluginId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(hostToolCall);
        if (string.IsNullOrWhiteSpace(request.CommandName))
        {
            throw new PluginRuntimeException("invalid_request", "A plugin command name is required.");
        }

        if (request.Context is null || string.IsNullOrWhiteSpace(request.Context.RunId))
        {
            throw new PluginRuntimeException("invalid_request", "A plugin command invocation requires the run context assigned by the control plane.");
        }

        if (request.TimeoutMilliseconds <= 0)
        {
            throw new PluginRuntimeException("invalid_request", "The plugin command timeout must be positive.");
        }

        var timeout = Math.Clamp(request.TimeoutMilliseconds, 1, MaxTimeoutMilliseconds);
        var invocation = request with
        {
            Arguments = request.Arguments ?? string.Empty,
            TimeoutMilliseconds = timeout,
        };
        using var lease = await GetPluginGate(id).EnterReadAsync(ct).ConfigureAwait(false);
        var prepared = await PrepareActiveForInvocationAsync(id, ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout + HostDeadlineGraceMilliseconds);
        try
        {
            return await supervisor.InvokeCommandAsync(
                id,
                prepared.Staged.Version,
                prepared.Staged.Manifest,
                token => LoadWorkerPackageAsync(id, prepared.Pointer, prepared.Staged.Manifest, token),
                invocation,
                hostToolCall,
                deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await StopWorkerAfterInterruptionAsync(id).ConfigureAwait(false);
            return new ExecutePluginCommandResponse
            {
                Output = $"Command '{request.CommandName}' did not finish within {timeout} ms; the plugin worker was stopped.",
                IsError = true,
            };
        }
        catch (OperationCanceledException exception)
        {
            if (exception is not WorkerRequestCanceledException { RemoteCompleted: true })
            {
                await StopWorkerAfterInterruptionAsync(id).ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>Explicitly stops one plugin's live worker process; the next call starts a fresh worker lazily.</summary>
    public async Task StopPluginAsync(string pluginId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var id = RequirePluginId(pluginId);
        await supervisor.StopPluginAsync(id, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<InstalledPlugin>> ListInstalledCoreAsync(CancellationToken ct)
    {
        if (!Directory.Exists(pluginsRoot))
        {
            return [];
        }

        string[] directories;
        try
        {
            directories = Directory.GetDirectories(pluginsRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("plugin.runtime.list", $"The plugins directory '{pluginsRoot}' could not be listed.", exception);
            throw new PluginRuntimeException(
                "plugins_unavailable",
                $"The plugins directory '{pluginsRoot}' could not be listed: {exception.Message}",
                exception);
        }

        Array.Sort(directories, StringComparer.Ordinal);
        var installed = new List<InstalledPlugin>(directories.Length);
        foreach (var directory in directories)
        {
            ct.ThrowIfCancellationRequested();
            var pluginId = Path.GetFileName(directory);
            if (pluginId is null || !PluginNames.IsSafeSegment(pluginId))
            {
                continue;
            }

            try
            {
                EnsureNoLink(directory, "invalid_state", "The plugin directory");
                var state = await ReadStateAsync(pluginId, ct).ConfigureAwait(false);
                if (state?.Active is not { } active)
                {
                    continue;
                }

                var record = approvals.Get(pluginId, active.Version);
                installed.Add(await BuildInstalledViewAsync(pluginId, active, record, ct).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is PluginRuntimeException or IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("plugin.runtime.list", $"The plugin directory '{pluginId}' could not be read and was skipped.", exception);
            }
        }

        return installed;
    }

    private async Task<PreparedPlugin> PrepareActiveForInvocationAsync(string pluginId, CancellationToken ct)
    {
        var state = await ReadStateAsync(pluginId, ct).ConfigureAwait(false)
            ?? throw new PluginRuntimeException("unknown_plugin", $"No plugin '{pluginId}' is installed.");
        var active = state.Active
            ?? throw new PluginRuntimeException("invalid_state", $"The state of '{pluginId}' has no active version.");
        var loaded = await LoadVersionPackageAsync(pluginId, active, "plugin_not_runnable", ct).ConfigureAwait(false);
        var record = approvals.Get(pluginId, active.Version);
        var decision = ApprovalEngine.Evaluate(Candidate(pluginId, loaded.Staged), record);
        if (!decision.IsAllowed)
        {
            throw new PluginRuntimeException("plugin_not_runnable", $"Plugin '{pluginId}' {active.Version} cannot run: {decision.Reason}");
        }

        return new PreparedPlugin(loaded.Staged, active);
    }

    private async ValueTask<LoadPluginRequest> LoadWorkerPackageAsync(
        string pluginId,
        PluginVersionPointer pointer,
        PluginManifest manifest,
        CancellationToken ct)
    {
        var assembly = await LoadApprovedAssemblyAsync(pluginId, pointer, ct).ConfigureAwait(false);
        return new LoadPluginRequest { Manifest = manifest, Assembly = assembly };
    }

    private sealed record PreparedPlugin(StagedPlugin Staged, PluginVersionPointer Pointer);

    /// <summary>
    /// Refuses to activate a plugin whose declared tool or command names collide with another runnable installed plugin.
    /// Activation paths call this before mutating state, so two plugins can never claim the same callable identity.
    /// </summary>
    private async Task EnsureNoActivationCollisionsAsync(
        string pluginId,
        PluginManifest manifest,
        CancellationToken ct)
    {
        var installed = await ListInstalledCoreAsync(ct).ConfigureAwait(false);
        foreach (var other in installed)
        {
            if (!other.IsRunnable || string.Equals(other.PluginId, pluginId, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var tool in manifest.Tools)
            {
                foreach (var existing in other.Manifest.Tools)
                {
                    if (string.Equals(tool.Name, existing.Name, StringComparison.Ordinal))
                    {
                        throw new PluginRuntimeException(
                            "tool_name_conflict",
                            $"Tool '{tool.Name}' is already provided by plugin '{other.PluginId}'; choose a different tool name.");
                    }
                }
            }

            foreach (var command in manifest.Commands)
            {
                foreach (var existing in other.Manifest.Commands)
                {
                    if (string.Equals(command.Name, existing.Name, StringComparison.Ordinal))
                    {
                        throw new PluginRuntimeException(
                            "command_name_conflict",
                            $"Command '{command.Name}' is already provided by plugin '{other.PluginId}'; choose a different command name.");
                    }
                }
            }
        }
    }

    private async Task StopWorkerAfterInterruptionAsync(string pluginId)
    {
        try
        {
            await supervisor.StopPluginAsync(pluginId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("plugin.runtime.worker_stop", $"The worker for '{pluginId}' could not be stopped after an interrupted call.", exception);
        }
    }
}
