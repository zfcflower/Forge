using Forge.Logging;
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

    /// <summary>Switches one plugin on or off; disabling stops its worker, enabling re-checks activation collisions first.</summary>
    public async Task<InstalledPlugin> SetEnabledAsync(string pluginId, bool enabled, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var id = RequirePluginId(pluginId);
        InstalledPlugin result;
        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await GetPluginGate(id).EnterWriteAsync(ct).ConfigureAwait(false);
            var state = await ReadStateAsync(id, ct).ConfigureAwait(false)
                ?? throw new PluginRuntimeException("unknown_plugin", $"No plugin '{id}' is installed.");
            var active = state.Active
                ?? throw new PluginRuntimeException("invalid_state", $"The state of '{id}' has no active version.");
            if (state.Enabled == enabled)
            {
                return await BuildInstalledViewAsync(id, active, enabled, ct).ConfigureAwait(false);
            }

            if (enabled)
            {
                var loaded = await LoadVersionPackageAsync(id, active, "invalid_package", ct).ConfigureAwait(false);
                await EnsureNoActivationCollisionsAsync(id, loaded.Package.Manifest, ct).ConfigureAwait(false);
            }
            else
            {
                await supervisor.StopPluginAsync(id, ct).ConfigureAwait(false);
            }

            await WriteStateAsync(id, state with { Enabled = enabled }, ct).ConfigureAwait(false);
            result = await BuildInstalledViewAsync(id, active, enabled, ct).ConfigureAwait(false);
        }
        finally
        {
            mutationGate.Release();
        }

        RaiseChanged();
        return result;
    }

    /// <summary>Uninstalls a plugin for good: stops its worker and removes its package directory; the id and version can be installed again.</summary>
    public async Task DeletePluginAsync(string pluginId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var id = RequirePluginId(pluginId);
        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await GetPluginGate(id).EnterWriteAsync(ct).ConfigureAwait(false);
            _ = await ReadStateAsync(id, ct).ConfigureAwait(false)
                ?? throw new PluginRuntimeException("unknown_plugin", $"No plugin '{id}' is installed.");
            await supervisor.StopPluginAsync(id, ct).ConfigureAwait(false);
            DeleteTreeStrict(PluginDirectory(id), "delete_failed", $"The plugin directory of '{id}'");
            InvalidateVerifiedPackages(id);
        }
        finally
        {
            mutationGate.Release();
        }

        RaiseChanged();
    }

    /// <summary>Invokes one declared tool through the plugin's worker, lazily starting it and verifying the recorded hashes.</summary>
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
                prepared.Package.Version,
                prepared.Package.Manifest,
                token => LoadWorkerPackageAsync(id, prepared.Pointer, prepared.Package.Manifest, token),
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
                prepared.Package.Version,
                prepared.Package.Manifest,
                token => LoadWorkerPackageAsync(id, prepared.Pointer, prepared.Package.Manifest, token),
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
                    // A directory under the plugins root without a state file is not an installed plugin: a half-finished
                    // install. Removing it keeps the root equal to the registry.
                    DeleteTreeStrict(directory, "invalid_state", $"The plugin directory '{pluginId}'");
                    ForgeLog.Warn("plugin.runtime.list", $"The plugin directory '{pluginId}' has no state file and was removed.");
                    continue;
                }

                installed.Add(await BuildInstalledViewAsync(pluginId, active, state.Enabled, ct).ConfigureAwait(false));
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
        if (!state.Enabled)
        {
            throw new PluginRuntimeException("plugin_disabled", $"Plugin '{pluginId}' {active.Version} is disabled in settings.");
        }

        var loaded = await LoadVersionPackageAsync(pluginId, active, "plugin_not_runnable", ct).ConfigureAwait(false);
        return new PreparedPlugin(loaded.Package, active);
    }

    private async ValueTask<LoadPluginRequest> LoadWorkerPackageAsync(
        string pluginId,
        PluginVersionPointer pointer,
        PluginManifest manifest,
        CancellationToken ct)
    {
        var assembly = await LoadPluginAssemblyAsync(pluginId, pointer, ct).ConfigureAwait(false);
        return new LoadPluginRequest { Manifest = manifest, Assembly = assembly };
    }

    private sealed record PreparedPlugin(PluginPackage Package, PluginVersionPointer Pointer);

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
