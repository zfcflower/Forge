using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Forge.Logging;
using Forge.Plugin.Sdk;
using Forge.Worker.Contracts;

namespace Forge.ClrWorker;

internal interface IWorkerSession : IDisposable
{
    Task<WorkerPayload> HandleRequestAsync(string type, WorkerPayload payload, CancellationToken ct);

    void StartIdleWarmUp()
    {
    }
}

/// <summary>
/// Hosts one declarative plugin in a single worker process: compile mode derives and emits without running plugin code;
/// plugin mode verifies the assembly and manifest, loads the plugin and dispatches only its declared tools/commands.
/// </summary>
internal sealed class PluginWorkerSession : IWorkerSession
{
    private const int MaxTimeoutMilliseconds = 1_200_000;
    private static readonly TimeSpan CancellationGrace = TimeSpan.FromSeconds(2);

    private readonly WorkerChannel channel;
    private volatile object? instance;
    private Dictionary<string, ToolEntry> tools = new(StringComparer.Ordinal);
    private Dictionary<string, CommandEntry> commands = new(StringComparer.Ordinal);

    public PluginWorkerSession(WorkerChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        this.channel = channel;
    }

    public void Dispose()
    {
        tools = new Dictionary<string, ToolEntry>(0);
        commands = new Dictionary<string, CommandEntry>(0);
        instance = null;
    }

    public async Task<WorkerPayload> HandleRequestAsync(string type, WorkerPayload payload, CancellationToken ct)
    {
        switch (type)
        {
            case WorkerProtocol.OperationCompilePlugin:
            {
                var request = Read<CompilePluginRequest>(payload, WorkerJsonContext.Default.CompilePluginRequest);
                var response = DeclarativePluginCompiler.Compile(request, ct);
                return WorkerPayload.From(response, WorkerJsonContext.Default.CompilePluginResponse);
            }

            case WorkerProtocol.OperationLoadPlugin:
            {
                var request = Read<LoadPluginRequest>(payload, WorkerJsonContext.Default.LoadPluginRequest);
                var response = Load(request);
                return WorkerPayload.From(response, WorkerJsonContext.Default.LoadPluginResponse);
            }

            case WorkerProtocol.OperationInvokePluginTool:
            {
                var request = Read<ExecutePluginToolRequest>(payload, WorkerJsonContext.Default.ExecutePluginToolRequest);
                return await InvokeToolAsync(request, ct).ConfigureAwait(false);
            }

            case WorkerProtocol.OperationInvokePluginCommand:
            {
                var request = Read<ExecutePluginCommandRequest>(payload, WorkerJsonContext.Default.ExecutePluginCommandRequest);
                return await InvokeCommandAsync(request, ct).ConfigureAwait(false);
            }

            default:
                throw new WorkerRpcException(
                    "unsupported_operation",
                    $"The plugin worker does not serve '{type}'; it only compiles, loads and executes declared plugin contributions.");
        }
    }

    private static T Read<T>(WorkerPayload payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        try
        {
            return payload.Deserialize(info);
        }
        catch (WorkerProtocolException ex)
        {
            throw new WorkerRpcException("invalid_arguments", ex.Message);
        }
    }

    private LoadPluginResponse Load(LoadPluginRequest request)
    {
        var requested = request.Manifest ?? throw new WorkerRpcException("invalid_arguments", "plugin.load requires a manifest.");
        if (instance is not null)
        {
            throw new WorkerRpcException("already_loaded", "This plugin worker already holds a loaded plugin.");
        }

        if (string.IsNullOrWhiteSpace(requested.PluginId) ||
            string.IsNullOrWhiteSpace(requested.Version) ||
            string.IsNullOrWhiteSpace(requested.EntryTypeName))
        {
            throw new WorkerRpcException("invalid_artifact", "The plugin manifest is missing its id, version or entry type.");
        }

        if (request.Assembly is not { Length: > 0 })
        {
            throw new WorkerRpcException("invalid_artifact", "plugin.load carries no assembly image.");
        }

        var actual = Convert.ToHexStringLower(SHA256.HashData(request.Assembly));
        if (!string.Equals(actual, requested.AssemblySha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkerRpcException(
                "invalid_artifact",
                $"The plugin assembly hash '{actual}' does not match the approved manifest hash '{requested.AssemblySha256}'.");
        }

        AssemblyLoadContext context;
        Assembly assembly;
        object created;
        try
        {
            context = new AssemblyLoadContext("forge-clrworker-plugin", isCollectible: false);
            using var image = new MemoryStream(request.Assembly, writable: false);
            assembly = context.LoadFromStream(image);
            var type = assembly.GetType(requested.EntryTypeName, throwOnError: false)
                ?? throw new InvalidOperationException(
                    $"The plugin assembly has no entry type '{requested.EntryTypeName}'.");
            if (type.IsAbstract || !type.IsClass)
            {
                throw new InvalidOperationException($"The entry type '{requested.EntryTypeName}' is not a concrete class.");
            }

            created = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException($"The entry type '{requested.EntryTypeName}' could not be constructed.");
        }
        catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or InvalidOperationException
            or MissingMethodException or TypeLoadException or ArgumentException or MemberAccessException
            or TargetInvocationException)
        {
            throw new WorkerRpcException("invalid_artifact", $"The plugin assembly could not be loaded: {ex.Message}");
        }

        var foundTools = new Dictionary<string, ToolEntry>(StringComparer.Ordinal);
        var foundCommands = new Dictionary<string, CommandEntry>(StringComparer.Ordinal);
        foreach (var tool in requested.Tools ?? [])
        {
            if (tool is null || string.IsNullOrWhiteSpace(tool.Name) || string.IsNullOrWhiteSpace(tool.MethodName))
            {
                throw new WorkerRpcException("invalid_artifact", "A tool declaration is missing its name or method.");
            }

            var argumentType = assembly.GetType(tool.ArgTypeName, throwOnError: false);
            if (argumentType is null)
            {
                throw new WorkerRpcException(
                    "invalid_artifact",
                    $"Tool '{tool.Name}' argument type '{tool.ArgTypeName}' does not exist in the plugin assembly.");
            }

            var method = created.GetType().GetMethod(
                tool.MethodName,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static,
                binder: null,
                types: [argumentType, typeof(PluginToolContext), typeof(CancellationToken)],
                modifiers: null) ?? throw new WorkerRpcException(
                    "invalid_artifact",
                    $"Tool '{tool.Name}' has no matching method '{tool.MethodName}'.");
            if (!foundTools.TryAdd(tool.Name, new ToolEntry(method, argumentType)))
            {
                throw new WorkerRpcException(
                    "invalid_artifact",
                    $"Tool '{tool.Name}' is declared more than once in the manifest.");
            }
        }

        foreach (var command in requested.Commands ?? [])
        {
            if (command is null || string.IsNullOrWhiteSpace(command.Name) || string.IsNullOrWhiteSpace(command.MethodName))
            {
                throw new WorkerRpcException("invalid_artifact", "A command declaration is missing its name or method.");
            }

            var method = created.GetType().GetMethod(
                command.MethodName,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static,
                binder: null,
                types: [typeof(string), typeof(PluginToolContext), typeof(CancellationToken)],
                modifiers: null) ?? throw new WorkerRpcException(
                    "invalid_artifact",
                    $"Command '{command.Name}' has no matching method '{command.MethodName}'.");
            if (!foundCommands.TryAdd(command.Name, new CommandEntry(method)))
            {
                throw new WorkerRpcException(
                    "invalid_artifact",
                    $"Command '{command.Name}' is declared more than once in the manifest.");
            }
        }

        tools = foundTools;
        commands = foundCommands;
        instance = created;
        return new LoadPluginResponse { PluginId = requested.PluginId, Version = requested.Version };
    }

    private async Task<WorkerPayload> InvokeToolAsync(ExecutePluginToolRequest request, CancellationToken ct)
    {
        if (instance is null)
        {
            throw new WorkerRpcException("not_loaded", "No plugin is loaded in this worker.");
        }

        var toolName = request.ToolName ?? string.Empty;
        if (!tools.TryGetValue(toolName, out var entry))
        {
            return ErrorTool($"The plugin does not declare a tool named '{toolName}'.");
        }

        var context = CreateContext(request.Context);
        var timeout = Math.Clamp(request.TimeoutMilliseconds, 1, MaxTimeoutMilliseconds);
        object? arguments;
        try
        {
            arguments = JsonSerializer.Deserialize(
                string.IsNullOrWhiteSpace(request.ArgumentsJson) ? "{}" : request.ArgumentsJson,
                entry.ArgumentType,
                PluginJson.Options);
        }
        catch (JsonException ex)
        {
            return ErrorTool($"The arguments of tool '{request.ToolName}' are not valid for its schema: {ex.Message}");
        }

        if (arguments is null)
        {
            return ErrorTool($"The arguments of tool '{request.ToolName}' must be a JSON object.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            var result = await InvokeAsync<PluginToolResult>(
                entry.Method,
                arguments,
                context,
                toolName,
                timeoutCts.Token,
                ct).ConfigureAwait(false);
            return WorkerPayload.From(
                new ExecutePluginToolResponse
                {
                    Content = result?.Content ?? string.Empty,
                    IsError = result?.IsError ?? false,
                },
                WorkerJsonContext.Default.ExecutePluginToolResponse);
        }
        catch (PluginTimeoutException)
        {
            return WorkerPayload.From(
                new ExecutePluginToolResponse
                {
                    Content = $"Tool '{toolName}' did not finish within {timeout} ms; its plugin worker will be stopped.",
                    IsError = true,
                    RequiresTermination = true,
                },
                WorkerJsonContext.Default.ExecutePluginToolResponse);
        }
        catch (PluginInvocationException ex)
        {
            return ErrorTool(ex.Message);
        }
    }

    private async Task<WorkerPayload> InvokeCommandAsync(ExecutePluginCommandRequest request, CancellationToken ct)
    {
        if (instance is null)
        {
            throw new WorkerRpcException("not_loaded", "No plugin is loaded in this worker.");
        }

        var commandName = request.CommandName ?? string.Empty;
        if (!commands.TryGetValue(commandName, out var entry))
        {
            return ErrorCommand($"The plugin does not declare a command named '{commandName}'.");
        }

        var context = CreateContext(request.Context);
        var timeout = Math.Clamp(request.TimeoutMilliseconds, 1, MaxTimeoutMilliseconds);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            var result = await InvokeAsync<PluginCommandResult>(
                entry.Method,
                request.Arguments ?? string.Empty,
                context,
                commandName,
                timeoutCts.Token,
                ct).ConfigureAwait(false);
            return WorkerPayload.From(
                new ExecutePluginCommandResponse
                {
                    Output = result?.Output ?? string.Empty,
                    PromptToSend = result?.PromptToSend,
                    IsError = result?.IsError ?? false,
                },
                WorkerJsonContext.Default.ExecutePluginCommandResponse);
        }
        catch (PluginTimeoutException)
        {
            return WorkerPayload.From(
                new ExecutePluginCommandResponse
                {
                    Output = $"Command '{commandName}' did not finish within {timeout} ms; its plugin worker will be stopped.",
                    IsError = true,
                    RequiresTermination = true,
                },
                WorkerJsonContext.Default.ExecutePluginCommandResponse);
        }
        catch (PluginInvocationException ex)
        {
            return ErrorCommand(ex.Message);
        }
    }

    private PluginToolContext CreateContext(WorkerCallContext context)
    {
        if (context is null || string.IsNullOrWhiteSpace(context.RunId))
        {
            throw new WorkerRpcException("invalid_arguments", "A plugin invocation requires the run context assigned by the main program.");
        }

        return new PluginToolContext(
            context.RunId,
            string.IsNullOrWhiteSpace(context.SessionId) ? context.RunId : context.SessionId,
            context.WorkingDirectory ?? string.Empty,
            new ChannelHostFacade(channel, context.RunId));
    }

    private async Task<T?> InvokeAsync<T>(
        MethodInfo method,
        object argument,
        PluginToolContext context,
        string subject,
        CancellationToken timeoutToken,
        CancellationToken hostToken)
        where T : class
    {
        object? raw;
        try
        {
            raw = method.Invoke(method.IsStatic ? null : instance, [argument, context, timeoutToken]);
        }
        catch (TargetInvocationException ex)
        {
            var inner = ex.InnerException ?? ex;
            ForgeLog.Warn("worker.plugin", $"plugin callback '{subject}' threw", inner);
            throw new PluginInvocationException($"The plugin threw {inner.GetType().Name}: {inner.Message}");
        }
        catch (Exception ex) when (ex is ArgumentException or TargetParameterCountException or MethodAccessException)
        {
            ForgeLog.Report("worker.plugin", ex);
            throw new PluginInvocationException($"The plugin entry point '{method.Name}' could not be invoked: {ex.Message}");
        }

        if (raw is not Task<T> task)
        {
            throw new PluginInvocationException($"The plugin entry point '{method.Name}' did not return Task<{typeof(T).Name}>.");
        }

        try
        {
            return await task.WaitAsync(timeoutToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (hostToken.IsCancellationRequested)
        {
            var stopped = await StopsWithinAsync(task, CancellationGrace).ConfigureAwait(false);
            Observe(task);
            if (!stopped)
            {
                throw new WorkerRpcException(
                    "cancellation_unresolved",
                    $"The plugin callback '{subject}' did not stop within {CancellationGrace.TotalSeconds:0} s of cancellation.");
            }

            throw new OperationCanceledException($"The plugin callback '{subject}' was cancelled.", hostToken);
        }
        catch (OperationCanceledException) when (timeoutToken.IsCancellationRequested)
        {
            Observe(task);
            throw new PluginTimeoutException();
        }
        catch (Exception ex)
        {
            ForgeLog.Warn("worker.plugin", $"plugin callback '{subject}' failed", ex);
            throw new PluginInvocationException($"The plugin threw {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task<bool> StopsWithinAsync(Task task, TimeSpan grace)
    {
        if (task.IsCompleted)
        {
            return true;
        }

        try
        {
            await task.WaitAsync(grace, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static void Observe(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static WorkerPayload ErrorTool(string message) => WorkerPayload.From(
        new ExecutePluginToolResponse { Content = message, IsError = true },
        WorkerJsonContext.Default.ExecutePluginToolResponse);

    private static WorkerPayload ErrorCommand(string message) => WorkerPayload.From(
        new ExecutePluginCommandResponse { Output = message, IsError = true },
        WorkerJsonContext.Default.ExecutePluginCommandResponse);

    private sealed record ToolEntry(MethodInfo Method, Type ArgumentType);

    private sealed record CommandEntry(MethodInfo Method);

    private sealed class PluginInvocationException(string message) : Exception(message);

    /// <summary>The call exceeded its deadline and its abandoned task may still hold worker state; the process must be discarded.</summary>
    private sealed class PluginTimeoutException : Exception;
}
