using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;
using Forge.Logging;
using Forge.Worker.Contracts;

namespace Forge.WorkerHost;

public sealed record WorkerHostOptions
{
    public required string PipeName { get; init; }

    public required string Mode { get; init; }

    public required string ExecutablePath { get; init; }

    /// <summary>State directory passed as <c>--data</c>; the worker writes its log there.</summary>
    public string? DataDirectory { get; init; }

    /// <summary>Optional GC heap hard limit for script workers; injected as <c>DOTNET_GCHeapHardLimit</c> at start.</summary>
    public long? ScriptGcHeapHardLimitBytes { get; init; }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan ExitTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Extra environment entries applied after the allowlist (for example explicitly granted plugin variables).</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } =
        new Dictionary<string, string>(0, StringComparer.Ordinal);

    public static string DefaultWorkerFileName =>
        OperatingSystem.IsWindows() ? "Forge.ClrWorker.exe" : "Forge.ClrWorker";

    /// <summary>
    /// Locates the worker executable: explicit <c>FORGE_CLR_WORKER_PATH</c> override first (development and tests), then the
    /// bundled <c>worker/</c> directory beside the application, then the sibling build output used during development
    /// (including the <c>artifacts/run/</c> output written under <c>FORGE_RUN=1</c>).
    /// </summary>
    public static string? Locate(string? applicationDirectory = null)
    {
        var configured = System.Environment.GetEnvironmentVariable("FORGE_CLR_WORKER_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var full = Path.GetFullPath(configured.Trim());
            return File.Exists(full) ? full : null;
        }

        var root = applicationDirectory ?? AppContext.BaseDirectory;
        var isolatedRun = root.Replace('\\', '/').Contains("/artifacts/run/", StringComparison.OrdinalIgnoreCase);
        var direct = Path.Combine(root, DefaultWorkerFileName);
        if (File.Exists(direct))
        {
            return direct;
        }

        var bundled = Path.Combine(root, "worker", DefaultWorkerFileName);
        if (File.Exists(bundled))
        {
            return bundled;
        }

        var current = new DirectoryInfo(root);
        for (var depth = 0; current is not null && depth < 8; depth++, current = current.Parent)
        {
            foreach (var configuration in new[] { "Debug", "Release" })
            {
                if (isolatedRun)
                {
                    var isolated = Path.Combine(
                        current.FullName,
                        "artifacts",
                        "run",
                        "Forge.ClrWorker",
                        "bin",
                        configuration,
                        "net11.0",
                        DefaultWorkerFileName);
                    if (File.Exists(isolated))
                    {
                        return isolated;
                    }
                }

                var candidate = Path.Combine(
                    current.FullName,
                    "src",
                    "Forge.ClrWorker",
                    "bin",
                    configuration,
                    "net11.0",
                    DefaultWorkerFileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    public static string NewPipeName() => "forge-work-" + Guid.NewGuid().ToString("N")[..16];
}

/// <summary>
/// One running <c>Forge.ClrWorker</c> process and its framed channel. The host owns the pipe server; the worker connects
/// as a client and starts every session with a contract handshake. Disposal closes the channel first so a clean worker
/// can exit on EOF, then kills the whole process tree through the OS containment if it does not exit within
/// <see cref="WorkerHostOptions.ExitTimeout"/>.
/// </summary>
public sealed class WorkerHandle : IAsyncDisposable
{
    private readonly ContainedProcess process;
    private readonly WorkerChannel channel;
    private readonly WorkerHostOptions options;
    private readonly TaskCompletionSource<WorkerHelloRequest> hello = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int disposed;

    private WorkerHandle(ContainedProcess process, WorkerChannel channel, WorkerHostOptions options)
    {
        this.process = process;
        this.channel = channel;
        this.options = options;
    }

    public WorkerChannel Channel => channel;

    public int ProcessId => process.Id;

    public string Mode => options.Mode;

    /// <summary>Completes with the worker's hello request once the handshake succeeds.</summary>
    public Task<WorkerHelloRequest> Hello => hello.Task;

    public bool HasExited => process.HasExited;

    public Task<Exception?> ChannelCompletion => channel.Completion;

    /// <summary>Waits for the worker process to exit; callers own cancellation/timeout.</summary>
    public Task WaitForExitAsync(CancellationToken ct = default) => process.WaitForExitAsync(ct);

    public static async Task<WorkerHandle> StartAsync(
        WorkerHostOptions options,
        Func<string, WorkerPayload, CancellationToken, Task<WorkerPayload>> handler,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handler);
        if (!File.Exists(options.ExecutablePath))
        {
            throw new WorkerHostException($"The worker executable '{options.ExecutablePath}' does not exist.");
        }

        var pipeName = WorkerProtocol.ValidatePipeName(options.PipeName);
        var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        ContainedProcess? process = null;
        WorkerChannel? channel = null;
        try
        {
            process = ContainedProcess.Start(options, BuildEnvironment(options));
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(options.ConnectTimeout);
            try
            {
                await server.WaitForConnectionAsync(connectTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new WorkerHostException(
                    $"The worker '{options.Mode}' did not connect within {options.ConnectTimeout.TotalSeconds:0.#} s.",
                    ex);
            }

            channel = new WorkerChannel(server, ownsStream: true, new WorkerChannelOptions { Name = pipeName });
            var handle = new WorkerHandle(process, channel, options);
            channel.SetErrorSink(ex => ForgeLog.Report("worker.host.channel", ex));
            channel.SetRequestHandler((type, payload, token) =>
            {
                if (string.Equals(type, WorkerProtocol.OperationHello, StringComparison.Ordinal))
                {
                    var request = payload.Deserialize(WorkerJsonContext.Default.WorkerHelloRequest);
                    if (!string.Equals(request.ProtocolVersion, WorkerProtocol.Version, StringComparison.Ordinal) ||
                        !string.Equals(request.ContractHash, WorkerProtocol.ContractHash, StringComparison.Ordinal))
                    {
                        throw new WorkerRpcException(
                            "contract_mismatch",
                            "The worker contract does not match this host; rebuild the worker with the same contracts.");
                    }

                    if (!string.Equals(request.Mode, options.Mode, StringComparison.Ordinal))
                    {
                        throw new WorkerRpcException(
                            "mode_mismatch",
                            $"The worker started in mode '{request.Mode}', expected '{options.Mode}'.");
                    }

                    handle.hello.TrySetResult(request);
                    return Task.FromResult(WorkerPayload.From(
                        new WorkerHelloResponse { Accepted = true },
                        WorkerJsonContext.Default.WorkerHelloResponse));
                }

                return handler(type, payload, token);
            });
            await channel.StartAsync(ct).ConfigureAwait(false);
            try
            {
                await handle.hello.Task.WaitAsync(options.ConnectTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                throw new WorkerHostException(
                    $"The worker '{options.Mode}' did not complete its handshake within {options.ConnectTimeout.TotalSeconds:0.#} s.",
                    ex);
            }

            return handle;
        }
        catch
        {
            if (channel is not null)
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }

            if (process is not null)
            {
                KillTree(process, options.ExitTimeout);
                process.Dispose();
            }

            throw;
        }
    }

    private static Dictionary<string, string> BuildEnvironment(WorkerHostOptions options)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var environment = new Dictionary<string, string>(comparer);
        foreach (var name in WorkerEnvironment.RequiredNames)
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
            {
                environment[name] = value;
            }
        }

        environment["DOTNET_EnableDiagnostics"] = "0";
        if (string.Equals(options.Mode, WorkerProtocol.ModeScript, StringComparison.Ordinal))
        {
            // Single-use script workers run one script and exit; disabling Dynamic PGO avoids Tier-0 instrumentation overhead.
            environment["DOTNET_TieredPGO"] = "0";
            if (options.ScriptGcHeapHardLimitBytes is { } limit and > 0)
            {
                environment["DOTNET_GCHeapHardLimit"] = "0x" + limit.ToString("X", CultureInfo.InvariantCulture);
            }
        }

        foreach (var pair in options.Environment)
        {
            if (!string.IsNullOrEmpty(pair.Key))
            {
                environment[pair.Key] = pair.Value;
            }
        }

        return environment;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        await channel.DisposeAsync().ConfigureAwait(false);
        if (!process.HasExited)
        {
            using var exit = new CancellationTokenSource(options.ExitTimeout);
            try
            {
                await process.WaitForExitAsync(exit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                KillTree(process, options.ExitTimeout);
            }
        }

        process.Dispose();
    }

    private static void KillTree(ContainedProcess process, TimeSpan timeout)
    {
        if (process.HasExited)
        {
            return;
        }

        if (!process.KillTree(out var problem))
        {
            ForgeLog.Warn("worker.host.kill", $"the worker process tree could not be killed cleanly: {problem}");
        }

        try
        {
            process.WaitForExitAsync(CancellationToken.None)
                .WaitAsync(timeout)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            ForgeLog.Warn("worker.host.kill", $"the worker process did not exit within {timeout.TotalSeconds:0.#} s after termination was requested.");
        }
    }
}

/// <summary>Environment variables kept for every worker; secrets and unrelated host variables are never inherited.</summary>
internal static class WorkerEnvironment
{
    public static readonly string[] RequiredNames =
    [
        "PATH",
        "HOME",
        "TMPDIR",
        "TMP",
        "TEMP",
        "USERPROFILE",
        "SystemRoot",
        "WINDIR",
        "COMSPEC",
        "PATHEXT",
        "LANG",
        "LC_ALL",
        "TZ",
        "DOTNET_ROOT",
        "DOTNET_ROOT(x86)",
    ];
}

public sealed class WorkerHostException(string message, Exception? inner = null) : Exception(message, inner);
