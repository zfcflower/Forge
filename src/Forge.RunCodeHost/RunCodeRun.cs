using Forge.Abstractions;
using Forge.Worker.Contracts;

namespace Forge.RunCodeHost;

/// <summary>
/// One <c>run_code</c> execution: the trusted context a callback is matched against, the run's ledger and file-version
/// ledger, its concurrency gate, cancellation lifetime and abandonment drain.
/// </summary>
internal sealed class RunCodeRun
{
    private readonly CancellationTokenSource lifetime;
    private readonly Lock state = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int ended;
    private int leases;
    private bool ending;
    private bool disposed;
    private ToolContext? readInsideContext;
    private ToolContext? writeInsideContext;

    internal RunCodeRun(
        string runId,
        string rootRunId,
        IReadOnlyList<string> ancestors,
        ToolContext context,
        int depth,
        IToolRegistry registry,
        int maxConcurrency,
        int maxInnerResultBytes,
        CancellationTokenSource lifetime)
    {
        RunId = runId;
        RootRunId = rootRunId;
        Context = context;
        Depth = depth;
        Registry = registry;
        Ledger = new RunLedger();
        FileVersions = context.FileVersions is { } agentVersions ? new ScriptFileVersions(agentVersions) : null;
        Gate = new SemaphoreSlim(Math.Max(1, maxConcurrency), Math.Max(1, maxConcurrency));
        MaxInnerResultBytes = Math.Max(1, maxInnerResultBytes);
        this.lifetime = lifetime;
        Token = lifetime.Token;

        var chain = new string[ancestors.Count + 1];
        for (var index = 0; index < ancestors.Count; index++)
        {
            chain[index] = ancestors[index];
        }

        chain[^1] = RunCodeService.RunCodeIdentity;
        Chain = chain;
        TrustedCall = new RunCodeService.TrustedCall(runId, chain, depth + 1);
        CallerContext = ExecutionContext.Capture();
        WorkerContext = new WorkerCallContext
        {
            RunId = runId,
            SessionId = context.SessionId,
            WorkingDirectory = context.WorkingDirectory,
            Depth = depth,
            PluginChain = ancestors,
            RootRunId = rootRunId,
        };
    }

    internal string RunId { get; }

    /// <summary>Identity of the top-level invocation this run belongs to.</summary>
    internal string RootRunId { get; }

    /// <summary>The complete trusted chain, this execution included.</summary>
    internal IReadOnlyList<string> Chain { get; }

    /// <summary>Pre-built ambient trusted-call record shared by every inner call of this run.</summary>
    internal RunCodeService.TrustedCall TrustedCall { get; }

    /// <summary>The calling agent's ambient execution context (e.g. <c>AgentScope.Current</c>), restored for inner calls.</summary>
    internal ExecutionContext? CallerContext { get; }

    /// <summary>The trusted context the run was started with (session, working directory, depth).</summary>
    internal ToolContext Context { get; }

    internal int Depth { get; }

    internal RunLedger Ledger { get; }

    internal ScriptFileVersions? FileVersions { get; }

    internal IToolRegistry Registry { get; }

    internal SemaphoreSlim Gate { get; }

    internal int MaxInnerResultBytes { get; }

    internal CancellationToken Token { get; }

    internal WorkerCallContext WorkerContext { get; }

    /// <summary>The script's wall-clock budget, which pauses while an approval card waits.</summary>
    internal RunBudget? Budget { get; private set; }

    internal bool IsActive => Volatile.Read(ref ended) == 0 && !Token.IsCancellationRequested;

    /// <summary>Completes once the run ended and no callback of it is in flight any more.</summary>
    internal Task Drained => drained.Task;

    internal RunBudget AttachBudget(TimeSpan budget, TimeProvider timeProvider)
    {
        var attached = new RunBudget(budget, Token, timeProvider: timeProvider);
        Budget = attached;
        return attached;
    }

    internal ToolContext ChildContextFor(string toolName, ToolSideEffect toolSideEffect, ToolCallScope scope)
    {
        var writes = toolSideEffect != ToolSideEffect.ReadOnly;
        var isCancel = string.Equals(toolName, "cancel", StringComparison.Ordinal);
        if (scope != ToolCallScope.OutsideWorkspace && !isCancel)
        {
            return writes
                ? writeInsideContext ??= BuildChildContext(writes: true, outOfWorkspace: false, keepBackgroundJobs: false)
                : readInsideContext ??= BuildChildContext(writes: false, outOfWorkspace: false, keepBackgroundJobs: false);
        }

        return BuildChildContext(writes, outOfWorkspace: scope == ToolCallScope.OutsideWorkspace, keepBackgroundJobs: isCancel);
    }

    private ToolContext BuildChildContext(bool writes, bool outOfWorkspace, bool keepBackgroundJobs) => Context with
    {
        AgentDepth = Depth,
        InnerCalls = null,
        BackgroundJobs = keepBackgroundJobs ? Context.BackgroundJobs : null,
        OutOfWorkspaceAllowed = outOfWorkspace,
        FileVersions = FileVersions?.For(writes ? ToolSideEffect.Write : ToolSideEffect.ReadOnly),
    };

    /// <summary>Takes one in-flight lease for a callback; false once the run ended.</summary>
    internal bool TryLease()
    {
        lock (state)
        {
            if (disposed || Volatile.Read(ref ended) != 0)
            {
                return false;
            }

            leases++;
            return true;
        }
    }

    /// <summary>Returns a lease; the last callback after <see cref="End"/> releases the resources and signals drain.</summary>
    internal void ReleaseLease()
    {
        var releaseResources = false;
        var signal = false;
        lock (state)
        {
            if (leases > 0)
            {
                leases--;
            }

            if (Volatile.Read(ref ended) != 0 && !ending && leases == 0)
            {
                if (!disposed)
                {
                    disposed = true;
                    releaseResources = true;
                }

                signal = true;
            }
        }

        if (releaseResources)
        {
            DisposeResources();
        }

        if (signal)
        {
            drained.TrySetResult();
        }
    }

    /// <summary>Marks the run over: later callbacks are refused and in-flight children are cancelled.</summary>
    internal void End()
    {
        var releaseResources = false;
        var signal = false;
        lock (state)
        {
            if (Volatile.Read(ref ended) != 0)
            {
                return;
            }

            Volatile.Write(ref ended, 1);
            ending = true;
        }

        try
        {
            lifetime.Cancel();
        }
        finally
        {
            lock (state)
            {
                ending = false;
                if (leases == 0)
                {
                    if (!disposed)
                    {
                        disposed = true;
                        releaseResources = true;
                    }

                    signal = true;
                }
            }

            if (releaseResources)
            {
                DisposeResources();
            }

            if (signal)
            {
                drained.TrySetResult();
            }
        }
    }

    private void DisposeResources()
    {
        CallerContext?.Dispose();
        Budget?.Dispose();
        lifetime.Dispose();
        Gate.Dispose();
    }
}
