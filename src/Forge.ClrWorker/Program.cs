using System.Globalization;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Worker.Contracts;

namespace Forge.ClrWorker;

internal sealed record WorkerStartupOptions
{
    public const string Usage =
        "usage: forge-clrworker --mode script|plugin|compile --pipe <name> [--data <dir>]";

    public required string Mode { get; init; }

    public required string PipeName { get; init; }

    public string? DataDirectory { get; init; }

    public static bool TryParse(IReadOnlyList<string> args, out WorkerStartupOptions options, out string error)
    {
        ArgumentNullException.ThrowIfNull(args);
        options = null!;
        error = string.Empty;
        string? mode = null;
        string? pipe = null;
        string? data = null;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (TryValue(argument, "--mode", args, ref index, out var modeValue, out error))
            {
                if (error.Length > 0)
                {
                    return false;
                }

                mode = modeValue;
                continue;
            }

            if (TryValue(argument, "--pipe", args, ref index, out var pipeValue, out error))
            {
                if (error.Length > 0)
                {
                    return false;
                }

                pipe = pipeValue;
                continue;
            }

            if (TryValue(argument, "--data", args, ref index, out var dataValue, out error))
            {
                if (error.Length > 0)
                {
                    return false;
                }

                data = dataValue;
                continue;
            }

            error = $"Unrecognized argument '{argument}'. {Usage}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(pipe))
        {
            error = $"'--pipe <name>' is required. {Usage}";
            return false;
        }

        if (mode is not (WorkerProtocol.ModeScript or WorkerProtocol.ModePlugin or WorkerProtocol.ModeCompile))
        {
            error = mode is null
                ? $"'--mode script|plugin|compile' is required. {Usage}"
                : $"Unsupported mode '{mode}'. {Usage}";
            return false;
        }

        try
        {
            options = new WorkerStartupOptions
            {
                Mode = mode!,
                PipeName = WorkerProtocol.ValidatePipeName(pipe!),
                DataDirectory = string.IsNullOrWhiteSpace(data) ? null : Path.GetFullPath(data),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = ex.Message;
            return false;
        }

        return true;
    }

    private static bool TryValue(
        string argument,
        string name,
        IReadOnlyList<string> args,
        ref int index,
        out string value,
        out string error)
    {
        value = string.Empty;
        error = string.Empty;
        if (string.Equals(argument, name, StringComparison.Ordinal))
        {
            if (index + 1 >= args.Count)
            {
                error = $"'{name}' requires a value. {Usage}";
                return true;
            }

            value = args[++index];
            return true;
        }

        if (argument.StartsWith(name + "=", StringComparison.Ordinal))
        {
            value = argument[(name.Length + 1)..];
            return true;
        }

        return false;
    }
}

public static class Program
{
    private const int FatalError = 1;
    private const int UsageError = 2;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    public static async Task<int> Main(string[] args)
    {
        if (!WorkerStartupOptions.TryParse(args, out var options, out var error))
        {
            await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
            return UsageError;
        }

        using var logging = ForgeLogStart.StartDeferred("worker", HostDataDirectory.Resolve(options.DataDirectory));
        ForgeLogStart.CaptureCrashes(logging);

        try
        {
            return await RunWorkerAsync(options).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ForgeLog.Critical("worker.run", "the worker stopped on an unhandled exception", ex);
            await Console.Error.WriteLineAsync(
                string.Create(CultureInfo.InvariantCulture, $"forge-clrworker: {ex.GetType().Name}: {ex.Message}"))
                .ConfigureAwait(false);
            return FatalError;
        }
    }

    private static async Task<int> RunWorkerAsync(WorkerStartupOptions options)
    {
        var stream = new NamedPipeClientStream(
            ".",
            options.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);
        using (var connect = new CancellationTokenSource(ConnectTimeout))
        {
            try
            {
                await stream.ConnectAsync(connect.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                ForgeLog.Error("worker.connect", $"pipe '{options.PipeName}' did not accept the connection within {ConnectTimeout.TotalSeconds:0} s", ex);
                await stream.DisposeAsync().ConfigureAwait(false);
                return FatalError;
            }
        }

        await using var channel = new WorkerChannel(stream, ownsStream: true, new WorkerChannelOptions
        {
            Name = options.PipeName,
        });
        channel.SetErrorSink(ex => ForgeLog.Error("worker.channel", "worker channel failure", ex));
        using var session = CreateSession(options.Mode, channel);
        channel.SetRequestHandler(session.HandleRequestAsync);
        await channel.StartAsync().ConfigureAwait(false);

        var hello = new WorkerHelloRequest
        {
            ProtocolVersion = WorkerProtocol.Version,
            ContractHash = WorkerProtocol.ContractHash,
            Mode = options.Mode,
            ProcessId = Environment.ProcessId,
            RuntimeVersion = Environment.Version.ToString(),
        };
        WorkerHelloResponse response;
        try
        {
            response = await channel.RequestAsync<WorkerHelloRequest, WorkerHelloResponse>(
                WorkerProtocol.OperationHello,
                hello,
                WorkerJsonContext.Default.WorkerHelloRequest,
                WorkerJsonContext.Default.WorkerHelloResponse).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WorkerProtocolException or WorkerRpcException)
        {
            ForgeLog.Error("worker.hello", "the control plane rejected the worker handshake", ex);
            return FatalError;
        }

        if (!response.Accepted)
        {
            ForgeLog.Error("worker.hello", $"the control plane refused the worker: {response.Reason ?? "no reason given"}");
            return FatalError;
        }

        session.StartIdleWarmUp();

        var cause = await channel.Completion.ConfigureAwait(false);
        if (cause is not null)
        {
            ForgeLog.Error("worker.channel", "the worker channel ended with a failure", cause);
            return FatalError;
        }

        return 0;
    }

    private static IWorkerSession CreateSession(string mode, WorkerChannel channel) => mode switch
    {
        WorkerProtocol.ModeScript => CreateScriptSession(channel),
        WorkerProtocol.ModePlugin => CreatePluginSession(channel),
        WorkerProtocol.ModeCompile => CreateCompileSession(),
        _ => throw new WorkerProtocolException($"Unsupported worker mode '{mode}'."),
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IWorkerSession CreateScriptSession(WorkerChannel channel) => new ScriptWorkerSession(channel);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IWorkerSession CreatePluginSession(WorkerChannel channel) => new PluginWorkerSession(channel);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IWorkerSession CreateCompileSession() => new CompileWorkerSession();
}
