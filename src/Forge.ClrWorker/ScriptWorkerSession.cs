using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Forge.Logging;
using Forge.Plugin.Sdk;
using Forge.Scripting;
using Forge.Scripting.Tools;
using Forge.ScriptRuntime;
using Forge.Worker.Contracts;

namespace Forge.ClrWorker;

/// <summary>
/// The script-mode request surface. One worker process serves exactly one precompiled script: it validates and loads the
/// image in memory, runs it under the supplied limits and relays every inner tool call to the control plane as a
/// <c>host.tool_call</c> request. The worker never compiles, resolves a tool or evaluates an approval itself.
/// </summary>
internal sealed class ScriptWorkerSession : IWorkerSession
{
    private const int MaxScriptTimeoutMilliseconds = 1_200_000;

    private readonly WorkerChannel channel;
    private int executed;

    public ScriptWorkerSession(WorkerChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        this.channel = channel;
    }

    public void Dispose()
    {
    }

    /// <summary>
    /// Pre-JITs the script worker's JSON codecs, artifact validator and <see cref="ScriptHarness"/> while a blank
    /// pre-warmed worker waits in the supervisor's ready pool. Exits immediately between steps if the real script
    /// arrives first, and never touches user code or host tools.
    /// </summary>
    public void StartIdleWarmUp()
    {
        if (Volatile.Read(ref executed) != 0)
        {
            return;
        }

        _ = Task.Run(WarmUpCoreAsync);
    }

    private async Task WarmUpCoreAsync()
    {
        try
        {
            await Task.Delay(15).ConfigureAwait(false);
            if (Volatile.Read(ref executed) != 0)
            {
                return;
            }

            var req = new ExecuteScriptRequest
            {
                Image = [0],
                Descriptor = new ScriptDescriptor(),
                Context = new WorkerCallContext { RunId = "warmup" },
                Tools = [new WorkerToolDeclaration { Name = "warmup", SideEffect = 0 }],
                Options = new WorkerExecutionOptions(),
            };
            var encodedReq = WorkerPayload.From(req, WorkerJsonContext.Default.ExecuteScriptRequest);
            try
            {
                _ = encodedReq.Deserialize(WorkerJsonContext.Default.ExecuteScriptRequest);
            }
            finally
            {
                encodedReq.Release();
            }

            if (Volatile.Read(ref executed) != 0)
            {
                return;
            }

            var encodedResp = WorkerPayload.From(new ExecuteScriptResponse(), WorkerJsonContext.Default.ExecuteScriptResponse);
            encodedResp.Release();

            var encodedToolCall = WorkerPayload.CreateToolCall("warmup", "warmup", ReadOnlyMemory<byte>.Empty);
            encodedToolCall.Release();

            var encodedToolResp = WorkerPayload.From(new ToolCallResponse(), WorkerJsonContext.Default.ToolCallResponse);
            try
            {
                _ = encodedToolResp.Deserialize(WorkerJsonContext.Default.ToolCallResponse);
            }
            finally
            {
                encodedToolResp.Release();
            }

            _ = ScriptArtifact.Sha256(ReadOnlySpan<byte>.Empty);

            var alc = new System.Runtime.Loader.AssemblyLoadContext("forge-clrworker-warmup", isCollectible: true);
            alc.Unload();

            if (Volatile.Read(ref executed) != 0)
            {
                return;
            }

            var settings = new ScriptRunSettings(
                [
                    new ToolDeclaration("warmup", string.Empty, "{}", ToolSideEffect.ReadOnly),
                    new ToolDeclaration("read", string.Empty, "{}", ToolSideEffect.ReadOnly),
                ],
                new CodeExecutionOptions(),
                TimeoutMilliseconds: 1000);
            _ = await ScriptHarness.RunAsync(
                static async (globals, ct) =>
                {
                    var result = await globals.Tools.CallExternalAsync("warmup", new { n = 0 }, ct).ConfigureAwait(false);
                    _ = await globals.Tools.CallAsync(new ReadRequest("a"), ct).ConfigureAwait(false);
                    return result;
                },
                NoopWarmUpHost.Instance,
                settings,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Warmup is strictly best-effort and must never affect a real script run.
        }
    }

    private sealed class NoopWarmUpHost : IScriptHostFacade
    {
        public static readonly NoopWarmUpHost Instance = new();

        public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct) =>
            Task.FromResult(new HostToolResult("ok"));

        public ValueTask<HostToolResult> CallToolUtf8Async(
            string name,
            ReadOnlyMemory<byte> argumentsUtf8,
            CancellationToken ct) =>
            ValueTask.FromResult(new HostToolResult("ok"));
    }

    public async Task<WorkerPayload> HandleRequestAsync(string type, WorkerPayload payload, CancellationToken ct)
    {
        if (string.Equals(type, WorkerProtocol.OperationExecuteScript, StringComparison.Ordinal))
        {
            ExecuteScriptRequest request;
            try
            {
                request = payload.Deserialize(WorkerJsonContext.Default.ExecuteScriptRequest);
            }
            catch (WorkerProtocolException ex)
            {
                throw new WorkerRpcException("invalid_arguments", ex.Message);
            }

            var result = await ExecuteAsync(request, ct).ConfigureAwait(false);
            return WorkerPayload.From(result, WorkerJsonContext.Default.ExecuteScriptResponse);
        }

        throw new WorkerRpcException(
            "unsupported_operation",
            $"The script worker does not serve '{type}'; it only compiles and runs one script.");
    }

    private async Task<ExecuteScriptResponse> ExecuteAsync(ExecuteScriptRequest request, CancellationToken ct)
    {
        if (request.Image is not { Length: > 0 } image || request.Descriptor is null)
        {
            throw new WorkerRpcException("invalid_arguments", "script.execute requires a compiled image and descriptor.");
        }

        if (request.Context is null || string.IsNullOrWhiteSpace(request.Context.RunId))
        {
            throw new WorkerRpcException("invalid_arguments", "script.execute requires the run context assigned by the main program.");
        }

        if (request.Options is null)
        {
            throw new WorkerRpcException("invalid_arguments", "script.execute requires its execution options.");
        }

        if (request.TimeoutMilliseconds <= 0)
        {
            throw new WorkerRpcException("invalid_arguments", "script.execute requires a positive timeout.");
        }

        if (Interlocked.Exchange(ref executed, 1) != 0)
        {
            throw new WorkerRpcException(
                "already_ran",
                "This script worker has already run its script; a single-use worker never runs a second one.");
        }

        var options = request.Options;
        var sdkOptions = ScriptProtocol.ToOptions(options);
        var tools = MapTools(request.Tools);
        var timeout = Math.Clamp(request.TimeoutMilliseconds, 1, MaxScriptTimeoutMilliseconds);

        try
        {
            var descriptor = ScriptProtocol.ToDescriptor(request.Descriptor);
            ScriptArtifact.EnsureImageWithinBounds(image.Length);
            ScriptArtifact.Validate(descriptor, image);
            var entry = LoadEntryPoint(image, descriptor);
            var host = new ChannelHostFacade(channel, request.Context.RunId);
            var result = await ScriptHarness
                .RunAsync(entry, host, new ScriptRunSettings(tools, sdkOptions, timeout), ct)
                .ConfigureAwait(false);
            return new ExecuteScriptResponse
            {
                Content = result.Content ?? string.Empty,
                IsError = result.IsError,
                RequiresTermination = result.RequiresTermination,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (WorkerRpcException)
        {
            throw;
        }
        catch (ScriptArtifactException ex)
        {
            return Error($"{ex.GetType().Name}: {ex.Message}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ForgeLog.Report("worker.script", ex);
            return new ExecuteScriptResponse
            {
                Content = $"The script failed: {ex.GetType().Name}: {ex.Message}",
                IsError = true,
                RequiresTermination = true,
            };
        }
    }

    private static List<ToolDeclaration> MapTools(IReadOnlyList<WorkerToolDeclaration>? declarations)
    {
        if (declarations is null)
        {
            return [];
        }

        var tools = new List<ToolDeclaration>(declarations.Count);
        foreach (var declaration in declarations)
        {
            if (declaration is null)
            {
                throw new WorkerRpcException("invalid_arguments", "script.execute carried a null tool declaration.");
            }

            if (string.IsNullOrWhiteSpace(declaration.Name))
            {
                throw new WorkerRpcException("invalid_arguments", "script.execute carried a tool declaration with a blank name.");
            }

            var sideEffect = declaration.SideEffect switch
            {
                0 => ToolSideEffect.ReadOnly,
                1 => ToolSideEffect.Write,
                2 => ToolSideEffect.Execute,
                _ => throw new WorkerRpcException(
                    "invalid_arguments",
                    $"Tool '{declaration.Name}' declared an unknown side effect {declaration.SideEffect}."),
            };
            tools.Add(new ToolDeclaration(
                declaration.Name,
                declaration.Description ?? string.Empty,
                string.IsNullOrWhiteSpace(declaration.InputSchemaJson) ? "{}" : declaration.InputSchemaJson,
                sideEffect));
        }

        return tools;
    }

    private static ScriptEntryPoint LoadEntryPoint(ReadOnlyMemory<byte> image, ScriptArtifactDescriptor descriptor)
    {
        var context = new System.Runtime.Loader.AssemblyLoadContext("forge-clrworker-script", isCollectible: false);
        var assembly = context.LoadFromStream(AsStream(image));
        var type = assembly.GetType(descriptor.EntryPointType, throwOnError: false)
            ?? throw new ScriptArtifactException(
                $"The script image does not contain the entry point type '{descriptor.EntryPointType}'.");
        var method = type.GetMethod(
            descriptor.EntryPointMethod,
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            ?? throw new ScriptArtifactException(
                $"The script image does not contain the entry point '{descriptor.EntryPointType}.{descriptor.EntryPointMethod}'.");
        return method.CreateDelegate<ScriptEntryPoint>();
    }

    private static MemoryStream AsStream(ReadOnlyMemory<byte> image) =>
        MemoryMarshal.TryGetArray(image, out var segment) && segment.Array is { } array
            ? new MemoryStream(array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(image.ToArray(), writable: false);

    private static ExecuteScriptResponse Error(string content) => new() { Content = content, IsError = true };
}

/// <summary>
/// Relays script tool calls to the control plane. The run identity is the one the host assigned in the execute
/// request; the worker never supplies a session, directory or depth of its own.
/// </summary>
internal sealed class ChannelHostFacade(WorkerChannel channel, string runId) : IScriptHostFacade
{
    public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct) =>
        CallCoreAsync(name, WorkerPayload.CreateToolCall(runId, name, arguments), ct);

    public ValueTask<HostToolResult> CallToolUtf8Async(
        string name,
        ReadOnlyMemory<byte> argumentsUtf8,
        CancellationToken ct)
    {
        WorkerPayload payload;
        try
        {
            payload = WorkerPayload.CreateToolCall(runId, name, argumentsUtf8);
        }
        catch (ArgumentException exception)
        {
            return ValueTask.FromResult(new HostToolResult(
                $"the arguments for '{name}' are not valid JSON: {exception.Message}",
                IsError: true));
        }

        return new ValueTask<HostToolResult>(CallCoreAsync(name, payload, ct));
    }

    private async Task<HostToolResult> CallCoreAsync(string name, WorkerPayload payload, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        try
        {
            var response = await channel.RequestPayloadAsync<ToolCallResponse>(
                WorkerProtocol.OperationHostToolCall,
                payload,
                WorkerJsonContext.Default.ToolCallResponse,
                ct).ConfigureAwait(false);
            return new HostToolResult(response.Content ?? string.Empty, response.IsError, response.Index);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (WorkerRpcException ex)
        {
            return new HostToolResult(
                string.Create(CultureInfo.InvariantCulture, $"{ex.Code}: {ex.Message}"),
                IsError: true);
        }
        catch (Exception ex) when (ex is WorkerProtocolException or IOException)
        {
            return new HostToolResult($"the host did not answer '{name}': {ex.Message}", IsError: true);
        }
    }
}
