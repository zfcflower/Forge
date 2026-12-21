using Forge.Abstractions;
using Forge.Logging;
using Forge.Worker.Contracts;

namespace Forge.RunCodeHost;

public sealed partial class RunCodeService
{
    /// <summary>
    /// Serves one <c>host.tool_call</c> from the script worker: resolves the active run by its run id, verifies the
    /// binding, resolves the inner tool against the run's registry and held-tool list, asks the approval path, executes
    /// the tool with its child context and records the numbered ledger entry.
    /// </summary>
    private async Task<ToolCallResponse> HandleHostToolCallAsync(
        ToolCallRequest call,
        WorkerCallContext context,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (string.IsNullOrWhiteSpace(call.RunId))
        {
            return Refused("The host.tool_call request carries a blank run id; it was refused.");
        }

        if (string.IsNullOrWhiteSpace(call.ToolName))
        {
            return Refused("The host.tool_call request has no tool name.");
        }

        if (string.Equals(call.ToolName, RunCodeTool.Name, StringComparison.Ordinal))
        {
            return Refused(NestedRunCodeRefusal);
        }

        if (!TryGetActiveRun(call.RunId, out var run, out var problem))
        {
            return Refused(problem);
        }

        if (context is null ||
            !ReferenceEquals(context, run.WorkerContext) ||
            !string.Equals(context.RunId, run.RunId, StringComparison.Ordinal))
        {
            return Refused("The call is not bound to the active execution; it was refused.");
        }

        var argumentsJson = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson;

        // The number is taken when the call arrives, not when its answer is ready: a call that waited on the gate or on
        // an approval card keeps the number its arrival earned, so the script's log and the ledger name the same call.
        var number = run.Ledger.Reserve();

        var tool = run.Registry.TryGet(call.ToolName, out var registered) && RunCodeToolSurface.IsHeld(call.ToolName, run.Context.Tools)
            ? registered
            : null;
        if (tool is null)
        {
            return Record(run, call.ToolName, argumentsJson, number, $"Unknown tool '{call.ToolName}'.", InnerCallOutcome.Refused);
        }

        var toolCall = new ToolCall($"hostcall-{Interlocked.Increment(ref nextCallId)}", call.ToolName, argumentsJson);
        var sideEffect = IToolSideEffectResolver.Of(tool, toolCall);
        var scope = sideEffect == ToolSideEffect.ReadOnly
            ? ToolCallScope.InsideWorkspace
            : ToolScopes.Of(tool, toolCall, run.Context.WorkingDirectory);
        var guard = toolGuard;
        var guardRequest = guard is not null
            ? new ToolGuardRequest(
                call.ToolName,
                argumentsJson,
                sideEffect,
                run.Context.WorkingDirectory,
                run.Context.SessionId,
                run.Context.AgentDepth)
            : null;
        var approval = approvalPath;
        if (approval is null)
        {
            return Record(
                run,
                call.ToolName,
                argumentsJson,
                number,
                $"'{call.ToolName}' was not run: the main program has no approval path for script tool calls.",
                InnerCallOutcome.Refused);
        }

        if (!run.TryLease())
        {
            return Record(run, call.ToolName, argumentsJson, number, EndedRunRefusal, InnerCallOutcome.Refused);
        }

        try
        {
            using var linked = ct.CanBeCanceled && ct != run.Token
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, run.Token)
                : null;
            var token = linked?.Token ?? run.Token;

            try
            {
                if (!run.Gate.Wait(0, token))
                {
                    await run.Gate.WaitAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return Record(
                    run,
                    call.ToolName,
                    argumentsJson,
                    number,
                    "the run ended before this call started",
                    InnerCallOutcome.Refused);
            }

            try
            {
                if (!run.IsActive)
                {
                    return Record(run, call.ToolName, argumentsJson, number, EndedRunRefusal, InnerCallOutcome.Refused);
                }

                if (guard is not null)
                {
                    var inspected = await guard.BeforeCallAsync(guardRequest!, token).ConfigureAwait(false);
                    if (!inspected.Allow)
                    {
                        return Record(
                            run,
                            call.ToolName,
                            argumentsJson,
                            number,
                            inspected.Reason ?? "The verification guard denied this tool call.",
                            InnerCallOutcome.Refused);
                    }
                }

                ApprovalDecision decision;
                var budget = run.Budget;
                var paused = false;
                try
                {
                    var approvalTask = approval(
                        run.Context.SessionId,
                        new ApprovalRequest(
                            call.ToolName, argumentsJson, sideEffect, run.Context.WorkingDirectory, scope),
                        token);
                    if (approvalTask.IsCompletedSuccessfully)
                    {
                        decision = approvalTask.Result;
                    }
                    else
                    {
                        // The script is not running while a card waits, so its budget pauses here; the wait is capped
                        // (see RunBudget) so a forgotten card still ends the run.
                        paused = true;
                        budget?.Pause();
                        run.Context.Progress?.Invoke($"waiting for approval: {call.ToolName}");
                        decision = await approvalTask.ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return Record(
                        run,
                        call.ToolName,
                        argumentsJson,
                        number,
                        "the run ended while this call waited for approval",
                        InnerCallOutcome.Refused);
                }
                catch (Exception ex)
                {
                    ForgeLog.Warn("runcode.approval", $"the approval path failed for '{call.ToolName}'", ex);
                    return Record(
                        run,
                        call.ToolName,
                        argumentsJson,
                        number,
                        $"'{call.ToolName}' was not run: the approval path failed: {ex.Message}",
                        InnerCallOutcome.Refused);
                }
                finally
                {
                    if (paused)
                    {
                        budget?.Resume();
                        run.Context.Progress?.Invoke(string.Empty);
                    }
                }

                if (decision != ApprovalDecision.Allow)
                {
                    return Record(
                        run,
                        call.ToolName,
                        argumentsJson,
                        number,
                        $"The main program denied '{call.ToolName}'.",
                        InnerCallOutcome.Denied);
                }

                // Approval may ignore cancellation and still answer Allow; only an active run may start a tool.
                if (!run.IsActive)
                {
                    return Record(run, call.ToolName, argumentsJson, number, EndedRunRefusal, InnerCallOutcome.Refused);
                }

                if (token.IsCancellationRequested)
                {
                    return Record(run, call.ToolName, argumentsJson, number, EndedRunRefusal, InnerCallOutcome.Refused);
                }

                // Derived from the run's own context so the nested call keeps what the calling agent holds (its tool set,
                // its parallelism slot, file versions).
                var childContext = run.ChildContextFor(tool.SideEffect, scope);
                var previous = trustedCall.Value;
                trustedCall.Value = run.TrustedCall;
                ToolResult result;
                try
                {
                    var invokeTask = tool.InvokeAsync(toolCall, childContext, token);
                    result = invokeTask.IsCompletedSuccessfully
                        ? invokeTask.Result
                        : await invokeTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return Record(
                        run,
                        call.ToolName,
                        argumentsJson,
                        number,
                        "the run ended while this call was running",
                        InnerCallOutcome.Failed);
                }
                catch (Exception ex)
                {
                    ForgeLog.Warn("runcode.tool_call", $"the inner tool '{call.ToolName}' failed", ex);
                    return Record(
                        run,
                        call.ToolName,
                        argumentsJson,
                        number,
                        $"{ex.GetType().Name}: {ex.Message}",
                        InnerCallOutcome.Failed);
                }
                finally
                {
                    trustedCall.Value = previous;
                }

                var content = result.Content ?? string.Empty;
                var isError = result.IsError;
                if (guard is not null)
                {
                    var inspectedAfter = await guard.AfterCallAsync(guardRequest!, token).ConfigureAwait(false);
                    if (!inspectedAfter.Allow)
                    {
                        var reason = inspectedAfter.Reason ?? "The verification guard rejected this tool call.";
                        content = content.Length == 0 ? reason : content + "\n\n" + reason;
                        isError = true;
                    }
                }

                return Record(
                    run,
                    call.ToolName,
                    argumentsJson,
                    number,
                    content,
                    isError ? InnerCallOutcome.Failed : InnerCallOutcome.Ok);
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

    private static ToolCallResponse Record(
        RunCodeRun run,
        string toolName,
        string argumentsJson,
        int number,
        string content,
        InnerCallOutcome outcome)
    {
        content = TextBounds.Truncate(content, run.MaxInnerResultBytes, "tool result");
        var inner = new InnerToolCall(toolName, argumentsJson, outcome, content);
        run.Ledger.Record(number, inner);
        run.Context.InnerCalls?.Invoke(inner);
        return new ToolCallResponse
        {
            Content = content,
            IsError = outcome != InnerCallOutcome.Ok,
            Index = number,
        };
    }

    private static ToolCallResponse Refused(string content) => new()
    {
        Content = content,
        IsError = true,
    };
}
