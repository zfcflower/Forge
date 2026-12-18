using Forge.Approval;
using Forge.Ipc;
using Forge.Ipc.Protocol;
using Forge.Plugin.Sdk;
using Forge.Scripting;

namespace Forge.ExtensionHost;

/// <summary>
/// The resident host. It listens on the main-program pipe, discovers and compiles plugins, gates them on
/// <see cref="ApprovalEngine"/>, starts one worker process per plugin, publishes <c>tools.register</c> and routes
/// execution and plugin-to-main-program tool calls.
/// </summary>
public sealed partial class ExtensionHost : IAsyncDisposable
{
    private readonly HostOptions options;
    private readonly ApprovalStore approvals;
    private readonly PluginCatalog catalog;
    private readonly PluginCatalog? builtInCatalog;
    private readonly ExtensionStagingArea staging;
    private readonly Dictionary<string, PluginEntry> plugins = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WorkerSlot> workers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginState> states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Publication> publications = new(StringComparer.Ordinal);

    /// <summary>Plugin ids copied in from the bundled directory on this run; their first approval record is Bundled.</summary>
    private readonly HashSet<string> bundledIds = new(StringComparer.Ordinal);

    /// <summary>Runs of workflow plugins in flight. A workflow has no worker session, but its steps still call the main
    /// program through <c>host.tool_call</c>, so they travel under the same active-run binding a worker callback uses.</summary>
    private readonly ActiveRunTable workflowRuns = new();
    private readonly List<Task> retiring = [];
    private readonly List<PluginIssue> issues = [];
    private readonly Lock sync = new();
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private readonly ReaderWriterLockSlim manifestIoLock = new();
    private readonly HostCleanupReport cleanup = new();
    private readonly RootWaitGraph waits = new();
    private readonly ScriptCodeCompiler scriptCompiler = new();
    private readonly ScriptExecutorSupervisor scriptExecutors;
    private readonly TerminalManager terminals;
    private readonly HostStopSignal stop = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource connectionClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IIpcPeer? mainPeer;
    private int stopRequested;
    private int disposed;
    private int running;
    private int released;
    private int connectionUnsafe;
    private Task? shutdown;

    public ExtensionHost(HostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
        Directory.CreateDirectory(options.DataDirectory);
        approvals = new ApprovalStore(options.DataDirectory);
        catalog = new PluginCatalog(options.PluginsDirectory);
        builtInCatalog = options.BuiltInPluginsDirectory is { Length: > 0 } builtIn
            ? new PluginCatalog(builtIn)
            : null;
        staging = new ExtensionStagingArea(options.PluginsDirectory);
        CopyBundledPlugins();
        scriptExecutors = new ScriptExecutorSupervisor(options, scriptCompiler, ForwardToolCallAsync, stop, cleanup);
        terminals = new TerminalManager(stop, cleanup, new TerminalNotifier(this));
    }

    /// <summary>Every issue the last discovery reported, newest last.</summary>
    internal IReadOnlyList<PluginIssue> Issues
    {
        get
        {
            lock (sync)
            {
                return [.. issues];
            }
        }
    }

    /// <summary>Runs the host until <c>host.stop</c> or the main-program pipe closes.</summary>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        Interlocked.Exchange(ref running, 1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);

        var transport = new NamedPipeServerTransport(options.PipeName, new IpcPipeOptions { ConnectTimeout = options.ConnectTimeout });
        try
        {
            // No connection-wide deadline: a host.tool_call relay is bounded by the run's own lifetime (which ends with
            // its execution deadline), so a script with a 600 s budget is not cut to the old two-minute default.
            await using var peer = new IpcPeer(transport, new IpcPeerOptions { DefaultTimeout = Timeout.InfiniteTimeSpan });
            mainPeer = peer;
            peer.RequestReceived += OnRequestAsync;
            peer.NotificationReceived += OnNotification;
            peer.ProtocolError += error => Console.Error.WriteLine($"forge-extension-host: dropped an inbound frame: {error.Message}");
            peer.Closed += _ => stopped.TrySetResult();
            try
            {
                await peer.StartAsync(linked.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or IpcTimeoutException or UnauthorizedAccessException or TimeoutException or InvalidOperationException)
            {
                Console.Error.WriteLine($"forge-extension-host: pipe '{options.PipeName}' could not be opened: {exception.Message}");
                await BeginShutdown().ConfigureAwait(false);
                return 1;
            }

            try
            {
                scriptExecutors.WarmUp();
                await RefreshAsync(linked.Token).ConfigureAwait(false);
                await stopped.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            // The fence goes up before anything is snapshotted or torn down, and before the main-program peer is closed:
            // from here on no path may start, load or recover a worker, so the snapshot below is complete. Every caller
            // that shuts the host down waits on the same drain, so none of them returns while another one is still killing
            // workers, and the drain is never entered twice.
            await BeginShutdown().ConfigureAwait(false);
        }
        finally
        {
            mainPeer = null;
            await transport.DisposeAsync().ConfigureAwait(false);
            connectionClosed.TrySetResult();
            ReleaseResources();
        }

        // A known cleanup failure is not a clean exit: the exit code tells the caller the host could not verify that every
        // worker process tree was gone. Returning 0 here would claim a clean stop the host did not observe.
        return cleanup.HasFailures ? 1 : 0;
    }

    /// <summary>
    /// Shuts the host down and waits for the whole shutdown: the worker drain, the close of the main-program pipe and the
    /// release of the approval store. Calling it twice, or concurrently with <see cref="RunAsync"/>'s own teardown, never
    /// returns early: every caller awaits the same completion, so a caller that disposed the host cannot go on to observe
    /// a host that is still serving frames or still killing a worker.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref disposed, 1);

        // Stopping is irrevocable and comes first: every path that could still accept a call, start a worker or recover a
        // crashed one rechecks this fence, so what follows drains a set that cannot grow any more.
        var drain = BeginShutdown();
        await lifetime.CancelAsync().ConfigureAwait(false);
        await drain.ConfigureAwait(false);

        // RunAsync owns the pipe teardown; waiting for it here is what makes "disposed" mean the host answers nothing.
        if (Volatile.Read(ref running) != 0)
        {
            try
            {
                await connectionClosed.Task.WaitAsync(ConnectionCloseWindow).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                cleanup.Record(
                    $"the main-program pipe did not close within the {ConnectionCloseWindow.TotalSeconds:0} s shutdown window; "
                    + "the host may still be answering calls");
            }
        }

        ReleaseResources();

        // Disposing is not allowed to return quietly when the host could not verify that it tore everything down: a caller
        // that waited for DisposeAsync must not believe the workers are gone when they are not.
        if (cleanup.HasFailures)
        {
            throw new HostOperationException(
                "host_shutdown_failed",
                "The extension host could not verify a clean shutdown: " + cleanup.Describe());
        }
    }

    private async Task OnRequestAsync(IpcMessage message, CancellationToken ct)
    {
        if (mainPeer is not { } peer)
        {
            return;
        }

        // An operation that was refused because the fence was already up is answered normally (the caller learns why). An
        // operation that was already running and was aborted <em>by</em> the shutdown is not answered at all: the host is
        // tearing the connection down and cannot vouch for a reply, so the close that follows is the only truthful answer,
        // and the caller sees the connection end rather than a result from a host that is gone.
        var stoppingWhenDispatched = stop.IsStopping;
        HostReply result;
        try
        {
            result = await DispatchAsync(message, ct).ConfigureAwait(false);
        }
        catch (HostOperationException exception)
        {
            if (!stoppingWhenDispatched && string.Equals(exception.Code, "host_stopping", StringComparison.Ordinal))
            {
                return;
            }

            await RespondErrorAsync(peer, message.Id, exception.Code, exception.Message).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException)
        {
            if (stop.IsStopping)
            {
                return;
            }

            await RespondErrorAsync(peer, message.Id, "cancelled", $"'{message.Operation}' was cancelled.").ConfigureAwait(false);
            return;
        }
        catch (Exception exception)
        {
            await RespondErrorAsync(peer, message.Id, "handler_error", exception.Message).ConfigureAwait(false);
            return;
        }

        if (ConnectionUnsafe)
        {
            // The connection is no longer trustworthy (a frame was half written); replying would write onto a stream whose
            // framing may already be broken. The close that follows is the only truthful answer.
            return;
        }

        try
        {
            await result.SendAsync(peer, message.Id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or IpcConnectionClosedException)
        {
            // The peer connection is failing; its close is the failure channel back to the main program.
        }

        if (Interlocked.Exchange(ref stopRequested, 0) != 0)
        {
            stopped.TrySetResult();
        }
    }

    /// <summary>
    /// Handles the two inbound terminal notifications. Both are deliberately cheap: input is queued for the terminal's own
    /// writer task and an acknowledgement only moves the flow-control window, so neither a slow PTY nor a slow child can
    /// stall the dispatch loop. Failures are ignored rather than answered - a notification has no reply - and an unknown or
    /// already exited terminal id is a normal race, not an error.
    /// </summary>
    private void OnNotification(IpcMessage message)
    {
        switch (message.Operation)
        {
            case TerminalOperations.Input:
                if (HostArguments.TryRead<TerminalData>(message) is { } input)
                {
                    terminals.WriteInput(input);
                }

                break;
            case TerminalOperations.Ack:
                if (HostArguments.TryRead<TerminalAck>(message) is { } ack)
                {
                    terminals.Acknowledge(ack);
                }

                break;
        }
    }

    /// <summary>
    /// Writes terminal notifications on the main-program connection. A host that is stopping sends nothing, and a
    /// connection that can no longer be trusted reports the frame as unsent so the terminal ends itself.
    /// </summary>
    private sealed class TerminalNotifier(ExtensionHost host) : ITerminalNotifier
    {
        public Task<bool> SendAsync<T>(string operation, T payload, CancellationToken ct) =>
            host.mainPeer is { } peer ? host.SendAsync(peer, operation, payload, ct) : Task.FromResult(false);
    }

    private async Task<HostReply> RelieveHostMemoryAsync(CancellationToken ct)
    {
        await scriptExecutors.RelieveMemoryAsync(ct).ConfigureAwait(false);
        await RelieveIdleWorkersAsync(ct).ConfigureAwait(false);
        return HostReply.Of(IpcEmpty.Instance);
    }

    /// <summary>
    /// Stops every plugin worker that has no execution in flight under memory pressure. The plugin's published tools stay
    /// registered; the next call starts a fresh worker and loads the same approved image on demand.
    /// </summary>
    private async Task RelieveIdleWorkersAsync(CancellationToken ct)
    {
        string[] ids;
        lock (sync)
        {
            ids = [.. workers.Keys];
        }

        var stops = new List<Task>(ids.Length);
        foreach (var id in ids)
        {
            var state = StateOf(id);
            await state.EnterAsync(ct).ConfigureAwait(false);
            Task stop;
            try
            {
                if (state.HasActiveExecutions)
                {
                    continue;
                }

                // Detach the idle slot while the gate is held so no execution can dispatch into the worker that is about
                // to stop; killing and awaiting the process happen outside the gate, and every plugin stops in parallel so
                // one slow teardown does not hold the others or the next calls to this plugin.
                stop = StopWorkerAsync(id);
            }
            finally
            {
                state.Exit();
            }

            stops.Add(stop);
        }

        if (stops.Count > 0)
        {
            await Task.WhenAll(stops).WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private Task<HostReply> DispatchAsync(IpcMessage message, CancellationToken ct)
    {
        // Everything except the stop request itself is refused once shutdown has begun, instead of racing the teardown
        // for a worker slot. The stop operation must stay answerable so the caller can finish its own shutdown.
        if (!string.Equals(message.Operation, ExtensionProtocol.HostStop, StringComparison.Ordinal))
        {
            stop.ThrowIfStopping($"'{message.Operation}'");
        }

        switch (message.Operation)
        {
            case ExtensionProtocol.PluginExecute:
                return HostReply.From(ExecuteAsync(HostArguments.Read<PluginExecuteRequest>(message), ct));
            case ExtensionProtocol.PluginApprove:
                return HostReply.From(ApproveAsync(HostArguments.Read<PluginApproveRequest>(message), ct));
            case ExtensionProtocol.PluginRevoke:
                return HostReply.From(RevokeAsync(HostArguments.Read<PluginVersionRequest>(message), ct));
            case ExtensionProtocol.PluginsRefresh:
                return HostReply.From(RefreshAsync(ct));
            case ExtensionProtocol.HostRelieveMemory:
                return RelieveHostMemoryAsync(ct);
            case ExtensionProtocol.PluginsStatus:
                return HostReply.From(StatusAsync(ct));
            case ExtensionProtocol.CodeExecute:
                return HostReply.From(CodeExecuteAsync(HostArguments.Read<CodeExecutionRequest>(message), ct));
            case ExtensionProtocol.PluginCommand:
                return HostReply.From(CommandAsync(HostArguments.Read<CommandExecutionRequest>(message), ct));
            case ExtensionProtocol.PluginPrompt:
                return HostReply.From(PromptAsync(HostArguments.Read<PromptExecutionRequest>(message), ct));
            case ExtensionProtocol.HostStop:
                Interlocked.Exchange(ref stopRequested, 1);

                // The fence goes up now, not after the answer is written: a load, a spawn or a recovery that is already in
                // flight (the startup refresh is the one that matters) is cancelled the moment the stop is received, so
                // host.stop cannot be answered by a host that is still waiting out a connect or a load window.
                stop.Begin();
                return Task.FromResult(HostReply.Of(IpcEmpty.Instance));

            // Terminal operations only touch the terminal registry; they share no state with the plugin gates above them.
            case TerminalOperations.Start:
                return Task.FromResult(HostReply.Of(terminals.Start(HostArguments.Read<TerminalStartRequest>(message))));
            case TerminalOperations.Resize:
                return Task.FromResult(HostReply.Of(terminals.Resize(HostArguments.Read<TerminalResizeRequest>(message))));
            case TerminalOperations.Foreground:
                return Task.FromResult(HostReply.Of(terminals.Foreground(HostArguments.Read<TerminalIdRequest>(message))));
            case TerminalOperations.Stop:
                return HostReply.From(terminals.StopAsync(HostArguments.Read<TerminalIdRequest>(message)));
            case ExtensionProtocol.ExtensionsStage:
                return HostReply.From(StageExtensionAsync(HostArguments.Read<ExtensionStageRequest>(message), ct));
            case ExtensionProtocol.ExtensionsPending:
                return HostReply.From(PendingExtensionsAsync(ct));
            case ExtensionProtocol.ExtensionsCommit:
                return HostReply.From(CommitExtensionAsync(HostArguments.Read<ExtensionCommitRequest>(message), ct));
            case ExtensionProtocol.ExtensionsDiscard:
                return HostReply.From(DiscardExtensionAsync(HostArguments.Read<ExtensionIdRequest>(message), ct));
            case ExtensionProtocol.PluginDisable:
                return HostReply.From(DisablePluginAsync(HostArguments.Read<PluginVersionRequest>(message), ct));
            case ExtensionProtocol.PluginEnable:
                return HostReply.From(EnablePluginAsync(HostArguments.Read<PluginVersionRequest>(message), ct));
            case ExtensionProtocol.PluginDelete:
                return HostReply.From(DeletePluginAsync(HostArguments.Read<PluginVersionRequest>(message), ct));
            case ExtensionProtocol.ExtensionsInstall:
                return HostReply.From(InstallExtensionAsync(HostArguments.Read<ExtensionInstallRequest>(message), ct));
            default:
                throw new HostOperationException("unsupported_operation", $"The extension host does not serve '{message.Operation}'.");
        }
    }

    private async Task<ToolResult> ExecuteAsync(PluginExecuteRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PluginId) || string.IsNullOrWhiteSpace(request.Tool))
        {
            throw new HostOperationException("invalid_request", "pluginId and tool are required.");
        }

        var context = CallBinding.Require(request.Context, request.PluginId, ExtensionProtocol.PluginExecute);
        var nested = context.PluginChain.Count > 0;

        // One absolute deadline for the whole call. The gate wait, the re-hash/re-approval, the worker load and the queue
        // for an execution slot all draw from it; the worker is handed only what is left, never a fresh timer.
        using var budget = new CallDeadline(
            PluginCallLimits.ToolTimeout(options, request.TimeoutMilliseconds), ct, stop.Token);

        var captured = Find(request.PluginId) ??
            throw new HostOperationException("unknown_plugin", $"No plugin '{request.PluginId}' was discovered.");
        var state = StateOf(captured.Id);
        await EnterCallAsync(captured, state, context, nested, budget, "the tool call", ct).ConfigureAwait(false);
        WorkerSlot? slot = null;
        WorkflowCall? workflow = null;
        PluginState.Lease lease;
        try
        {
            var entry = Current(captured);
            var evaluation = await EvaluateAsync(entry, budget.Token).ConfigureAwait(false);
            RequireAllowed(entry, evaluation.Decision);
            if (entry.IsWorkflow)
            {
                // A workflow has no assembly and no worker: the host binds the call and runs the definition itself. The
                // approval recheck, the run registration and the execution lease happen inside the gate exactly as for a
                // worker-backed plugin, so a revoke or a disable still serializes with the moment the call decides to run.
                workflow = await BindWorkflowCallAsync(entry, request, context, evaluation, nested, budget, ct).ConfigureAwait(false);
                lease = workflow.Lease;
            }
            else
            {
                if (evaluation.Image is not { } image)
                {
                    throw new HostOperationException("plugin_not_loadable", $"Plugin '{entry.Id}' {entry.Version} has no loadable assembly.");
                }

                slot = GetWorker(entry);
                var loadout = await slot.EnsureLoadedAsync(entry.Version, image, entry.Manifest.Permissions, budget.Token).ConfigureAwait(false);
                entry.Tools = loadout.Tools;
                entry.Contributions = loadout.Contributions;

                var rechecked = ApprovalEngine.Evaluate(Candidate(entry, evaluation), approvals);
                entry.Decision = rechecked;
                RequireAllowed(entry, rechecked);

                await PublishAsync(entry.Id, loadout, budget.Token).ConfigureAwait(false);
                if (!Contains(loadout.Tools, request.Tool))
                {
                    throw new HostOperationException("unknown_tool", $"Plugin '{entry.Id}' does not declare a tool named '{request.Tool}'.");
                }

                lease = state.BeginExecution(entry.Id, CallBinding.RootOf(context), nested);
            }
        }
        catch (OperationCanceledException) when (BudgetEndedBeforeDispatch(budget, ct))
        {
            throw BudgetEnded("the tool call", budget);
        }
        finally
        {
            state.Exit();
        }

        if (workflow is not null)
        {
            using (workflow)
            {
                return await RunWorkflowAsync(workflow, request, budget, ct).ConfigureAwait(false);
            }
        }

        using (lease)
        {
            return await slot!.ExecuteAsync(request with { Context = context }, budget, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs one contributed command. It passes exactly the checks a tool execution passes - the current approved image is
    /// re-hashed and re-approved, the worker is loaded only from those bytes, and a worker crash or timeout charges the
    /// plugin's failure budget - and only then reaches the command body.
    /// </summary>
    private async Task<CommandOutput> CommandAsync(CommandExecutionRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PluginId) || string.IsNullOrWhiteSpace(request.Command))
        {
            throw new HostOperationException("invalid_request", "pluginId and command are required.");
        }

        var context = CallBinding.Require(request.Context, request.PluginId, ExtensionProtocol.PluginCommand);
        using var budget = new CallDeadline(
            PluginCallLimits.RequestTimeout(options, request.TimeoutMilliseconds), ct, stop.Token);
        var (slot, lease) = await AdmitCallAsync(
                request.PluginId,
                context,
                budget,
                ContributedCall.Command,
                request.Command,
                "the command call",
                ct)
            .ConfigureAwait(false);

        using (lease)
        {
            return await slot.ExecuteCommandAsync(request with { Context = context }, budget, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Evaluates one prompt contributor under the same approved-image, timeout and failure-budget rules.</summary>
    private async Task<PromptOutput> PromptAsync(PromptExecutionRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PluginId) || string.IsNullOrWhiteSpace(request.ContributorId))
        {
            throw new HostOperationException("invalid_request", "pluginId and contributorId are required.");
        }

        var context = CallBinding.Require(request.Context, request.PluginId, ExtensionProtocol.PluginPrompt);
        using var budget = new CallDeadline(
            PluginCallLimits.RequestTimeout(options, request.TimeoutMilliseconds), ct, stop.Token);
        var (slot, lease) = await AdmitCallAsync(
                request.PluginId,
                context,
                budget,
                ContributedCall.Prompt,
                request.ContributorId,
                "the prompt call",
                ct)
            .ConfigureAwait(false);

        using (lease)
        {
            return await slot.EvaluatePromptAsync(request with { Context = context }, budget, ct).ConfigureAwait(false);
        }
    }

    /// <summary>What a contributed call reaches: the kind decides which declaration the loadout has to name.</summary>
    private enum ContributedCall
    {
        Command,
        Prompt,
    }

    /// <summary>
    /// The admission half of a contributed call (a command or a prompt contributor): the approved image is re-hashed and
    /// re-approved, the worker is loaded only from those bytes and published, the loadout has to declare the requested
    /// name, and the execution lease is taken - all under the call's own deadline and the plugin's dispatch gate. A
    /// timeout here is reported as a queue timeout, and nothing the call had dispatched is killed.
    /// </summary>
    private async Task<(WorkerSlot Slot, PluginState.Lease Lease)> AdmitCallAsync(
        string pluginId,
        ExtensionCallContext context,
        CallDeadline budget,
        ContributedCall kind,
        string name,
        string what,
        CancellationToken ct)
    {
        var nested = context.PluginChain.Count > 0;
        var captured = Find(pluginId) ??
            throw new HostOperationException("unknown_plugin", $"No plugin '{pluginId}' was discovered.");

        var state = StateOf(captured.Id);
        await EnterCallAsync(captured, state, context, nested, budget, what, ct).ConfigureAwait(false);
        WorkerSlot slot;
        PluginState.Lease lease;
        try
        {
            var entry = Current(captured);
            var evaluation = await EvaluateAsync(entry, budget.Token).ConfigureAwait(false);
            RequireAllowed(entry, evaluation.Decision);
            if (evaluation.Image is not { } image)
            {
                throw new HostOperationException("plugin_not_loadable", $"Plugin '{entry.Id}' {entry.Version} has no loadable assembly.");
            }

            slot = GetWorker(entry);
            var loadout = await slot.EnsureLoadedAsync(entry.Version, image, entry.Manifest.Permissions, budget.Token).ConfigureAwait(false);
            entry.Tools = loadout.Tools;
            entry.Contributions = loadout.Contributions;

            var rechecked = ApprovalEngine.Evaluate(Candidate(entry, evaluation), approvals);
            entry.Decision = rechecked;
            RequireAllowed(entry, rechecked);

            await PublishAsync(entry.Id, loadout, budget.Token).ConfigureAwait(false);
            if (!Declares(kind, loadout, name))
            {
                throw Undeclared(kind, entry, name);
            }

            lease = state.BeginExecution(entry.Id, CallBinding.RootOf(context), nested);
        }
        catch (OperationCanceledException) when (BudgetEndedBeforeDispatch(budget, ct))
        {
            throw BudgetEnded(what, budget);
        }
        finally
        {
            state.Exit();
        }

        return (slot, lease);
    }

    /// <summary>Whether the published loadout declares the contributed name the call asked for.</summary>
    private static bool Declares(ContributedCall kind, WorkerLoadout loadout, string name) =>
        kind switch
        {
            ContributedCall.Command => ContainsCommand(loadout.Contributions.Commands, name),
            _ => ContainsPrompt(loadout.Contributions.PromptContributors, name),
        };

    /// <summary>The call names something the plugin did not declare; the code says which kind of declaration it looked for.</summary>
    private static HostOperationException Undeclared(ContributedCall kind, PluginEntry entry, string name) =>
        kind switch
        {
            ContributedCall.Command => new HostOperationException(
                "unknown_command",
                $"Plugin '{entry.Id}' does not declare an executable command named '{name}'."),
            _ => new HostOperationException(
                "unknown_prompt",
                $"Plugin '{entry.Id}' does not declare a prompt contributor named '{name}'."),
        };

    /// <summary>
    /// Runs one script on a leased script worker. The context must be the main program's bound context, run_code is a
    /// top-level entry point only, and the budget (queue + compile + run) is preserved up to the documented maximum
    /// instead of being cut to the old two-minute IPC default.
    /// </summary>
    private async Task<CodeExecutionResult> CodeExecuteAsync(CodeExecutionRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            throw new HostOperationException("invalid_request", "code.execute requires a non-empty script.");
        }

        var context = CallBinding.Require(request.Context, CallBinding.RunCodeIdentity, ExtensionProtocol.CodeExecute);
        return await scriptExecutors
            .ExecuteAsync(request with { Context = context }, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reports every discovered plugin from the catalog, the approval records (read fresh from the store, so an external
    /// revoke shows up) and a pure evaluation of the discovered hashes. It never loads or runs plugin code, so an
    /// unapproved plugin's permissions and errors can be shown before the user approves anything.
    /// </summary>
    private Task<PluginStatusResponse> StatusAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        PluginEntry[] entries;
        lock (sync)
        {
            entries = [.. plugins.Values];
        }

        Array.Sort(entries, static (left, right) => string.CompareOrdinal(left.Id, right.Id));
        var statuses = new List<PluginStatusInfo>(entries.Length);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            statuses.Add(BuildStatus(entry));
        }

        return Task.FromResult(new PluginStatusResponse(statuses));
    }

    /// <summary>
    /// Describes one discovered plugin for the main program: the discovery snapshot hashes, the approval record's status
    /// and the errors that would stop it from running. It never loads or runs plugin code, so a draft's permissions and
    /// diagnostics can be shown before the user approves anything.
    /// </summary>
    private PluginStatusInfo BuildStatus(PluginEntry entry)
    {
        var record = approvals.Get(entry.Id, entry.Version);
        var decision = ApprovalEngine.Evaluate(
            new PluginRecord
            {
                PluginId = entry.Id,
                Version = entry.Version,
                SourceHash = entry.SourceHash,
                DependencyHash = entry.DependencyHash,
                SdkVersion = entry.SdkVersion,
            },
            record);
        var status = entry.HasContent
            ? (record?.Status ?? PluginStatus.Draft).ToString().ToLowerInvariant()
            : "invalid";
        // Discovery/load failures are the errors; a stale approval (content no longer matching the record) is reported as
        // an error too. A plain draft is not an error - its status already says it is not approved.
        //
        // A manifest that changed on disk since discovery is reported as invalidated/needs-refresh even while the persisted
        // record still says "approved": that approval describes the discovery snapshot, and the next run or approval would
        // fail closed. Detecting it only reads manifest.json (the same cheap check the approval gate uses) - it never loads
        // or executes plugin code and never invents current content hashes. The record is left untouched, so a refresh can
        // re-derive the hashes and the user re-approves explicitly; status never grants.
        var error = FirstIssueMessage(entry) ??
            (ManifestChangedOnDiskGuarded(entry)
                ? $"the manifest of {entry.Id} {entry.Version} changed on disk since discovery; refresh before "
                  + "approving or running it (the hashes reported here are the discovery snapshot, not the disk)"
                : record is not null && record.Status != PluginStatus.Draft && !decision.IsAllowed
                    ? decision.Reason
                    : null);
        return new PluginStatusInfo(
            entry.Id,
            entry.Version,
            status,
            entry.SourceHash,
            entry.DependencyHash,
            entry.SdkVersion,
            [.. entry.Manifest.Permissions],
            error);
    }

    private static string? FirstIssueMessage(PluginEntry entry) =>
        entry.Issues.Count == 0 ? null : string.Join("; ", entry.Issues.Select(static issue => issue.Message));

    /// <summary>
    /// Enters one call through the plugin's dispatch gate, under the call's absolute deadline. A deadline that expires
    /// here is reported as a queue timeout - the call never reached a worker - while the caller's own cancellation and
    /// the shutdown fence keep their existing meaning.
    /// </summary>
    private async Task EnterCallAsync(
        PluginEntry captured,
        PluginState state,
        ExtensionCallContext context,
        bool nested,
        CallDeadline budget,
        string what,
        CancellationToken ct)
    {
        try
        {
            await EnterPluginAsync(state, context, nested, captured.Id, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (BudgetEndedBeforeDispatch(budget, ct))
        {
            throw BudgetEnded(what, budget);
        }
    }

    /// <summary>True when a cancellation in the pre-dispatch section is the call's own budget expiring, not the caller
    /// cancelling and not the shutdown fence - only that case is reported as <c>plugin_queue_timeout</c>.</summary>
    private bool BudgetEndedBeforeDispatch(CallDeadline budget, CancellationToken ct) =>
        !ct.IsCancellationRequested && budget.Expired && !stop.IsStopping;

    /// <summary>The call's budget ended before anything was dispatched. Nothing the call had already dispatched is killed
    /// and the plugin's failure budget is untouched: a plugin that never ran for this call is not at fault.</summary>
    private static HostOperationException BudgetEnded(string what, CallDeadline budget) =>
        new(
            "plugin_queue_timeout",
            $"{what} was not dispatched: its {budget.Seconds} s budget ended during admission (waiting for the plugin, "
            + "re-hashing its content or loading its worker). Nothing this call had dispatched was killed and no failure "
            + "was charged.");

    /// <summary>
    /// Takes the plugin's dispatch gate for one execution. A top-level call (and every approval change) takes it
    /// exclusively and waits its turn; a nested call is admitted only when its own root already owns the gate - siblings of
    /// one root then run their hash/load/publish sections side by side and queue for a worker slot afterwards - and is
    /// refused at once with <c>plugin_busy</c> when an approval change, a refresh, a load of a different root or a queued
    /// exclusive caller holds or wants the gate. Refusing instead of waiting there is what keeps two call chains from
    /// blocking on each other, and admitting a same-root sibling instead of refusing it is what keeps one script's fan-out
    /// from failing against itself.
    /// </summary>
    private static async Task EnterPluginAsync(
        PluginState state,
        ExtensionCallContext context,
        bool nested,
        string pluginId,
        CancellationToken ct)
    {
        if (!nested)
        {
            await state.EnterAsync(ct).ConfigureAwait(false);
            return;
        }

        if (!state.TryEnterNested(CallBinding.RootOf(context)))
        {
            throw new HostOperationException(
                "plugin_busy",
                $"Plugin '{pluginId}' is busy with an approval change, a refresh or an execution of another root; a nested call does not wait for it. Retry after the other call finishes.");
        }
    }

    private async Task<IpcEmpty> ApproveAsync(PluginApproveRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PluginId))
        {
            throw new HostOperationException("invalid_request", "pluginId is required.");
        }

        var captured = Find(request.PluginId) ??
            throw new HostOperationException("unknown_plugin", $"No plugin '{request.PluginId}' was discovered.");

        var state = StateOf(captured.Id);
        await state.EnterAsync(ct).ConfigureAwait(false);
        try
        {
            var entry = Current(captured);
            var version = string.IsNullOrWhiteSpace(request.Version) ? entry.Version : request.Version;
            if (!string.Equals(version, entry.Version, StringComparison.Ordinal))
            {
                throw new HostOperationException(
                    "version_mismatch",
                    $"Plugin '{entry.Id}' is installed at version '{entry.Version}', not '{version}'.");
            }

            if (!entry.HasContent)
            {
                throw new HostOperationException(
                    "plugin_not_loadable",
                    $"Plugin '{entry.Id}' {entry.Version} has no compiled content to approve.");
            }

            var sourceHash = string.IsNullOrWhiteSpace(request.SourceHash) ? entry.SourceHash : request.SourceHash;
            var dependencyHash = string.IsNullOrWhiteSpace(request.DependencyHash) ? entry.DependencyHash : request.DependencyHash;
            var sdkVersion = string.IsNullOrWhiteSpace(request.SdkVersion) ? entry.SdkVersion : request.SdkVersion;
            await ApproveCoreAsync(entry, version, sourceHash, dependencyHash, sdkVersion, ct).ConfigureAwait(false);
        }
        finally
        {
            state.Exit();
        }

        return IpcEmpty.Instance;
    }

    /// <summary>
    /// Records and applies one approval. The caller already holds the plugin's gate (and, for a commit, the refresh gate),
    /// so this only performs the ordered steps: re-hash the disk content and compare it with the approved hashes, write the
    /// record, apply it (load/re-publish or unregister), and withdraw the record again if applying shows the content no
    /// longer matches it. A mismatch refuses before anything is persisted, and a refusal never lifts a Disabled or
    /// Uninstalled block.
    /// </summary>
    private async Task ApproveCoreAsync(
        PluginEntry entry,
        string version,
        string sourceHash,
        string dependencyHash,
        string sdkVersion,
        CancellationToken ct)
    {
        if (!entry.HasContent)
        {
            throw new HostOperationException(
                "plugin_not_loadable",
                $"Plugin '{entry.Id}' {entry.Version} has no compiled content to approve.");
        }

        if (await RefusalReasonAsync(entry, sourceHash, dependencyHash, sdkVersion, ct).ConfigureAwait(false) is { } refusal)
        {
            WithdrawUnusableApproval(entry.Id, version);
            throw new HostOperationException(
                "approval_mismatch",
                $"The approval does not cover the current content of '{entry.Id}': {refusal}.");
        }

        // None is explicit: the approval is a durable decision this call has verified and made; the request token
        // governs the reload below, never whether the record itself is written.
        approvals.SetApproved(entry.Id, version, sourceHash, dependencyHash, sdkVersion, CancellationToken.None);
        try
        {
            await ApplyCoreAsync(entry, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HostOperationException)
        {
            // Applying the approval can only fail this way with a refusal it must propagate - for example the loaded tool
            // names clash with tools another plugin publishes, which ApplyCoreAsync refuses before publishing anything.
            // The record written above must not survive such a refusal: an Approved record whose apply was refused is the
            // "looks approved, refuses to run" state this path exists to prevent. Every other HostOperationException of
            // the apply is already reported as a load failure inside ApplyCoreAsync, and a cancellation keeps the record
            // (the hashes were verified before it was written, so a cancelled apply can simply be re-applied).
            WithdrawApprovalWrittenBy(entry.Id, version, sourceHash, dependencyHash, sdkVersion);
            throw;
        }

        if (!entry.Decision.IsAllowed)
        {
            // The record was written from the hashes the caller sent, but the content re-read under the gate no longer
            // matches (for example the plugin directory changed between SetApproved and ApplyCoreAsync). It must not stay
            // Approved: a record that cannot cover what a run would load is exactly the "looks approved, refuses to run"
            // state this path exists to prevent. The withdrawal is hash-conditional under the plugin gate, so a record a
            // different writer legitimately re-approved in the meantime (newer hashes or a non-Approved status) is left
            // alone.
            WithdrawApprovalWrittenBy(entry.Id, version, sourceHash, dependencyHash, sdkVersion);
            throw new HostOperationException(
                "approval_mismatch",
                $"The approval does not cover the current content of '{entry.Id}': {entry.Decision.Reason}.");
        }
    }

    /// <summary>
    /// Compares the approval the main program sent with the plugin's content on disk now. An approval may only be
    /// recorded when its hashes describe exactly the bytes a run would load, so this runs before anything is persisted.
    /// Returns the reason the approval does not cover the content, or <c>null</c> when it does.
    /// </summary>
    private async Task<string?> RefusalReasonAsync(
        PluginEntry entry,
        string sourceHash,
        string dependencyHash,
        string sdkVersion,
        CancellationToken ct)
    {
        if (approvals.Get(entry.Id, entry.Version) is { Status: PluginStatus.Disabled or PluginStatus.Uninstalled } blocked)
        {
            return $"plugin {entry.Id} {entry.Version} is {blocked.Status.ToString().ToLowerInvariant()}";
        }

        PluginContent content;
        try
        {
            content = await PluginCatalog.SnapshotAsync(entry, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"the content of {entry.Id} {entry.Version} could not be read: {exception.Message}";
        }

        if (!string.Equals(content.SourceHash, sourceHash, StringComparison.Ordinal))
        {
            return "the source hash does not match the content on disk";
        }

        if (!string.Equals(content.DependencyHash, dependencyHash, StringComparison.Ordinal))
        {
            return "the dependency hash does not match the files on disk";
        }

        if (!string.Equals(entry.SdkVersion, sdkVersion, StringComparison.Ordinal))
        {
            return $"the plugin is installed against SDK '{entry.SdkVersion}', not '{sdkVersion}'";
        }

        if (ManifestChangedOnDisk(entry))
        {
            return "the manifest changed on disk (dependencies, permissions or the entry assembly); refresh before approving the plugin";
        }

        return null;
    }

    /// <summary>
    /// True when <c>manifest.json</c> on disk no longer declares what the discovery snapshot says it does: the manifest
    /// dependencies, the declared permissions or the entry assembly differ, or the manifest cannot be read at all.
    /// <para>
    /// The manifest is not part of the loadable image and the approval hash is computed from the discovery snapshot, so
    /// without this check an approval - and every execution - would be evaluated against metadata that is no longer on
    /// disk. Adding a dependency and running without a refresh is the case that matters most: the dependency hash covers
    /// the dependencies the host knows about, so a new one has to force a refresh and a new approval even when nothing
    /// loads that dependency yet. The comparison is fail-closed: an unreadable manifest counts as changed.
    /// </para>
    /// <para>
    /// Permissions and dependencies are compared as the semantic tuple sets the hash folds: sorted ordinally by their
    /// canonical (name, version) / (kind, scope) pairs, because the dependency hash is order-insensitive too and a
    /// reordering of the same declarations changes nothing an approval covers.
    /// </para>
    /// </summary>
    private bool ManifestChangedOnDiskGuarded(PluginEntry entry)
    {
        manifestIoLock.EnterReadLock();
        try
        {
            lock (sync)
            {
                if (!plugins.TryGetValue(entry.Id, out var current) || !ReferenceEquals(current, entry))
                {
                    return false;
                }
            }

            return ManifestChangedOnDisk(entry);
        }
        finally
        {
            manifestIoLock.ExitReadLock();
        }
    }

    private static bool ManifestChangedOnDisk(PluginEntry entry)
    {
        if (!PluginManifestReader.TryRead(entry.Directory, out var onDisk, out _, out _))
        {
            return true;
        }

        return !SamePermissions(entry.Manifest.Permissions, onDisk.Permissions) ||
            !SameDependencies(entry.Manifest.Dependencies, onDisk.Dependencies) ||
            !string.Equals(entry.Manifest.EntryAssembly, onDisk.EntryAssembly, StringComparison.Ordinal) ||
            !string.Equals(entry.Manifest.Kind, onDisk.Kind, StringComparison.Ordinal) ||
            !string.Equals(entry.Manifest.WorkflowFile, onDisk.WorkflowFile, StringComparison.Ordinal) ||
            !SameTool(entry.Manifest.Tool, onDisk.Tool);
    }

    /// <summary>Compares the tool a workflow package publishes; the schema text is compared verbatim, because that is what
    /// the main program received and what the approval covers.</summary>
    private static bool SameTool(ExtensionToolSpec? stored, ExtensionToolSpec? current)
    {
        if (stored is null || current is null)
        {
            return stored is null && current is null;
        }

        return string.Equals(stored.Name, current.Name, StringComparison.Ordinal) &&
            string.Equals(stored.Description, current.Description, StringComparison.Ordinal) &&
            string.Equals(stored.InputSchemaJson, current.InputSchemaJson, StringComparison.Ordinal);
    }

    private static bool SamePermissions(IReadOnlyList<Permission> stored, IReadOnlyList<Permission> current)
    {
        if (stored.Count != current.Count)
        {
            return false;
        }

        var left = new Permission[stored.Count];
        var right = new Permission[current.Count];
        for (var index = 0; index < stored.Count; index++)
        {
            left[index] = stored[index];
            right[index] = current[index];
        }

        Array.Sort(left, ComparePermissions);
        Array.Sort(right, ComparePermissions);
        for (var index = 0; index < left.Length; index++)
        {
            if (left[index].Kind != right[index].Kind ||
                !string.Equals(left[index].Scope, right[index].Scope, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameDependencies(IReadOnlyList<Dependency> stored, IReadOnlyList<Dependency> current)
    {
        if (stored.Count != current.Count)
        {
            return false;
        }

        var left = new Dependency[stored.Count];
        var right = new Dependency[current.Count];
        for (var index = 0; index < stored.Count; index++)
        {
            left[index] = stored[index];
            right[index] = current[index];
        }

        Array.Sort(left, CompareDependencies);
        Array.Sort(right, CompareDependencies);
        for (var index = 0; index < left.Length; index++)
        {
            if (!string.Equals(left[index].Name, right[index].Name, StringComparison.Ordinal) ||
                !string.Equals(left[index].Version, right[index].Version, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static int ComparePermissions(Permission left, Permission right)
    {
        var byKind = left.Kind.CompareTo(right.Kind);
        return byKind != 0 ? byKind : string.CompareOrdinal(left.Scope, right.Scope);
    }

    private static int CompareDependencies(Dependency left, Dependency right)
    {
        var byName = string.CompareOrdinal(left.Name, right.Name);
        return byName != 0 ? byName : string.CompareOrdinal(left.Version, right.Version);
    }

    /// <summary>
    /// Withdraws an approval this call itself just wrote, and only that one: the record must still be
    /// <see cref="PluginStatus.Approved"/> and still carry exactly the source, dependency and SDK hashes passed in. If
    /// either changed, someone else wrote a newer decision (the store is refreshed from disk on every read) and that
    /// decision is not this call's to undo. Runs under the plugin's gate, so no in-process approval change can interleave.
    /// </summary>
    private void WithdrawApprovalWrittenBy(
        string pluginId,
        string version,
        string sourceHash,
        string dependencyHash,
        string sdkVersion)
    {
        if (approvals.Get(pluginId, version) is not { Status: PluginStatus.Approved } record)
        {
            return;
        }

        if (!string.Equals(record.SourceHash, sourceHash, StringComparison.Ordinal) ||
            !string.Equals(record.DependencyHash, dependencyHash, StringComparison.Ordinal) ||
            !string.Equals(record.SdkVersion, sdkVersion, StringComparison.Ordinal))
        {
            return;
        }

        approvals.Revoke(pluginId, version);
    }

    /// <summary>Returns a record whose status claims approval for content its own hashes no longer describe to
    /// <see cref="PluginStatus.Draft"/>; a record that still holds a usable approval is left untouched.</summary>
    private void WithdrawUnusableApproval(string pluginId, string version)
    {
        if (approvals.Get(pluginId, version) is not { Status: PluginStatus.Approved } record)
        {
            return;
        }

        var decision = ApprovalEngine.Evaluate(
            new PluginRecord
            {
                PluginId = record.PluginId,
                Version = record.Version,
                SourceHash = record.SourceHash,
                DependencyHash = record.DependencyHash,
                SdkVersion = record.SdkVersion,
            },
            record);
        if (!decision.IsAllowed)
        {
            approvals.Revoke(pluginId, version);
        }
    }

    private async Task<IpcEmpty> RevokeAsync(PluginVersionRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PluginId))
        {
            throw new HostOperationException("invalid_request", "pluginId is required.");
        }

        var captured = Find(request.PluginId) ??
            throw new HostOperationException("unknown_plugin", $"No plugin '{request.PluginId}' was discovered.");

        var state = StateOf(captured.Id);
        await state.EnterAsync(ct).ConfigureAwait(false);
        try
        {
            var entry = Current(captured);
            var version = string.IsNullOrWhiteSpace(request.Version) ? entry.Version : request.Version;
            if (!string.Equals(version, entry.Version, StringComparison.Ordinal))
            {
                throw new HostOperationException(
                    "version_mismatch",
                    $"Plugin '{entry.Id}' is installed at version '{entry.Version}', not '{version}'.");
            }

            // None is explicit, as for the unregister below: the revoke is a durable decision of this uninstall, and
            // the request token governs the drains that follow, never whether the record itself is written.
            approvals.Revoke(entry.Id, version, CancellationToken.None);
            await UnregisterAllAsync(entry.Id, CancellationToken.None).ConfigureAwait(false);

            // Killing the worker is what ends the executions already in flight; draining them afterwards guarantees
            // that nothing this plugin dispatched is still running when the revoke returns, so no worker of a revoked
            // plugin can be left behind and no later call can be recovered into a new one. A workflow package has no
            // worker to kill, so its in-flight runs are terminated through their cancellation lifetime instead.
            await StopWorkerAsync(entry.Id).ConfigureAwait(false);
            CancelWorkflowRuns(entry.Id);
            await state.WaitForIdleAsync(RevokeDrainWindow, ct).ConfigureAwait(false);
            EvictCompilation(entry);
            await ApplyCoreAsync(entry, ct).ConfigureAwait(false);
        }
        finally
        {
            state.Exit();
        }

        return IpcEmpty.Instance;
    }

    /// <summary>
    /// Releases the cached compilation result of an entry that changed content or stopped running, so a stale PE image
    /// does not occupy the cache until the LRU drops it. Pure memory hygiene: correctness never depended on the cache
    /// (its key covers the source and references), and the versioned output on disk stays put, so a plugin that is
    /// re-approved or re-discovered without a content change never pays Roslyn twice. <paramref name="replacement"/> is
    /// the entry taking over the same id: when it compiled to the same key, the warm result belongs to it and stays.
    /// </summary>
    private void EvictCompilation(PluginEntry? entry, PluginEntry? replacement = null)
    {
        if (entry?.CacheKey is not { Length: > 0 } key ||
            string.Equals(replacement?.CacheKey, key, StringComparison.Ordinal))
        {
            return;
        }

        catalog.EvictCacheKey(key);
    }

    private async Task<IpcEmpty> RefreshAsync(CancellationToken ct)
    {
        await refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var scan = await catalog.DiscoverAsync(ct).ConfigureAwait(false);
            var builtInScan = builtInCatalog is null
                ? new PluginScanResult([], [])
                : await builtInCatalog.DiscoverAsync(ct).ConfigureAwait(false);
            var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in scan.Plugins)
            {
                present.Add(entry.Id);
                await ApplyDiscoveredAsync(entry, ct).ConfigureAwait(false);
            }

            foreach (var entry in builtInScan.Plugins)
            {
                // A user plugin with the same id wins over the read-only built-in copy; the built-in one is not loaded.
                if (!present.Add(entry.Id))
                {
                    continue;
                }

                await ApplyDiscoveredAsync(entry, ct).ConfigureAwait(false);
            }

            foreach (var id in KnownPluginIds())
            {
                if (present.Contains(id))
                {
                    continue;
                }

                var state = StateOf(id);
                await state.EnterAsync(ct).ConfigureAwait(false);
                try
                {
                    PluginEntry? removed;
                    lock (sync)
                    {
                        plugins.TryGetValue(id, out removed);
                        plugins.Remove(id);
                    }

                    EvictCompilation(removed);

                    await UnregisterAllAsync(id, ct).ConfigureAwait(false);
                    await StopWorkerAsync(id).ConfigureAwait(false);
                }
                finally
                {
                    state.Exit();
                }
            }

            lock (sync)
            {
                issues.Clear();
                var reported = new HashSet<PluginIssue>();
                foreach (var issue in scan.Issues)
                {
                    if (reported.Add(issue))
                    {
                        issues.Add(issue);
                    }
                }

                foreach (var issue in builtInScan.Issues)
                {
                    if (reported.Add(issue))
                    {
                        issues.Add(issue);
                    }
                }

                foreach (var entry in scan.Plugins)
                {
                    foreach (var issue in entry.Issues)
                    {
                        if (reported.Add(issue))
                        {
                            issues.Add(issue);
                        }
                    }
                }

                foreach (var entry in builtInScan.Plugins)
                {
                    foreach (var issue in entry.Issues)
                    {
                        if (reported.Add(issue))
                        {
                            issues.Add(issue);
                        }
                    }
                }
            }

            foreach (var issue in Issues)
            {
                Console.Error.WriteLine("forge-extension-host: " + issue);
            }

            return IpcEmpty.Instance;
        }
        finally
        {
            refreshGate.Release();
        }
    }

    /// <summary>Applies one discovered entry under its own gate: sync the record, replace the entry and bring its worker
    /// and tool registration in line with the result. Used for both the plugins root and the read-only built-in root.</summary>
    private async Task ApplyDiscoveredAsync(PluginEntry entry, CancellationToken ct)
    {
        var state = StateOf(entry.Id);
        await state.EnterAsync(ct).ConfigureAwait(false);
        try
        {
            SyncRecord(entry);
            PluginEntry? previous;
            lock (sync)
            {
                plugins.TryGetValue(entry.Id, out previous);
                plugins[entry.Id] = entry;
            }

            // The entry this scan replaced compiled from content that is no longer on disk; its cached image is dead
            // weight now unless the replacement kept the very same compilation.
            EvictCompilation(previous, entry);

            await ApplyLockedAsync(entry, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            entry.Issues.Add(new PluginIssue(entry.Id, PluginIssueKind.InvalidPackage, exception.Message, entry.Directory));
        }
        finally
        {
            state.Exit();
        }
    }

    /// <summary>Re-evaluates approval for one plugin and brings its worker and tool registration in line with the result,
    /// serialized against the plugin's executions and its other approval changes. A refresh also lifts an exhausted
    /// failure budget: a disabled slot and its published tools are dropped first, so the reload starts a fresh worker
    /// and registers its tools again. The caller holds the plugin's gate.</summary>
    private async Task ApplyLockedAsync(PluginEntry entry, CancellationToken ct)
    {
        var state = StateOf(entry.Id);
        if (state.IsExhausted)
        {
            await ForgetRegistrationAsync(entry.Id, ct).ConfigureAwait(false);
            await StopWorkerAsync(entry.Id).ConfigureAwait(false);
        }

        state.ResetFailures();
        await ApplyCoreAsync(entry, ct).ConfigureAwait(false);
    }

    private async Task ApplyCoreAsync(PluginEntry entry, CancellationToken ct)
    {
        var evaluation = await EvaluateAsync(entry, ct).ConfigureAwait(false);
        if (!evaluation.Decision.IsAllowed || !entry.HasContent)
        {
            await UnregisterAllAsync(entry.Id, ct).ConfigureAwait(false);
            await StopWorkerAsync(entry.Id).ConfigureAwait(false);
            return;
        }

        if (entry.IsWorkflow)
        {
            // Nothing to start and nothing to load: a workflow publishes its one tool and its declared permissions.
            await PublishWorkflowAsync(entry, ct).ConfigureAwait(false);
            return;
        }

        if (evaluation.Image is not { } image)
        {
            await UnregisterAllAsync(entry.Id, ct).ConfigureAwait(false);
            await StopWorkerAsync(entry.Id).ConfigureAwait(false);
            return;
        }

        WorkerLoadout loadout;
        try
        {
            var slot = GetWorker(entry);
            loadout = await slot
                .EnsureLoadedAsync(entry.Version, image, entry.Manifest.Permissions, ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HostOperationException or IpcTimeoutException or IpcConnectionClosedException or IOException)
        {
            await NoteLoadFailureAsync(entry, exception, ct).ConfigureAwait(false);
            return;
        }

        entry.Tools = loadout.Tools;
        entry.Contributions = loadout.Contributions;

        // The tool names of a C# plugin exist only once its worker loaded, so this is the first point at which a clash
        // with a tool another plugin publishes can be decided. It is refused before anything is sent to the main program:
        // the colliding tool set is never registered, so no window exists in which two same-named tools are live and a
        // model call could reach the wrong one. Unlike a load failure this refusal propagates to the caller: a commit
        // must roll back, and an approve must not leave the approval record it just wrote behind.
        if (FindToolCollision(entry.Id, [.. entry.Tools.Select(static tool => tool.Name)]) is { } collision)
        {
            await UnregisterAllAsync(entry.Id, ct).ConfigureAwait(false);
            await StopWorkerAsync(entry.Id).ConfigureAwait(false);
            throw new HostOperationException("invalid_extension", collision);
        }

        try
        {
            await PublishAsync(entry.Id, loadout, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HostOperationException or IpcTimeoutException or IpcConnectionClosedException or IOException)
        {
            await NoteLoadFailureAsync(entry, exception, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Records a load or publish failure on the entry, logs it, and stops the plugin, so a refused apply never leaves a
    /// running worker or a tool registration behind. The caller decides whether to return or throw afterwards.
    /// </summary>
    private async Task NoteLoadFailureAsync(PluginEntry entry, Exception exception, CancellationToken ct)
    {
        entry.Issues.Add(new PluginIssue(entry.Id, PluginIssueKind.LoadFailed, exception.Message, entry.Directory));
        Console.Error.WriteLine($"forge-extension-host: {entry.Id} ({PluginIssueKind.LoadFailed}): {exception.Message}");
        await UnregisterAllAsync(entry.Id, ct).ConfigureAwait(false);
        await StopWorkerAsync(entry.Id).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the plugin's approval candidate from the bytes on disk now. The image is re-hashed and all of its file
    /// digests are folded into the dependency hash, so an approval only holds for exactly the files a call would load:
    /// a replaced artifact, a replaced private dependency or an edited source all need a refresh and a new approval.
    /// </summary>
    private async Task<PluginEvaluation> EvaluateAsync(PluginEntry entry, CancellationToken ct)
    {
        if (!entry.HasContent)
        {
            var blocked = ApprovalDecision.Block($"plugin {entry.Id} {entry.Version} has no loadable content");
            entry.Decision = blocked;
            return new PluginEvaluation(blocked, null, entry.SourceHash, entry.DependencyHash);
        }

        PluginContent content;
        try
        {
            content = await PluginCatalog.SnapshotAsync(entry, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var unreadable = ApprovalDecision.Require(
                $"the content of {entry.Id} {entry.Version} could not be read: {exception.Message}");
            entry.Decision = unreadable;
            return new PluginEvaluation(unreadable, null, entry.SourceHash, entry.DependencyHash);
        }

        var decision = string.Equals(content.SourceHash, entry.SourceHash, StringComparison.Ordinal) &&
            !ManifestChangedOnDisk(entry)
            ? ApprovalEngine.Evaluate(
                new PluginRecord
                {
                    PluginId = entry.Id,
                    Version = entry.Version,
                    SourceHash = content.SourceHash,
                    DependencyHash = content.DependencyHash,
                    SdkVersion = entry.SdkVersion,
                },
                approvals)
            : ApprovalDecision.Require(
                $"the content or the manifest of {entry.Id} {entry.Version} changed on disk; refresh before running it");

        entry.Decision = decision;
        return new PluginEvaluation(decision, content.Image, content.SourceHash, content.DependencyHash);
    }

    /// <summary>
    /// Keeps the persisted record pointing at the content that is on disk now. A plugin the store does not know yet gets
    /// a <see cref="PluginStatus.Draft"/> record, which is how the main program learns the hashes it has to approve; an
    /// existing record keeps its status and <see cref="PluginRecord.ApprovedHash"/>, so a changed source or dependency
    /// hash makes the approval stop matching instead of silently re-approving it.
    /// </summary>
    private void SyncRecord(PluginEntry entry)
    {
        if (!entry.HasContent)
        {
            return;
        }

        var record = approvals.Get(entry.Id, entry.Version);
        if (record is null)
        {
            approvals.Upsert(new PluginRecord
            {
                PluginId = entry.Id,
                Version = entry.Version,
                SourceHash = entry.SourceHash,
                DependencyHash = entry.DependencyHash,
                SdkVersion = entry.SdkVersion,
                Status = PluginStatus.Draft,
                Origin = OriginOf(entry),
            });
            return;
        }

        if (record.Status is PluginStatus.Disabled or PluginStatus.Uninstalled ||
            (string.Equals(record.SourceHash, entry.SourceHash, StringComparison.Ordinal) &&
             string.Equals(record.DependencyHash, entry.DependencyHash, StringComparison.Ordinal) &&
             string.Equals(record.SdkVersion, entry.SdkVersion, StringComparison.Ordinal)))
        {
            return;
        }

        approvals.Upsert(record with
        {
            SourceHash = entry.SourceHash,
            DependencyHash = entry.DependencyHash,
            SdkVersion = entry.SdkVersion,
        });
    }

    /// <summary>Publishes the complete state of one plugin: the tool snapshot and the non-tool contribution set.</summary>
    private Task PublishAsync(string pluginId, WorkerLoadout loadout, CancellationToken ct) =>
        DeliverAsync(
            pluginId,
            loadout.Generation,
            new ToolsRegisterNotification(pluginId, loadout.Tools),
            new PluginContributionsNotification(pluginId, loadout.Contributions ?? new PluginContributionSet()),
            ct);

    /// <summary>
    /// Delivers one plugin's snapshot to the main program and records it only once the frame was written and flushed to the
    /// pipe.
    /// <para>
    /// A publication is what the main program knows about a plugin, so two things must hold. First, notifications of one
    /// plugin are serialized, so a later snapshot is never overtaken by an earlier one whose send completes late. Second,
    /// the dedup record is written <em>after</em> the send returns, so a cancelled or failed notification is not remembered
    /// as published: the next load, refresh or execution publishes it again instead of the metadata being lost for the
    /// lifetime of the host. The generation carried by the loadout identifies the snapshot: a notification from a load
    /// older than the last one sent is dropped rather than allowed to overwrite newer state.
    /// </para>
    /// <para>
    /// "Sent" here means what the IPC layer can offer: the transport wrote the whole frame and its flush completed. It is
    /// <em>not</em> an acknowledgement from the main program - the host never waits for one and never records a frame as
    /// understood, only as handed to the pipe. A frame whose write was cancelled half way leaves the stream untrustworthy,
    /// so the send helper retires the connection through the supervised shutdown instead of writing more frames.
    /// </para>
    /// <para>
    /// The send is bounded by its own deadline and does not ride the caller's token: cancelling the call between the load
    /// and the publish must not throw away metadata the main program has no other way to learn. While the host is stopping
    /// nothing is sent at all.
    /// </para>
    /// </summary>
    private async Task DeliverAsync(
        string pluginId,
        long generation,
        ToolsRegisterNotification tools,
        PluginContributionsNotification contributions,
        CancellationToken ct)
    {
        if (stop.IsStopping)
        {
            return;
        }

        var toolsBytes = IpcSerializer.Serialize(tools);
        var contributionsBytes = IpcSerializer.Serialize(contributions);

        var publication = PublicationOf(pluginId);
        await publication.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool sendTools;
            bool sendContributions;
            lock (sync)
            {
                // A snapshot older than the one already delivered is dropped: a delayed notification must never overwrite
                // newer state the main program already has.
                if (generation < publication.Generation)
                {
                    return;
                }

                sendTools = !SameBytes(toolsBytes, publication.Tools);
                sendContributions = !SameBytes(contributionsBytes, publication.Contributions);
                if (!sendTools && !sendContributions)
                {
                    publication.Generation = Math.Max(publication.Generation, generation);
                    return;
                }
            }

            if (mainPeer is not { } peer || stop.IsStopping)
            {
                return;
            }

            using var deadline = new CancellationTokenSource(PublicationSendWindow);
            if (sendTools &&
                await SendAsync(peer, ExtensionProtocol.ToolsRegister, tools, deadline.Token).ConfigureAwait(false))
            {
                lock (sync)
                {
                    if (generation >= publication.Generation)
                    {
                        publication.Tools = toolsBytes;
                        publication.Generation = generation;
                    }
                }
            }

            if (sendContributions &&
                await SendAsync(peer, ExtensionProtocol.ContributionsRegister, contributions, deadline.Token).ConfigureAwait(false))
            {
                lock (sync)
                {
                    if (generation >= publication.Generation)
                    {
                        publication.Contributions = contributionsBytes;
                        publication.Generation = generation;
                    }
                }
            }
        }
        finally
        {
            publication.Gate.Release();
        }
    }

    /// <summary>
    /// Withdraws everything the main program was told about one plugin. It is serialized with that plugin's publications and
    /// fences older ones off before anything is sent: the recorded generation is taken to the load the plugin is running
    /// now, so a notification computed from an <em>older</em> load than that is dropped instead of resurrecting a plugin
    /// that is being removed. A notification of exactly that current load is still sent - that is a plugin whose content is
    /// approved again and whose worker never stopped, and the approval gate, not the generation, decides whether it may
    /// run.
    /// <para>
    /// The recorded payloads are kept until their unregister was written and flushed: they are the pending-unregister
    /// tombstone. A transient write failure therefore leaves the plugin marked as still-known and the next revoke,
    /// removal or reset retries the unregister; it is never silently suppressed. The recorded generation is raised before
    /// the send, so a failed unregister still fences off publications computed from an older load.
    /// </para>
    /// </summary>
    private async Task UnregisterAllAsync(string pluginId, CancellationToken ct)
    {
        var state = StateOf(pluginId);
        var publication = PublicationOf(pluginId);
        await publication.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool hadTools;
            bool hadContributions;
            long fenced;
            lock (sync)
            {
                // The recorded payloads are the pending-unregister tombstone: they are what the main program was last told
                // about, so they stay here until their unregister has been written and flushed. A transient send failure
                // therefore leaves the tombstone in place and the next revoke/removal/reset retries it instead of the
                // unregister being suppressed for the rest of the host's life.
                hadTools = publication.Tools is not null;
                hadContributions = publication.Contributions is not null;

                // Publications of an older load than the one the plugin is running now are stale and must not resurrect it;
                // a publication of exactly the current load is a re-registration of content that is approved again, so it is
                // still allowed (the approval gate, not the generation, decides whether a plugin may run). The fence is
                // raised even when the send below fails: an older snapshot must never be published after this point.
                fenced = Math.Max(publication.Generation, state.CurrentLoadGeneration);
                publication.Generation = fenced;
            }

            if (mainPeer is not { } peer)
            {
                return;
            }

            using var deadline = new CancellationTokenSource(PublicationSendWindow);
            var payload = new ExtensionIdRequest(pluginId);
            if (hadTools && await SendAsync(peer, ExtensionProtocol.ToolsUnregister, payload, deadline.Token).ConfigureAwait(false))
            {
                lock (sync)
                {
                    // Only forget a payload this notification covered; a newer registration that completed meanwhile keeps
                    // its own recorded payload (it is serialized by the gate, so this is a defensive generation check, not a
                    // race the send can win).
                    if (publication.Generation == fenced)
                    {
                        publication.Tools = null;
                    }
                }
            }

            if (hadContributions &&
                await SendAsync(peer, ExtensionProtocol.ContributionsUnregister, payload, deadline.Token).ConfigureAwait(false))
            {
                lock (sync)
                {
                    if (publication.Generation == fenced)
                    {
                        publication.Contributions = null;
                    }
                }
            }
        }
        finally
        {
            publication.Gate.Release();
        }
    }

    /// <summary>Drops what the main program was told about a plugin's tools and contributions, so the next registration is
    /// sent even when the declarations are unchanged.</summary>
    private async Task ForgetRegistrationAsync(string pluginId, CancellationToken ct)
    {
        var publication = PublicationOf(pluginId);
        await publication.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (sync)
            {
                publication.Tools = null;
                publication.Contributions = null;
            }
        }
        finally
        {
            publication.Gate.Release();
        }
    }

    /// <summary>
    /// Re-publishes a plugin after its worker crashed and was restarted. A recovery runs outside the plugin gate, so it
    /// rechecks that the plugin is still discovered and still allowed to run: a recovery that finishes after a revoke, a
    /// removal or a failed re-evaluation must not put the tool snapshot back.
    /// </summary>
    private async Task RepublishAfterRecoveryAsync(string pluginId, WorkerLoadout loadout, CancellationToken ct)
    {
        PluginEntry? entry;
        lock (sync)
        {
            plugins.TryGetValue(pluginId, out entry);
        }

        if (entry is null || !entry.Decision.IsAllowed || !entry.HasContent)
        {
            return;
        }

        await PublishAsync(pluginId, loadout, ct).ConfigureAwait(false);
    }

    /// <summary>Whether a snapshot serializes to exactly the bytes last delivered.</summary>
    private static bool SameBytes(byte[] current, byte[]? delivered) =>
        delivered is not null && current.AsSpan().SequenceEqual(delivered);

    private Publication PublicationOf(string pluginId)
    {
        lock (sync)
        {
            if (!publications.TryGetValue(pluginId, out var publication))
            {
                publication = new Publication();
                publications[pluginId] = publication;
            }

            return publication;
        }
    }

    /// <summary>
    /// Writes one notification frame and returns <c>true</c> once the transport wrote and flushed it. <c>false</c> means
    /// the frame was not handed to the pipe completely, so the caller must not record it as published; the main program may
    /// or may not have seen a prefix, which is why a cancelled frame is treated as an unsafe connection.
    /// </summary>
    private async Task<bool> SendAsync<T>(IIpcPeer peer, string operation, T payload, CancellationToken ct)
    {
        if (Volatile.Read(ref connectionUnsafe) != 0)
        {
            return false;
        }

        try
        {
            await peer.NotifyAsync(operation, payload, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or IpcConnectionClosedException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            // The deadline cancelled the flush of a frame whose bytes may already be on the pipe. The stream can no longer
            // be trusted (a later frame could be read as part of the half-written one), so the host is retired through its
            // ordinary supervised shutdown instead of writing anything else. The peer is deliberately not stopped here:
            // this runs inside a request handler and awaiting the peer's own teardown from there could deadlock.
            RetireUnsafeConnection($"the {operation} notification was cancelled while its frame was being written");
            return false;
        }
    }

    /// <summary>True once a frame could not be written completely and the main-program connection can no longer be trusted;
    /// nothing else is sent on it.</summary>
    private bool ConnectionUnsafe => Volatile.Read(ref connectionUnsafe) != 0;

    /// <summary>
    /// Marks the main-program connection as unusable and lets the host's normal shutdown run. It only flips a flag and ends
    /// <c>RunAsync</c>'s wait: the teardown, the worker drain and the pipe close stay with <c>RunAsync</c>, which is not the
    /// handler that noticed the problem. That is what keeps a failed frame write from stopping the peer inside its own
    /// dispatch and deadlocking on itself.
    /// </summary>
    private void RetireUnsafeConnection(string reason)
    {
        if (Interlocked.Exchange(ref connectionUnsafe, 1) != 0)
        {
            return;
        }

        HostCleanupReport.Diagnose($"{reason}; the main-program connection was retired because it can no longer be trusted");
        stopped.TrySetResult();
    }

    /// <summary>
    /// Stops one plugin's worker and kills its process tree. The slot leaves the registry and its disposal is registered
    /// as a retirement <em>under the same lock</em>, so a shutdown that snapshots the registry can never miss a slot that a
    /// revoke, a refresh or a failed load already removed: the retirement set is awaited by the shutdown and only leaves it
    /// once the process is gone.
    /// </summary>
    private Task StopWorkerAsync(string pluginId)
    {
        WorkerSlot? slot;
        Task retiringSlot;
        lock (sync)
        {
            workers.Remove(pluginId, out slot);
            if (slot is null)
            {
                return Task.CompletedTask;
            }

            retiringSlot = slot.DisposeAsync().AsTask();
            if (!retiringSlot.IsCompleted)
            {
                retiring.Add(retiringSlot);
                _ = retiringSlot.ContinueWith(
                    static (finished, state) =>
                    {
                        var host = (ExtensionHost)state!;
                        lock (host.sync)
                        {
                            host.retiring.Remove(finished);
                        }
                    },
                    this,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        return retiringSlot;
    }

    /// <summary>
    /// Raises the shutdown fence and returns the single drain every shutdown caller awaits. The fence is set and the task is
    /// created under the registry lock, so a path that checks the fence under that lock either sees it or finished
    /// registering its worker before the snapshot; and because only the first caller creates the task, a <c>DisposeAsync</c>
    /// that races <see cref="RunAsync"/>'s own teardown waits for that same drain instead of returning while the other side
    /// is still killing workers.
    /// </summary>
    private Task BeginShutdown()
    {
        lock (sync)
        {
            stop.Begin();

            // Queued plugin waits are over once stopping is declared; dropping their edges here keeps a stale edge from
            // refusing a call during the drain. The graph's lock is only ever taken after this one, never before it.
            waits.Clear();
            return shutdown ??= ShutdownAsync();
        }
    }

    /// <summary>
    /// Drains everything the host owns, in the documented order: snapshot, kill the workers, wait for the retirements that
    /// were already in progress, then the script pool (which kills leased and idle script workers and leaves nothing
    /// behind). No lock is held across an await.
    /// </summary>
    private async Task ShutdownAsync()
    {
        await DrainWorkersAsync().ConfigureAwait(false);

        // Cancels queued script calls (no executor is started for them) and kills every executor process tree.
        await scriptExecutors.DisposeAsync().ConfigureAwait(false);

        // Kills every terminal's process tree. This sends nothing: the connection ending is what tells the main program
        // that its terminals are gone, and a terminal that cannot be verified as gone is recorded in the cleanup report.
        await terminals.DisposeAsync().ConfigureAwait(false);
    }

    private async Task DrainWorkersAsync()
    {
        WorkerSlot[] slots;
        lock (sync)
        {
            slots = [.. workers.Values];
            workers.Clear();
            publications.Clear();
        }

        foreach (var slot in slots)
        {
            try
            {
                await slot.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                cleanup.Record($"the worker of plugin '{slot.PluginId}' could not be stopped cleanly", exception);
            }
        }

        await AwaitRetirementsAsync(ShutdownRetireWindow).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits (bounded) until every slot disposal that is still running has finished, so a shutdown that raced a revoke, a
    /// refresh or a failed load does not return while that path is still killing a worker.
    /// </summary>
    private async Task AwaitRetirementsAsync(TimeSpan bound)
    {
        var remaining = bound;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            Task[] pending;
            lock (sync)
            {
                pending = [.. retiring];
            }

            if (pending.Length == 0)
            {
                return;
            }

            var left = remaining - elapsed.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                cleanup.Record(
                    $"{pending.Length} worker stop(s) did not finish within the {bound.TotalSeconds:0} s shutdown window; "
                    + "the host cannot verify that those process trees are gone");
                return;
            }

            // WaitAsync instead of WhenAny + Task.Delay: the timer is gone as soon as the wait ends, so a window the
            // retirements outlive leaves no timer running. A retirement that settles by failing is observed here rather
            // than left unwatched; the drain's report stays the caller's.
            try
            {
                await Task.WhenAll(pending).WaitAsync(left).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The window ran out; the report above already says what could not be verified.
            }
            catch (Exception)
            {
                // A retirement failed on its own; its process bookkeeping is not this wait's business.
            }
        }
    }

    /// <summary>Releases the approval store exactly once, and only after the drains and the pipe teardown, so no handler
    /// observes a disposed store.</summary>
    private void ReleaseResources()
    {
        if (Interlocked.Exchange(ref released, 1) != 0)
        {
            return;
        }

        approvals.Dispose();
        manifestIoLock.Dispose();
    }

    /// <summary>Bound on waiting for the executions a revoke just killed to unwind before it returns.</summary>
    private static readonly TimeSpan RevokeDrainWindow = TimeSpan.FromSeconds(10);

    /// <summary>Bound on one publication notification; a send is never unbounded and never rides a caller's token.</summary>
    private static readonly TimeSpan PublicationSendWindow = TimeSpan.FromSeconds(15);

    /// <summary>Bound on waiting for slot disposals that a revoke, a refresh or a failed load started earlier.</summary>
    private static readonly TimeSpan ShutdownRetireWindow = TimeSpan.FromSeconds(30);

    /// <summary>Bound on waiting for the main-program pipe to close once <see cref="DisposeAsync"/> began the shutdown.</summary>
    private static readonly TimeSpan ConnectionCloseWindow = TimeSpan.FromSeconds(30);

    private WorkerSlot GetWorker(PluginEntry entry)
    {
        var pluginId = entry.Id;
        lock (sync)
        {
            // After shutdown this must fail instead of recreating a slot the shutdown snapshot already passed.
            stop.ThrowIfStopping($"a worker for plugin '{pluginId}'");
            if (workers.TryGetValue(pluginId, out var existing))
            {
                return existing;
            }

            var slot = new WorkerSlot(pluginId, options, StateOf(pluginId), ForwardToolCallAsync, stop, waits, cleanup)
            {
                Reloaded = (loadout, token) => RepublishAfterRecoveryAsync(pluginId, loadout, token),
                Problem = problem => ReportProblemAsync(problem.PluginId, problem.Code, problem.Message, problem.Count),
            };
            workers[pluginId] = slot;
            return slot;
        }
    }

    /// <summary>The per-plugin state the host keeps for the whole run of the host. It is never discarded, so the gate a
    /// request is waiting on stays the same one every approval change and every refresh takes for that plugin id.</summary>
    private PluginState StateOf(string pluginId)
    {
        lock (sync)
        {
            if (!states.TryGetValue(pluginId, out var state))
            {
                state = new PluginState();
                states[pluginId] = state;
            }

            return state;
        }
    }

    private static void RequireAllowed(PluginEntry entry, ApprovalDecision decision)
    {
        if (!decision.IsAllowed)
        {
            throw new HostOperationException(
                "plugin_not_approved",
                $"Plugin '{entry.Id}' {entry.Version} must not run: {decision.Reason}.");
        }
    }

    private static PluginRecord Candidate(PluginEntry entry, PluginEvaluation evaluation) => new()
    {
        PluginId = entry.Id,
        Version = entry.Version,
        SourceHash = evaluation.SourceHash,
        DependencyHash = evaluation.DependencyHash,
        SdkVersion = entry.SdkVersion,
    };

    /// <summary>
    /// Relays one bound <c>host.tool_call</c> to the main program, which owns permission checks and auditing. The payload
    /// is a <see cref="HostToolCallForward"/> built from the host's own run table; the main program accepts it only when
    /// the run id is in its pending table and the plugin identity matches.
    /// </summary>
    private Task<ToolResult> ForwardToolCallAsync(HostToolCallForward payload, CancellationToken ct)
    {
        if (mainPeer is not { } peer || peer.IsClosed || ConnectionUnsafe)
        {
            throw new HostOperationException("main_disconnected", "The main program is not connected.");
        }

        return peer.RequestAsync<HostToolCallForward, ToolResult>(ExtensionProtocol.HostToolCall, payload, ct);
    }

    private PluginEntry? Find(string pluginId)
    {
        lock (sync)
        {
            return plugins.TryGetValue(pluginId, out var entry) ? entry : null;
        }
    }

    /// <summary>
    /// Resolves the entry a request must use once it holds the plugin's gate: a refresh that replaced or removed the
    /// plugin while the request was waiting invalidates the entry it captured before the gate, so the request fails
    /// instead of running bytes nobody approved any more.
    /// </summary>
    private PluginEntry Current(PluginEntry captured)
    {
        var current = Find(captured.Id);
        if (current is null)
        {
            throw new HostOperationException(
                "unknown_plugin",
                $"Plugin '{captured.Id}' was removed by a refresh; the request was dropped.");
        }

        if (!ReferenceEquals(current, captured))
        {
            throw new HostOperationException(
                "plugin_changed",
                $"Plugin '{captured.Id}' was replaced by a refresh ('{captured.Version}' -> '{current.Version}'); the request was dropped.");
        }

        return current;
    }

    private string[] KnownPluginIds()
    {
        lock (sync)
        {
            return [.. plugins.Keys];
        }
    }

    private static bool ContainsCommand(IReadOnlyList<CommandDeclaration> commands, string name)
    {
        for (var i = 0; i < commands.Count; i++)
        {
            if (string.Equals(commands[i].Name, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsPrompt(IReadOnlyList<PromptContributorDeclaration> prompts, string id)
    {
        for (var i = 0; i < prompts.Count; i++)
        {
            if (string.Equals(prompts[i].Id, id, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Contains(IReadOnlyList<ToolDeclaration> tools, string name)
    {
        for (var i = 0; i < tools.Count; i++)
        {
            if (string.Equals(tools[i].Name, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private async Task RespondErrorAsync(IIpcPeer peer, long requestId, string code, string message)
    {
        if (ConnectionUnsafe)
        {
            return;
        }

        try
        {
            await peer.RespondErrorAsync(requestId, new IpcError(code, message), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or IpcConnectionClosedException)
        {
            // The peer connection is failing; its close is the failure channel back to the main program.
        }
    }
}
