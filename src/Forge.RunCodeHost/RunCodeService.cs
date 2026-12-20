using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.Worker.Contracts;
using Forge.WorkerHost;
using CodeExecutionOptions = Forge.Plugin.Sdk.CodeExecutionOptions;

namespace Forge.RunCodeHost;

/// <summary>
/// Approval path of one inner call of a script: receives the session the run belongs to, the approval request and the
/// call's cancellation token. A null path fails closed: every side-effecting inner call is refused.
/// </summary>
public delegate ValueTask<ApprovalDecision> RunCodeApprovalPath(
    string sessionId,
    ApprovalRequest request,
    CancellationToken ct);

/// <summary>
/// Control-plane service behind <c>run_code</c>: drives the single-use script worker through
/// <see cref="ScriptWorkerSupervisor"/>, owns the per-run budgets, ledgers, file-version views and inner tool call
/// resolution. The caller owns and disposes the supplied <see cref="ScriptWorkerSupervisor"/>.
/// </summary>
public sealed partial class RunCodeService : IAsyncDisposable
{
    internal const string RunCodeIdentity = "$run_code";

    private const int MaxCallChain = 8;

    private const string NestedRunCodeRefusal =
        "run_code cannot be invoked from inside another plugin callback or a script; call the underlying tools directly.";

    private const string EndedRunRefusal =
        "The execution that made this call already ended; the call was refused.";

    private const string ServiceUnavailable = "The script was not run: the run_code service is not available.";

    private readonly ScriptWorkerSupervisor supervisor;
    private readonly RunCodeApprovalPath? approvalPath;
    private readonly IToolGuard? toolGuard;
    private readonly TimeProvider timeProvider;
    private readonly Lock runsGate = new();
    private readonly Dictionary<string, RunCodeRun> runs = new(StringComparer.Ordinal);
    private readonly AsyncLocal<TrustedCall?> trustedCall = new();
    private long nextCallId;
    private int disposed;

    public RunCodeService(
        ScriptWorkerSupervisor supervisor,
        RunCodeApprovalPath? approvalPath = null,
        TimeProvider? timeProvider = null,
        IToolGuard? toolGuard = null)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        this.supervisor = supervisor;
        this.approvalPath = approvalPath;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.toolGuard = toolGuard;
    }

    /// <summary>Creates the AOT-safe <c>run_code</c> tool backed by this service and the given script surface.</summary>
    public ITool CreateRunCodeTool(IToolRegistry registry, RunCodeProxyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var validated = (options ?? new RunCodeProxyOptions()).Validated();
        return new RunCodeTool(this, registry, validated);
    }

    internal async ValueTask<ToolResult> InvokeCodeAsync(
        IToolRegistry registry,
        CodeExecutionOptions execution,
        string code,
        IReadOnlyList<WorkerToolDeclaration> declarations,
        TimeSpan timeout,
        ToolContext context,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref disposed) != 0)
        {
            return new ToolResult(ServiceUnavailable, IsError: true);
        }

        if (!TryGetCallOrigin(context.AgentDepth, ct, out var origin, out var originProblem))
        {
            return new ToolResult($"The script was not run: {originProblem}", IsError: true);
        }

        if (origin.Ancestors.Count > 0)
        {
            return new ToolResult(NestedRunCodeRefusal, IsError: true);
        }

        var effectiveContext = origin.ParentContext ?? context;
        if (!IsFullyQualified(effectiveContext.WorkingDirectory))
        {
            return new ToolResult($"The script was not run: {WorkingDirectoryProblem(effectiveContext)}", IsError: true);
        }

        if (!TryBeginRun(
                origin,
                registry,
                effectiveContext,
                execution.MaxConcurrentToolCalls,
                execution.MaxInnerResultBytes,
                out var run))
        {
            return new ToolResult(ServiceUnavailable, IsError: true);
        }

        // The supervisor only gets a safety net: the run's real deadline is the RunBudget below, which forgives the
        // approval waiting this service knows about. The supervisor cannot see an approval card, so its timer must never be
        // the one that ends a script whose card was answered.
        var safetyMilliseconds = (int)Math.Clamp(
            Math.Ceiling(timeout.TotalMilliseconds + RunBudget.ApprovalWaitCap.TotalMilliseconds),
            1,
            int.MaxValue);
        var budget = run.AttachBudget(timeout, timeProvider);
        try
        {
            var request = new ScriptRunRequest
            {
                Code = code,
                Context = run.WorkerContext,
                Tools = declarations,
                Options = ToWorkerOptions(execution),
                TimeoutMilliseconds = safetyMilliseconds,
            };
            ScriptRunResult result;
            try
            {
                result = await supervisor
                    .ExecuteAsync(request, HandleHostToolCallAsync, budget.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
            {
                return await EndAndLedgerAsync(
                        run,
                        "The script run failed: the run_code service stopped while the script was running.",
                        isError: true)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (budget.IsExpired)
            {
                return await EndAndLedgerAsync(run, CodeTimeoutText(timeout, budget.Waited), isError: true)
                    .ConfigureAwait(false);
            }
            catch (ObjectDisposedException ex)
            {
                ForgeLog.Warn("runcode.execute", "the script worker supervisor is not available", ex);
                return await EndAndLedgerAsync(
                        run,
                        "The script was not run: the script worker supervisor is not available.",
                        isError: true)
                    .ConfigureAwait(false);
            }
            catch (WorkerHostException ex)
            {
                ForgeLog.Warn("runcode.execute", "the script worker could not start", ex);
                return await EndAndLedgerAsync(run, $"The script was not run: {ex.Message}", isError: true)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ForgeLog.Report("runcode.execute", ex);
                return await EndAndLedgerAsync(run, $"The script run failed: {ex.Message}", isError: true)
                    .ConfigureAwait(false);
            }

            var content = TextBounds.TruncateWithin(result.Content ?? string.Empty, execution.MaxResultBytes, "result");
            return WithLedger(run, content, result.IsError);
        }
        finally
        {
            EndRun(run);
        }
    }

    private static async Task<ToolResult> EndAndLedgerAsync(RunCodeRun run, string content, bool isError)
    {
        run.End();
        await run.Drained.ConfigureAwait(false);
        return WithLedger(run, content, isError);
    }

    private static ToolResult WithLedger(RunCodeRun run, string content, bool isError) =>
        new(content, isError) { Footer = run.Ledger.Footer() };

    private static WorkerExecutionOptions ToWorkerOptions(CodeExecutionOptions execution) => new()
    {
        MaxConcurrentToolCalls = execution.MaxConcurrentToolCalls,
        MaxScriptBytes = execution.MaxScriptBytes,
        MaxResultBytes = execution.MaxResultBytes,
        MaxInnerResultBytes = execution.MaxInnerResultBytes,
        MaxDiagnosticBytes = execution.MaxDiagnosticBytes,
        MaxDiagnosticCount = execution.MaxDiagnosticCount,
        CompilationCacheCapacity = execution.CompilationCacheCapacity,
    };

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
            problem = $"The call chain already has {parent.Chain.Count} links; the limit is {MaxCallChain}.";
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

    private bool TryBeginRun(
        in CallOrigin origin,
        IToolRegistry registry,
        ToolContext context,
        int maxConcurrency,
        int maxInnerResultBytes,
        [NotNullWhen(true)] out RunCodeRun? run)
    {
        run = null;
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
            if (Volatile.Read(ref disposed) != 0)
            {
                lifetime.Dispose();
                return false;
            }

            string runId;
            do
            {
                runId = RandomNumberGenerator.GetHexString(32);
            }
            while (runs.ContainsKey(runId));

            run = new RunCodeRun(
                runId,
                origin.RootRunId ?? runId,
                origin.Ancestors,
                context,
                origin.Depth,
                registry,
                maxConcurrency,
                maxInnerResultBytes,
                lifetime);
            runs.Add(runId, run);
            return true;
        }
    }

    private void EndRun(RunCodeRun run)
    {
        lock (runsGate)
        {
            if (runs.TryGetValue(run.RunId, out var stored) && ReferenceEquals(stored, run))
            {
                runs.Remove(run.RunId);
            }
        }

        run.End();
    }

    private bool TryGetActiveRun(string runId, [NotNullWhen(true)] out RunCodeRun? run, out string problem)
    {
        problem = string.Empty;
        RunCodeRun? found;
        lock (runsGate)
        {
            runs.TryGetValue(runId, out found);
        }

        if (found is null)
        {
            problem = "The call is not part of an execution that is in flight on this connection; it was refused.";
            run = null;
            return false;
        }

        if (!found.IsActive)
        {
            problem = EndedRunRefusal;
            run = null;
            return false;
        }

        run = found;
        return true;
    }

    private static bool IsFullyQualified([NotNullWhen(true)] string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path);

    private static string WorkingDirectoryProblem(ToolContext context) =>
        string.IsNullOrWhiteSpace(context.WorkingDirectory)
            ? "the working directory is blank; it is not a fully qualified path"
            : $"the working directory '{context.WorkingDirectory}' is not a fully qualified path";

    private static string CodeTimeoutText(TimeSpan budget, TimeSpan waited) =>
        waited > TimeSpan.Zero
            ? $"The script was stopped after {Seconds(budget)} s of running ({Seconds(waited)} s of it waiting for approval; "
              + $"at most {Seconds(RunBudget.ApprovalWaitCap)} s per run is forgiven). Narrow the work, raise timeoutSeconds, or split it into several calls."
            : $"The script was stopped after {Seconds(budget)} s (run_code timeout). Narrow the work, raise timeoutSeconds, or split it into several calls.";

    private static string Seconds(TimeSpan value) =>
        value.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        RunCodeRun[] active;
        lock (runsGate)
        {
            active = [.. runs.Values];
        }

        foreach (var run in active)
        {
            run.End();
        }

        return ValueTask.CompletedTask;
    }

    private readonly record struct CallOrigin(
        IReadOnlyList<string> Ancestors,
        int Depth,
        ToolContext? ParentContext,
        string? RootRunId,
        CancellationToken Token);

    private readonly record struct TrustedCall(string RunId, IReadOnlyList<string> Chain, int ChildDepth);
}
