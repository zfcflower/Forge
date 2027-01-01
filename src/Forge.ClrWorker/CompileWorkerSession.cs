using Forge.Abstractions;
using Forge.Logging;
using Forge.Scripting;
using Forge.Worker.Contracts;

namespace Forge.ClrWorker;

/// <summary>
/// The compile-mode request surface: plugin compilation and script compilation share one long-lived worker process so
/// Roslyn stays warm and the bounded script compilation cache survives across run_code invocations. It never executes
/// plugin or script code and never loads a compiled image.
/// </summary>
internal sealed class CompileWorkerSession : IWorkerSession
{
    private readonly ScriptCodeCompiler scriptCompiler = new();
    private int requestSeen;

    public async Task<WorkerPayload> HandleRequestAsync(string type, WorkerPayload payload, CancellationToken ct)
    {
        Volatile.Write(ref requestSeen, 1);
        switch (type)
        {
            case WorkerProtocol.OperationCompilePlugin:
            {
                var request = Read<CompilePluginRequest>(payload, WorkerJsonContext.Default.CompilePluginRequest);
                var response = DeclarativePluginCompiler.Compile(request, ct);
                return WorkerPayload.From(response, WorkerJsonContext.Default.CompilePluginResponse);
            }

            case WorkerProtocol.OperationCompileScript:
            {
                var request = Read<CompileScriptRequest>(payload, WorkerJsonContext.Default.CompileScriptRequest);
                return await CompileScriptAsync(request, ct).ConfigureAwait(false);
            }

            default:
                throw new WorkerRpcException(
                    "unsupported_operation",
                    $"The compile worker does not serve '{type}'; it only compiles declared plugins and scripts.");
        }
    }

    private async Task<WorkerPayload> CompileScriptAsync(CompileScriptRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            throw new WorkerRpcException("invalid_arguments", "script.compile requires a non-empty script.");
        }

        if (request.Options is null)
        {
            throw new WorkerRpcException("invalid_arguments", "script.compile requires its execution options.");
        }

        var options = request.Options;
        var scriptBytes = OutputText.ByteCount(request.Code);
        if (scriptBytes > options.MaxScriptBytes)
        {
            return CompileFailure($"The script is {scriptBytes} bytes; the limit is {options.MaxScriptBytes}.");
        }

        // The host already keeps the bounded compiled-image LRU (HostCompileCache); letting the worker also retain every
        // compiled PE bytes array would double the cache for no benefit.
        var sdkOptions = ScriptProtocol.ToOptions(options) with { CompilationCacheCapacity = 0 };
        try
        {
            ScriptHarness.Validate(new ScriptRunSettings([], sdkOptions, 1));
        }
        catch (ArgumentException exception)
        {
            throw new WorkerRpcException("invalid_arguments", exception.Message);
        }

        try
        {
            var compiled = await scriptCompiler.CompileAsync(request.Code, sdkOptions, ct).ConfigureAwait(false);
            if (!compiled.Ok)
            {
                return CompileFailure(compiled.Error ?? "The script did not compile.");
            }

            if (compiled.Image is not { Length: > 0 } image || compiled.Descriptor is not { } descriptor)
            {
                return CompileFailure("The script compiler returned no executable image.");
            }

            return WorkerPayload.From(
                new CompileScriptResponse
                {
                    Ok = true,
                    Image = image,
                    Descriptor = ScriptProtocol.ToDto(descriptor),
                },
                WorkerJsonContext.Default.CompileScriptResponse);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Report("worker.script.compile", exception);
            return CompileFailure($"The script compiler failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static WorkerPayload CompileFailure(string error) => WorkerPayload.From(
        new CompileScriptResponse { Ok = false, Error = error },
        WorkerJsonContext.Default.CompileScriptResponse);

    private static T Read<T>(WorkerPayload payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        try
        {
            return payload.Deserialize(info);
        }
        catch (WorkerProtocolException exception)
        {
            throw new WorkerRpcException("invalid_arguments", exception.Message);
        }
    }

    public void StartIdleWarmUp()
    {
        if (Volatile.Read(ref requestSeen) != 0)
        {
            return;
        }

        _ = WarmUpIfIdleAsync();
    }

    private async Task WarmUpIfIdleAsync()
    {
        await Task.Delay(100).ConfigureAwait(false);
        if (Volatile.Read(ref requestSeen) != 0)
        {
            return;
        }

        await scriptCompiler.WarmUpAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
    }
}
