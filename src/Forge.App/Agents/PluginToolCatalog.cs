using System.Security.Cryptography;
using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.App.Approval;
using Forge.PluginRuntime;
using Forge.Worker.Contracts;
using Forge.WorkerHost;

namespace Forge.App.Agents;

/// <summary>Counts the app's installed extensions and the tools and commands they currently declare.</summary>
internal sealed record ExtensionInventory(int PluginCount, int ToolCount, int CommandCount);

/// <summary>
/// The app-side tool surface over <see cref="PluginRuntimeService"/>: a cached snapshot of the runnable declarative
/// plugin tools, deterministic order by <c>(PluginId, ToolName)</c>, refreshed after every plugin mutation. Each tool
/// proxies one declared plugin tool; inner host tool calls made by that plugin are resolved and approved through the
/// session's own scope.
/// </summary>
internal sealed class PluginToolCatalog : IDisposable
{
    private const int MaxCallChain = 8;
    private const int MaxConcurrentCallbacks = 8;

    private readonly PluginRuntimeService runtime;
    private readonly SessionToolCallRouter router;
    private readonly Func<int> innerResultBytes;
    private readonly IToolGuard? toolGuard;
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Lock runsGate = new();
    private readonly Dictionary<string, PluginRun> runs = new(StringComparer.Ordinal);
    private readonly AsyncLocal<TrustedCall?> trustedCall = new();
    private readonly Task initialRefresh;
    private IReadOnlyList<ITool> tools = [];
    private ExtensionInventory? inventory;
    private long nextCallId;
    private int disposed;
    private int gateDisposed;
    private int activeRefreshes;

    public PluginToolCatalog(PluginRuntimeService runtime, SessionToolCallRouter router, Func<int> innerResultBytes, IToolGuard? toolGuard = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(innerResultBytes);
        this.runtime = runtime;
        this.router = router;
        this.innerResultBytes = innerResultBytes;
        this.toolGuard = toolGuard;
        initialRefresh = RefreshAsync(CancellationToken.None);
    }

    public IReadOnlyList<ITool> Tools => Volatile.Read(ref tools);

    public event Action? Changed;

    public Task WaitForReadyAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref activeRefreshes);
        if (Volatile.Read(ref disposed) != 0)
        {
            ReleaseActiveRefresh();
            return Task.CompletedTask;
        }

        return WaitForReadyCoreAsync(ct);

        async Task WaitForReadyCoreAsync(CancellationToken token)
        {
            try
            {
                await initialRefresh.WaitAsync(token).ConfigureAwait(false);
            }
            finally
            {
                ReleaseActiveRefresh();
            }
        }
    }

    private void ReleaseActiveRefresh()
    {
        if (Interlocked.Decrement(ref activeRefreshes) == 0 && Volatile.Read(ref disposed) != 0 && Interlocked.Exchange(ref gateDisposed, 1) == 0)
        {
            refreshGate.Dispose();
            lifetime.Dispose();
        }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref activeRefreshes);
        try
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            await refreshGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref disposed) != 0)
                {
                    return;
                }

                PluginCatalogSnapshot snapshot;
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
                    snapshot = await runtime.ReadCatalogAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (Volatile.Read(ref disposed) != 0)
                {
                    return;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn("plugin.tools", "the plugin tool list could not be read; keeping the previous snapshot", exception);
                    return;
                }

                var descriptors = snapshot.Tools;
                var nextInventory = new ExtensionInventory(snapshot.PluginCount, descriptors.Count, snapshot.CommandCount);
                var current = Volatile.Read(ref tools);
                if (SameDescriptors(current, descriptors))
                {
                    Volatile.Write(ref inventory, nextInventory);
                    return;
                }

                var proxies = new ITool[descriptors.Count];
                for (var index = 0; index < descriptors.Count; index++)
                {
                    proxies[index] = new PluginToolProxy(this, descriptors[index]);
                }

                if (Volatile.Read(ref disposed) != 0)
                {
                    return;
                }

                Volatile.Write(ref tools, proxies);
                Volatile.Write(ref inventory, new ExtensionInventory(snapshot.PluginCount, proxies.Length, snapshot.CommandCount));
                RaiseChanged();
            }
            finally
            {
                refreshGate.Release();
            }
        }
        finally
        {
            ReleaseActiveRefresh();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        lifetime.Cancel();
        if (Volatile.Read(ref activeRefreshes) == 0 && Interlocked.Exchange(ref gateDisposed, 1) == 0)
        {
            refreshGate.Dispose();
            lifetime.Dispose();
        }
    }

    private void RaiseChanged()
    {
        var handler = Changed;
        if (handler is null)
        {
            return;
        }

        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((Action)subscriber)();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("plugin.tools", "a plugin-surface subscriber failed", exception);
            }
        }
    }

    public async Task<ExtensionInventory?> ReadInventoryAsync(CancellationToken ct)
    {
        try
        {
            await WaitForReadyAsync(ct).ConfigureAwait(false);
            return Volatile.Read(ref inventory);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("plugin.inventory", "the plugin inventory could not be read", exception);
            return null;
        }
    }

    internal async ValueTask<ToolResult> InvokeAsync(
        PluginToolDescriptor descriptor,
        ToolCall call,
        ToolContext context,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();
        var pluginId = descriptor.PluginId;
        var toolName = descriptor.Tool.Name;

        if (!TryGetCallOrigin(context.AgentDepth, ct, out var origin, out var originProblem))
        {
            return new ToolResult($"'{toolName}' of plugin '{pluginId}' was not run: {originProblem}", IsError: true);
        }

        var effectiveContext = origin.ParentContext ?? context;
        if (!IsFullyQualified(effectiveContext.WorkingDirectory))
        {
            var problem = WorkingDirectoryProblem(effectiveContext);
            return new ToolResult($"'{toolName}' of plugin '{pluginId}' was not run: {problem}", IsError: true);
        }

        if (TryFindCycle(origin.Ancestors, pluginId, out var cycleProblem))
        {
            return new ToolResult($"'{toolName}' of plugin '{pluginId}' was not run: {cycleProblem}", IsError: true);
        }

        if (!TryBeginRun(pluginId, origin, effectiveContext, out var run))
        {
            return new ToolResult($"'{toolName}' of plugin '{pluginId}' was not run: the plugin runtime is not available.", IsError: true);
        }

        try
        {
            var request = new ExecutePluginToolRequest
            {
                ToolName = toolName,
                ArgumentsJson = call.ArgumentsJson,
                Context = run.WorkerContext,
                TimeoutMilliseconds = PluginRuntimeService.DefaultTimeoutMilliseconds,
            };
            try
            {
                var response = await runtime
                    .InvokeToolAsync(pluginId, request, HandleHostToolCallAsync, run.Token)
                    .ConfigureAwait(false);
                return new ToolResult(response.Content ?? string.Empty, response.IsError);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || run.Token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is PluginRuntimeException or WorkerHostException)
            {
                ForgeLog.Warn("plugin.tool", $"plugin tool '{pluginId}:{toolName}' failed", exception);
                return new ToolResult($"The plugin could not run '{toolName}': {exception.Message}", IsError: true);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Report("plugin.tool", exception);
                return new ToolResult($"The plugin failed running '{toolName}': {exception.Message}", IsError: true);
            }
        }
        finally
        {
            EndRun(run);
        }
    }

    private async Task<ToolCallResponse> HandleHostToolCallAsync(
        ToolCallRequest call,
        WorkerCallContext context,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(call.RunId))
        {
            return Refused("The host.tool_call request carries a blank run id; it was refused.");
        }

        if (string.IsNullOrWhiteSpace(call.ToolName))
        {
            return Refused("The host.tool_call request has no tool name.");
        }

        if (string.Equals(call.ToolName, ToolCatalog.RunCode, StringComparison.Ordinal))
        {
            return Refused(
                "run_code cannot be invoked from inside another extension invocation (a plugin callback or a script); call the underlying tools directly.");
        }

        if (!TryGetActiveRun(call.RunId, out var run, out var problem))
        {
            return Refused(problem);
        }

        if (!ReferenceEquals(context, run.WorkerContext) ||
            !string.Equals(context.RunId, run.RunId, StringComparison.Ordinal))
        {
            return Refused("The call is not bound to the active execution; it was refused.");
        }

        var argumentsJson = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson;
        var tool = router.Resolve(run.Context.SessionId, call.ToolName);
        if (tool is null)
        {
            return Refused($"Unknown tool '{call.ToolName}'.");
        }

        var toolCall = new ToolCall($"hostcall-{Interlocked.Increment(ref nextCallId)}", call.ToolName, argumentsJson);
        var sideEffect = IToolSideEffectResolver.Of(tool, toolCall);
        var scope = sideEffect == ToolSideEffect.ReadOnly
            ? ToolCallScope.InsideWorkspace
            : ToolScopes.Of(tool, toolCall, run.Context.WorkingDirectory);
        var guardRequest = new ToolGuardRequest(
            call.ToolName,
            argumentsJson,
            sideEffect,
            run.Context.WorkingDirectory,
            run.Context.SessionId,
            run.Context.AgentDepth);

        if (!run.TryLease())
        {
            return Refused("The execution that made this call already ended; the call was refused.");
        }

        try
        {
            using var linked = token.CanBeCanceled && token != run.Token
                ? CancellationTokenSource.CreateLinkedTokenSource(token, run.Token)
                : null;
            var callToken = linked?.Token ?? run.Token;
            try
            {
                await run.Gate.WaitAsync(callToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Refused("the run ended before this call started");
            }

            try
            {
                if (!run.IsActive)
                {
                    return Refused("The execution that made this call already ended; the call was refused.");
                }

                if (toolGuard is { } guard)
                {
                    var before = await guard.BeforeCallAsync(guardRequest, callToken).ConfigureAwait(false);
                    if (!before.Allow)
                    {
                        return Refused(before.Reason ?? "The verification guard denied this tool call.");
                    }
                }

                ApprovalDecision decision;
                try
                {
                    decision = await router.ApproveAsync(
                            run.Context.SessionId,
                            new ApprovalRequest(
                                call.ToolName,
                                argumentsJson,
                                sideEffect,
                                run.Context.WorkingDirectory,
                                scope),
                            callToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (callToken.IsCancellationRequested)
                {
                    return Refused("the run ended while this call waited for approval");
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn("plugin.approval", $"the approval path failed for '{call.ToolName}'", exception);
                    return Refused($"'{call.ToolName}' was not run: the approval path failed: {exception.Message}");
                }

                if (decision != ApprovalDecision.Allow)
                {
                    return Refused($"The main program denied '{call.ToolName}'.");
                }

                if (!run.IsActive || callToken.IsCancellationRequested)
                {
                    return Refused("The execution that made this call already ended; the call was refused.");
                }

                var childContext = run.ChildContextFor(tool.SideEffect, scope);
                var previous = trustedCall.Value;
                trustedCall.Value = new TrustedCall(run.RunId, run.Chain, childContext.AgentDepth);
                ToolResult result;
                try
                {
                    result = await tool.InvokeAsync(toolCall, childContext, callToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (callToken.IsCancellationRequested)
                {
                    return Refused("the run ended while this call was running");
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn("plugin.tool_call", $"the inner tool '{call.ToolName}' failed", exception);
                    return new ToolCallResponse
                    {
                        Content = Truncate(
                            $"{exception.GetType().Name}: {exception.Message}", Math.Max(1, innerResultBytes()), "tool result"),
                        IsError = true,
                    };
                }
                finally
                {
                    trustedCall.Value = previous;
                }

                var content = result.Content ?? string.Empty;
                var isError = result.IsError;
                if (toolGuard is { } afterGuard)
                {
                    var after = await afterGuard.AfterCallAsync(guardRequest, callToken).ConfigureAwait(false);
                    if (!after.Allow)
                    {
                        var reason = after.Reason ?? "The verification guard rejected this tool call.";
                        content = content.Length == 0 ? reason : content + "\n\n" + reason;
                        isError = true;
                    }
                }

                return new ToolCallResponse
                {
                    Content = Truncate(content, Math.Max(1, innerResultBytes()), "tool result"),
                    IsError = isError,
                };
            }
            finally
            {
                run.Gate.Release();
            }
        }
        finally
        {
            run.ReleaseLease();
        }
    }

    private bool TryGetCallOrigin(int topLevelDepth, CancellationToken ct, out CallOrigin origin, out string problem)
    {
        origin = default;
        problem = string.Empty;
        if (trustedCall.Value is not { } parent)
        {
            origin = new CallOrigin([], Math.Max(0, topLevelDepth), ParentContext: null, RootRunId: null, ct);
            return true;
        }

        if (!TryGetActiveRun(parent.RunId, out var parentRun, out problem))
        {
            return false;
        }

        if (parent.Chain.Count >= MaxCallChain)
        {
            problem = $"The plugin call chain already has {parent.Chain.Count} links; the limit is {MaxCallChain}.";
            return false;
        }

        origin = new CallOrigin(
            parent.Chain,
            parent.ChildDepth,
            parentRun.Context,
            parentRun.RootRunId,
            parentRun.Token);
        return true;
    }

    private bool TryBeginRun(string pluginId, in CallOrigin origin, ToolContext context, out PluginRun run)
    {
        run = null!;
        if (Volatile.Read(ref disposed) != 0)
        {
            return false;
        }

        CancellationTokenSource lifetime;
        try
        {
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(origin.Token);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        lock (runsGate)
        {
            string runId;
            do
            {
                runId = RandomNumberGenerator.GetHexString(32);
            }
            while (runs.ContainsKey(runId));

            var chain = new string[origin.Ancestors.Count + 1];
            for (var index = 0; index < origin.Ancestors.Count; index++)
            {
                chain[index] = origin.Ancestors[index];
            }

            chain[^1] = pluginId;
            run = new PluginRun(
                runId,
                origin.RootRunId ?? runId,
                pluginId,
                chain,
                context,
                origin.Depth,
                lifetime);
            runs.Add(runId, run);
            return true;
        }
    }

    private void EndRun(PluginRun run)
    {
        lock (runsGate)
        {
            if (runs.TryGetValue(run.RunId, out var stored) && ReferenceEquals(stored, run))
            {
                runs.Remove(run.RunId);
            }
        }

        run.End();
        run.ReleaseLease();
    }

    private bool TryGetActiveRun(string runId, out PluginRun run, out string problem)
    {
        problem = string.Empty;
        PluginRun? found;
        lock (runsGate)
        {
            runs.TryGetValue(runId, out found);
        }

        if (found is null)
        {
            problem = "The call is not part of an execution that is in flight; it was refused.";
            run = null!;
            return false;
        }

        if (!found.IsActive)
        {
            problem = "The execution that made this call already ended; the call was refused.";
            run = null!;
            return false;
        }

        run = found;
        return true;
    }

    private static bool TryFindCycle(IReadOnlyList<string> ancestors, string pluginId, out string problem)
    {
        foreach (var ancestor in ancestors)
        {
            if (string.Equals(ancestor, pluginId, StringComparison.Ordinal))
            {
                problem = $"Plugin '{pluginId}' is already on the call chain; a plugin may not be called recursively.";
                return true;
            }
        }

        problem = string.Empty;
        return false;
    }

    private static bool IsFullyQualified(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path);

    private static string WorkingDirectoryProblem(ToolContext context) =>
        string.IsNullOrWhiteSpace(context.WorkingDirectory)
            ? "the working directory is blank; it is not a fully qualified path"
            : $"the working directory '{context.WorkingDirectory}' is not a fully qualified path";

    private static ToolCallResponse Refused(string content) => new() { Content = content, IsError = true };

    private static string Truncate(string text, int maxBytes, string what)
    {
        var totalBytes = OutputText.ByteCount(text);
        if (totalBytes <= maxBytes)
        {
            return text;
        }

        var end = OutputText.PrefixWithinBytes(text.AsSpan(), maxBytes, out var keptBytes);
        return string.Concat(
            text.AsSpan(0, end),
            "\n",
            HarnessMarkers.FactJoin(
                what + " truncated",
                "kept " + keptBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " of "
                + totalBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " bytes"));
    }

    private static bool SameDescriptors(IReadOnlyList<ITool> current, IReadOnlyList<PluginToolDescriptor> descriptors)
    {
        if (current.Count != descriptors.Count)
        {
            return false;
        }

        for (var index = 0; index < descriptors.Count; index++)
        {
            if (current[index] is not PluginToolProxy proxy || !SameDescriptor(proxy.Descriptor, descriptors[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameDescriptor(PluginToolDescriptor left, PluginToolDescriptor right) =>
        string.Equals(left.PluginId, right.PluginId, StringComparison.Ordinal) &&
        string.Equals(left.Version, right.Version, StringComparison.Ordinal) &&
        string.Equals(left.Tool.Name, right.Tool.Name, StringComparison.Ordinal) &&
        string.Equals(left.Tool.Description, right.Tool.Description, StringComparison.Ordinal) &&
        string.Equals(left.Tool.InputSchemaJson, right.Tool.InputSchemaJson, StringComparison.Ordinal) &&
        left.Tool.SideEffect == right.Tool.SideEffect;

    private readonly record struct CallOrigin(
        IReadOnlyList<string> Ancestors,
        int Depth,
        ToolContext? ParentContext,
        string? RootRunId,
        CancellationToken Token);

    private readonly record struct TrustedCall(string RunId, IReadOnlyList<string> Chain, int ChildDepth);

    private sealed class PluginRun
    {
        private readonly CancellationTokenSource lifetime;
        private readonly Lock state = new();
        private int ended;
        private int leases = 1;
        private bool disposed;
        private ToolContext? readInsideContext;
        private ToolContext? writeInsideContext;

        internal PluginRun(
            string runId,
            string rootRunId,
            string pluginId,
            IReadOnlyList<string> chain,
            ToolContext context,
            int depth,
            CancellationTokenSource lifetime)
        {
            RunId = runId;
            RootRunId = rootRunId;
            PluginId = pluginId;
            Chain = chain;
            Context = context;
            Depth = depth;
            this.lifetime = lifetime;
            Token = lifetime.Token;
            Gate = new SemaphoreSlim(MaxConcurrentCallbacks, MaxConcurrentCallbacks);
            WorkerContext = new WorkerCallContext
            {
                RunId = runId,
                SessionId = context.SessionId,
                WorkingDirectory = context.WorkingDirectory,
                Depth = depth,
                PluginChain = chain,
                RootRunId = rootRunId,
            };
        }

        internal string RunId { get; }

        internal string RootRunId { get; }

        internal string PluginId { get; }

        internal IReadOnlyList<string> Chain { get; }

        internal ToolContext Context { get; }

        internal int Depth { get; }

        internal SemaphoreSlim Gate { get; }

        internal CancellationToken Token { get; }

        internal WorkerCallContext WorkerContext { get; }

        internal bool IsActive => Volatile.Read(ref ended) == 0 && !Token.IsCancellationRequested;

        internal ToolContext ChildContextFor(ToolSideEffect toolSideEffect, ToolCallScope scope)
        {
            var writes = toolSideEffect != ToolSideEffect.ReadOnly;
            if (scope != ToolCallScope.OutsideWorkspace)
            {
                return writes
                    ? writeInsideContext ??= BuildChildContext(outOfWorkspace: false)
                    : readInsideContext ??= BuildChildContext(outOfWorkspace: false);
            }

            return BuildChildContext(outOfWorkspace: true);
        }

        private ToolContext BuildChildContext(bool outOfWorkspace) => Context with
        {
            AgentDepth = Depth + 1,
            Progress = null,
            InnerCalls = null,
            BackgroundJobs = null,
            OutOfWorkspaceAllowed = outOfWorkspace,
            FileVersions = null,
        };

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

        internal void ReleaseLease()
        {
            var release = false;
            lock (state)
            {
                if (leases > 0)
                {
                    leases--;
                }

                release = leases == 0 && Volatile.Read(ref ended) != 0 && !disposed;
                if (release)
                {
                    disposed = true;
                }
            }

            if (release)
            {
                DisposeResources();
            }
        }

        internal void End()
        {
            lock (state)
            {
                if (Volatile.Read(ref ended) != 0)
                {
                    return;
                }

                Volatile.Write(ref ended, 1);
            }

            lifetime.Cancel();
        }

        private void DisposeResources()
        {
            lifetime.Dispose();
            Gate.Dispose();
        }
    }
}

/// <summary>One runnable declarative plugin tool exposed to the agent as an <see cref="ITool"/>.</summary>
internal sealed class PluginToolProxy : ITool
{
    private readonly PluginToolCatalog catalog;
    private readonly ToolDefinition definition;
    private readonly ToolSideEffect sideEffect;

    internal PluginToolProxy(PluginToolCatalog catalog, PluginToolDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(descriptor);
        this.catalog = catalog;
        Descriptor = descriptor;
        var tool = descriptor.Tool;
        definition = new ToolDefinition(
            tool.Name,
            tool.Description ?? string.Empty,
            string.IsNullOrWhiteSpace(tool.InputSchemaJson) ? "{}" : tool.InputSchemaJson);
        sideEffect = tool.SideEffect switch
        {
            0 => ToolSideEffect.ReadOnly,
            1 => ToolSideEffect.Write,
            _ => ToolSideEffect.Execute,
        };
    }

    internal PluginToolDescriptor Descriptor { get; }

    public string PluginId => Descriptor.PluginId;

    public ToolDefinition Definition => definition;

    public ToolSideEffect SideEffect => sideEffect;

    public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
        catalog.InvokeAsync(Descriptor, call, context, ct);

    public override string ToString() => $"{Descriptor.PluginId}:{definition.Name}";
}
