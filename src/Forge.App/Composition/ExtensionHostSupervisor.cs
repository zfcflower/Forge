using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Notifications;
using Forge.HostClient;
using Forge.Ipc;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace Forge.App.Composition;

/// <summary>
/// Owns the <see cref="ExtensionHostClient"/> lifetime: first start, bounded restart after a crash (the restart policy
/// belongs to the composition root, not to the client), plugin status polling and a deterministic stop. Nothing here
/// touches the UI thread; events are raised on whatever thread produced them.
/// </summary>
internal sealed class ExtensionHostSupervisor : IAsyncDisposable
{
    /// <summary>Consecutive start attempts before the supervisor reports a terminal failure instead of retrying.</summary>
    private const int MaxStartAttempts = 3;

    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(1);

    private readonly ExtensionHostClient client;
    private readonly Lock gate = new();
    /// <summary>The shell's notification entry; a host failure is otherwise only a dot in the title row.</summary>
    private readonly INotifications? notifications;

    private CancellationTokenSource? lifetime;
    private Task? restart;
    private int failures;
    private bool stopping;
    private bool disposed;

    private ExtensionHostSupervisor(ExtensionHostClient client, INotifications? notifications)
    {
        this.client = client;
        this.notifications = notifications;
        client.StatusChanged += OnStatusChanged;
        client.ToolsChanged += OnSurfaceChanged;
        client.ContributionsChanged += OnSurfaceChanged;
        client.PluginProblemReported += OnPluginProblem;
    }

    public HostStatus Status => client.Status;

    /// <summary>
    /// Best-effort request to the host to drop idle pre-warmed script executors under memory pressure. Called from the
    /// UI-thread pressure check; the round trip runs on the thread pool and a host that is not running is simply skipped.
    /// </summary>
    public void RequestMemoryRelief()
    {
        if (client.Status != HostStatus.Running)
        {
            return;
        }

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastMemoryReliefTicks);
        if (now - last < 2_000 || Interlocked.CompareExchange(ref lastMemoryReliefTicks, now, last) != last)
        {
            return;
        }

        _ = RelieveHostMemoryAsync();
    }

    private async Task RelieveHostMemoryAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.RelieveMemoryAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IpcConnectionClosedException
            or IpcTimeoutException or IpcRemoteException or IpcProtocolException or IOException or ObjectDisposedException
            or OperationCanceledException)
        {
            AppLogs.Memory.ZLogWarning($"relieving host memory failed: {exception.Message}");
        }
    }

    private long lastMemoryReliefTicks;

    /// <summary>The underlying client, so the agent runtime can reach the tool surface and <c>run_code</c>.</summary>
    public ExtensionHostClient Client => client;

    public LocText? StatusDetail { get; private set; }

    public int? HostProcessId => client.HostProcessId;

    public int PluginToolCount => client.Tools.Count;

    public int CommandCount => client.Commands.Count;

    /// <summary>Raised after the host reported a status change; the payload is the sentence the status bar shows. The
    /// host client speaks in plain strings, so a detail that the supervisor did not compose itself is literal.</summary>
    public event Action<HostStatus, LocText?>? StatusChanged;

    /// <summary>Raised when the tool or contribution surface changed, so plugin counts must be re-read.</summary>
    public event Action? SurfaceChanged;

    /// <summary>
    /// Creates the supervisor for a resolved JIT layout. The host is started with explicit worker and executor paths so
    /// discovery inside the host cannot pick up an unrelated build.
    /// </summary>
    public static ExtensionHostSupervisor Create(
        JitHostLayout layout,
        AppPaths paths,
        IHostToolCallRouter? toolRouter = null,
        INotifications? notifications = null,
        Func<string>? resolveRuntime = null)
    {
        var hostArguments = new List<string> { "--worker", layout.WorkerPath, "--executor", layout.ExecutorPath };
        hostArguments.AddRange(PluginRootArguments(AppContext.BaseDirectory));

        var connection = new HostConnection
        {
            PipeName = "forge-app-" + Guid.NewGuid().ToString("N")[..20],
            HostExecutablePath = layout.HostPath,
            RuntimePath = "dotnet",
            ResolveRuntimePath = resolveRuntime,
            // The JIT components target net11.0 and are accepted on a higher major too (Prerequisites/RuntimeLocator
            // mirrors this policy when it decides what counts as installed). Environment over runtimeconfig on purpose:
            // a user's global DOTNET_ROLL_FORWARD or DOTNET_gcServer must not override Forge's host/worker policy, and
            // GCConserveMemory keeps Roslyn's Gen2/LOH spikes from staying committed after script compilation finishes.
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DOTNET_ROLL_FORWARD"] = "Major",
                ["DOTNET_gcServer"] = "0",
                ["DOTNET_GCConserveMemory"] = "7",
            },
            HostArguments = hostArguments,
            StartTimeout = TimeSpan.FromSeconds(60),
        };
        var options = new ExtensionHostClientOptions
        {
            PluginsDirectory = paths.PluginsDirectory,
            DataDirectory = paths.HostDataDirectory,
            RequestTimeout = TimeSpan.FromSeconds(120),
            StopRequestTimeout = TimeSpan.FromSeconds(5),
            ProcessExitTimeout = TimeSpan.FromSeconds(10),
        };

        return new ExtensionHostSupervisor(new ExtensionHostClient(connection, toolRouter, options), notifications);
    }

    /// <summary>
    /// The plugin-root switches of one app layout (wave W10a): bundled plugins ship next to the app and are copied into the
    /// plugins directory on first run, while the read-only built-in directory is discovered without ever being written to.
    /// Both are empty for now, so a switch is passed only when its directory exists - the host treats a missing directory
    /// as "none" anyway, and inventing a path would make a typo look like an empty payload. Split out of
    /// <see cref="Create"/> so the rule can be pinned without a host process.
    /// </summary>
    internal static List<string> PluginRootArguments(string appDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDirectory);
        var arguments = new List<string>(4);
        AddIfPresent(arguments, "--bundled", Path.Combine(appDirectory, "plugins-bundled"));
        AddIfPresent(arguments, "--builtin", Path.Combine(appDirectory, "plugins-builtin"));
        return arguments;

        static void AddIfPresent(List<string> target, string name, string directory)
        {
            if (Directory.Exists(directory))
            {
                target.Add(name);
                target.Add(directory);
            }
        }
    }

    /// <summary>Starts the host in the background; returns immediately so the window is up before the pipe is open.</summary>
    public void Start()
    {
        CancellationTokenSource source;
        lock (gate)
        {
            if (disposed || stopping)
            {
                return;
            }

            lifetime?.Dispose();
            source = new CancellationTokenSource();
            lifetime = source;
            restart = Task.Run(() => StartWithRetriesAsync(source.Token));
        }
    }

    /// <summary>
    /// Stops the host and its retries so the runtime it runs on can be replaced or deleted (Windows will not delete a running
    /// image); <see cref="Start"/> brings it back. Starting a host that is still running or starting is refused by the client,
    /// so a restart is always this stop followed by <see cref="Start"/>.
    /// </summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? source;
        Task? pending;
        lock (gate)
        {
            if (disposed || stopping)
            {
                return;
            }

            stopping = true;
            source = lifetime;
            pending = restart;
            lifetime = null;
            restart = null;
        }

        try
        {
            if (source is not null)
            {
                await source.CancelAsync().ConfigureAwait(false);
            }

            if (pending is not null)
            {
                await pending.ConfigureAwait(false);
            }

            await client.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Disposed while stopping: the app is shutting down and the dispose path reaps the process.
        }
        finally
        {
            source?.Dispose();
            lock (gate)
            {
                stopping = false;
            }
        }
    }

    /// <summary>
    /// Reads <c>plugins.status</c>. Null means "unknown", never "no plugins": the client throws instead of faking an
    /// empty registry, and this method preserves that distinction.
    /// </summary>
    public async Task<PluginInventory?> ReadInventoryAsync(CancellationToken ct)
    {
        if (client.Status != HostStatus.Running)
        {
            return null;
        }

        try
        {
            var statuses = await client.GetPluginStatusesAsync(ct).ConfigureAwait(false);
            return new PluginInventory(statuses.Count, client.Tools.Count, client.Commands.Count);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task StartWithRetriesAsync(CancellationToken ct)
    {
        var delay = FirstRetryDelay;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await client.StartAsync(ct).ConfigureAwait(false);
                Interlocked.Exchange(ref failures, 0);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                var attempt = Interlocked.Increment(ref failures);
                if (attempt >= MaxStartAttempts)
                {
                    Report(HostStatus.Failed, ShellStrings.DiagHostStartFailedText(FirstLine(exception.Message)));
                    return;
                }

                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                delay *= 2;
            }
        }
    }

    private void OnSurfaceChanged() => SurfaceChanged?.Invoke();

    /// <summary>
    /// Maps one host-reported plugin problem onto a toast. A code this build knows becomes a localized sentence; an
    /// unknown one keeps the host's own English text, so a newer host still says something instead of nothing. The key is
    /// per plugin: a plugin that keeps failing is one toast counting its repeats, not a stack of identical ones.
    /// <para>Internal so the mapping can be exercised without a host process.</para>
    /// </summary>
    internal void OnPluginProblem(HostPluginProblem problem)
    {
        LocText body = problem.Code switch
        {
            "workflow-terminated" => NotificationsStrings.NotificationsBodyPluginWorkflowTerminatedText(                problem.PluginId,                 TextFormat.Number(problem.Count)),
            "worker-disabled" => NotificationsStrings.NotificationsBodyPluginWorkerDisabledText(                problem.PluginId,                 TextFormat.Number(problem.Count)),
            _ => LocText.Literal(problem.Message),
        };

        notifications.Notify(
            NotificationLevel.Warning,
            NotificationsStrings.NotificationsTitlePluginProblemText(),
            body,
            "plugin:problem:" + problem.PluginId);
    }

    private void OnStatusChanged(HostStatus status, string? detail)
    {
        lock (gate)
        {
            if (disposed || stopping)
            {
                return;
            }
        }

        if (status == HostStatus.Running)
        {
            Interlocked.Exchange(ref failures, 0);
        }

        StatusDetail = detail is null ? null : LocText.Literal(detail);
        StatusChanged?.Invoke(status, StatusDetail);

        if (status == HostStatus.Failed)
        {
            notifications.Notify(
                NotificationLevel.Error,
                NotificationsStrings.NotificationsTitleHostUnavailableText(),
                StatusDetail ?? ShellStrings.DiagHostStartFailedText(string.Empty),
                "host:failed");
            ScheduleRestart();
        }
    }

    /// <summary>A crash keeps the tool snapshot but the connection is gone; reconnect on the same instance with backoff.</summary>
    private void ScheduleRestart()
    {
        lock (gate)
        {
            if (disposed || stopping)
            {
                return;
            }

            if (restart is { IsCompleted: false })
            {
                return;
            }

            var source = lifetime;
            if (source is null || source.IsCancellationRequested)
            {
                return;
            }

            restart = Task.Run(() => StartWithRetriesAsync(source.Token));
        }
    }

    private void Report(HostStatus status, LocText? detail)
    {
        StatusDetail = detail;
        StatusChanged?.Invoke(status, detail);
        if (status == HostStatus.Failed)
        {
            notifications.Notify(
                NotificationLevel.Error,
                NotificationsStrings.NotificationsTitleHostUnavailableText(),
                detail ?? ShellStrings.DiagHostStartFailedText(string.Empty),
                "host:failed");
        }
    }

    private static string FirstLine(string text)
    {
        var line = text.AsSpan();
        var breakIndex = line.IndexOfAny('\r', '\n');
        return (breakIndex >= 0 ? line[..breakIndex] : line).ToString();
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? source;
        Task? pending;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            stopping = true;
            source = lifetime;
            pending = restart;
            lifetime = null;
            restart = null;
        }

        client.StatusChanged -= OnStatusChanged;
        client.ToolsChanged -= OnSurfaceChanged;
        client.ContributionsChanged -= OnSurfaceChanged;

        if (source is not null)
        {
            await source.CancelAsync().ConfigureAwait(false);
        }

        if (pending is not null)
        {
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The wait is for an in-flight reconcile that is being abandoned; its own failure no longer changes the
                // outcome, but a reconcile that threw on the way out is worth knowing about.
                ForgeLog.Report("host.shutdown", exception);
            }
        }

        source?.Dispose();

        // The client sends host.stop, waits for the host to exit on its own and only then kills the process tree,
        // so this is the place where the child process is reaped.
        await client.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>What the host reported through <c>plugins.status</c>, plus the tool and command counts it registered.</summary>
internal sealed record PluginInventory(int PluginCount, int ToolCount, int CommandCount);
