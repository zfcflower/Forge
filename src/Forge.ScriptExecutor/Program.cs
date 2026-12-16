using System.Globalization;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.Ipc;
using Forge.Ipc.Protocol;
using Forge.Scripting;
using Forge.ScriptRuntime;
using Sdk = Forge.Plugin.Sdk;

namespace Forge.ScriptExecutor;

/// <summary>Command line of one single-use script executor: <c>--pipe &lt;name&gt;</c>, the Extension Host's executor
/// pipe. It accepts nothing else, so a stray argument can never widen what a spawned executor does.</summary>
internal sealed record ExecutorOptions
{
    public const string Usage = "usage: forge-script-executor --pipe <name> [--data <dir>]";

    public string PipeName { get; init; } = "";

    /// <summary>The host state directory, which is where this process writes its log file. The host always passes it.</summary>
    public string? DataDirectory { get; init; }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public static bool TryParse(IReadOnlyList<string> args, out ExecutorOptions options, out string error)
    {
        ArgumentNullException.ThrowIfNull(args);
        options = new ExecutorOptions();
        error = "";
        var pipeName = "";
        string? dataDirectory = null;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (string.Equals(argument, "--pipe", StringComparison.Ordinal))
            {
                if (index + 1 >= args.Count)
                {
                    error = "'--pipe' requires a pipe name.";
                    return false;
                }

                pipeName = args[++index];
                continue;
            }

            if (argument.StartsWith("--pipe=", StringComparison.Ordinal))
            {
                pipeName = argument["--pipe=".Length..];
                continue;
            }

            if (string.Equals(argument, "--data", StringComparison.Ordinal) && index + 1 < args.Count)
            {
                dataDirectory = args[++index];
                continue;
            }

            if (argument.StartsWith("--data=", StringComparison.Ordinal))
            {
                dataDirectory = argument["--data=".Length..];
                continue;
            }

            error = string.Create(CultureInfo.InvariantCulture, $"Unrecognized argument '{argument}'. {Usage}");
            return false;
        }

        if (string.IsNullOrWhiteSpace(pipeName))
        {
            error = $"'--pipe <name>' is required. {Usage}";
            return false;
        }

        try
        {
            options = new ExecutorOptions { PipeName = IpcPipe.ValidatePipeName(pipeName), DataDirectory = dataDirectory };
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }

        return true;
    }
}

/// <summary>
/// Entry point of the single-use JIT executor. It is spawned per <c>run_code</c> call, serves exactly one image and one
/// run, and is killed with its process tree by the host afterwards - it never starts a plugin, never compiles anything
/// and holds no cache, so nothing it did can be inherited by another call.
/// </summary>
public static class Program
{
    private const int FatalError = 1;
    private const int UsageError = 2;

    public static async Task<int> Main(string[] args)
    {
        if (!ExecutorOptions.TryParse(args, out var options, out var error))
        {
            await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
            return UsageError;
        }

        // One file per executor process would be noise; this is the same shared sink as everywhere else, in the host's
        // directory, so a failing run leaves a line even though the process is thrown away afterwards.
        using var logging = ForgeLogStart.Start("executor", HostDataDirectory.Resolve(options.DataDirectory));
        ForgeLogStart.CaptureCrashes(logging);

        try
        {
            return await new ExecutorServer(options).RunAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(
                $"forge-script-executor: {ex.GetType().Name}: {ex.Message}").ConfigureAwait(false);
            return FatalError;
        }
    }
}

/// <summary>The executor process: it connects to the host's executor pipe, serves <c>executor.load</c>,
/// <c>executor.run</c> and <c>executor.stop</c>, and exits when the host stops it or the pipe closes.</summary>
internal sealed class ExecutorServer(ExecutorOptions options)
{
    public ExecutorOptions Options { get; } = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>Connects, serves until <c>executor.stop</c> or disconnection, and reports the exit code: 0 for a clean
    /// stop, 1 when the connection failed.</summary>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Options.PipeName);

        var transportOptions = new IpcPipeOptions { ConnectTimeout = Options.ConnectTimeout };

        // No default deadline: the run carries its own budget, and the host keeps the hard deadline and the kill.
        await using var transport = new NamedPipeClientTransport(
            IpcPipe.ValidatePipeName(Options.PipeName),
            transportOptions);
        await using var peer = new IpcPeer(transport, new IpcPeerOptions { DefaultTimeout = Timeout.InfiniteTimeSpan });
        var session = new ExecutorSession(peer);
        await peer.StartAsync(ct).ConfigureAwait(false);
        _ = Task.Run(WarmUpRuntimeAsync, CancellationToken.None);
        return await session.ServeAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Primes MessagePack codecs, <see cref="ScriptArtifact"/> hashing/metadata checks, <see cref="JsonSerializer"/>
    /// and <see cref="ScriptHarness"/>/<see cref="ToolsFacade"/> while a pre-warmed blank executor waits idle for
    /// <c>executor.load</c>. Purely in-memory with zero external side effects.
    /// </summary>
    private static async Task WarmUpRuntimeAsync()
    {
        try
        {
            _ = ScriptArtifact.Sha256([]);
            _ = ScriptArtifact.GlobalsMvid;
            _ = ScriptArtifact.RuntimeVersion;

            WarmCodec(new ScriptArtifactLoadRequest(ReadOnlyMemory<byte>.Empty, new ScriptArtifactDescriptor(
                "w", "w", "w", ScriptArtifact.ContractVersion, ScriptArtifact.RuntimeVersion,
                ScriptArtifact.DefaultEntryPointType, ScriptArtifact.DefaultEntryPointMethod,
                ScriptArtifact.GlobalsMvid, "0", 1)));
            WarmCodec(new ScriptRunRequest(
                new Sdk.ExtensionCallContext("w", "w", "w", 0, []),
                1000,
                [new Sdk.ToolDeclaration("w", "w", "{}", Sdk.ToolSideEffect.ReadOnly)],
                new Sdk.CodeExecutionOptions()));
            WarmCodec(new Sdk.CodeExecutionResult("w"));
            WarmCodec(new HostToolCallRequest("w", "w", ReadOnlyMemory<byte>.Empty));
            WarmCodec(new Sdk.ToolResult("w"));
            WarmCodec(IpcEmpty.Instance);

            var element = JsonSerializer.SerializeToElement(new { n = 0 });
            _ = HostToolCalls.ArgumentsUtf8(element);
            var settings = new ScriptRunSettings(
                [
                    new Sdk.ToolDeclaration("w", "w", "{}", Sdk.ToolSideEffect.ReadOnly),
                    new Sdk.ToolDeclaration("read", "read", "{}", Sdk.ToolSideEffect.ReadOnly),
                ],
                new Sdk.CodeExecutionOptions(),
                1000);
            _ = await ScriptHarness.RunAsync(
                static async (globals, ct) =>
                {
                    _ = await globals.Tools.CallAsync(new Forge.Scripting.Tools.ReadRequest("w"), ct).ConfigureAwait(false);
                    return await globals.Tools.CallAsync("w", new { n = 0 }, ct).ConfigureAwait(false);
                },
                new WarmupHostFacade(),
                settings,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Opportunistic JIT warmup only; the actual load/run path runs identically without it.
        }
    }

    private static void WarmCodec<T>(T sample)
    {
        using var frame = FrameCodec.Default.Encode(IpcHeader.Request(1, "w"), sample);
        var message = FrameCodec.Default.Decode(frame.WrittenMemory[4..]);
        _ = message.Read<T>();
    }

    private sealed class WarmupHostFacade : IScriptHostFacade
    {
        public Task<Sdk.HostToolResult> CallToolAsync(string toolName, JsonElement arguments, CancellationToken ct) =>
            Task.FromResult(new Sdk.HostToolResult("ok"));

        public ValueTask<Sdk.HostToolResult> CallToolUtf8Async(string name, ReadOnlyMemory<byte> argumentsUtf8, CancellationToken ct) =>
            ValueTask.FromResult(new Sdk.HostToolResult("ok"));
    }
}
