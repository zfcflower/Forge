using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>The sub-agent tools a parent agent gets; all of them disappear once the depth limit is reached.</summary>
public static class SubAgentTools
{
    public static IReadOnlyList<string> Names { get; } =
        [SpawnAgentTool.Name, SubAgentControlTool.Name];
}

/// <summary>
/// <c>subagent</c>: list, redirect, follow up on, or stop a sub-agent started by <c>spawn_agent</c>. One schema and one
/// definition cover the four intents; the <c>action</c> argument selects the handle.
/// </summary>
public sealed class SubAgentControlTool : ITool
{
    public const string Name = "subagent";

    public const string ListAction = "list";
    public const string SteerAction = "steer";
    public const string FollowUpAction = "follow_up";
    public const string StopAction = "stop";

    private const string SchemaJson =
        """{"type":"object","properties":{"action":{"type":"string","enum":["list","steer","follow_up","stop"],"description":"list: this session's sub-agents (running, or idle and still continuable) with id, kind, model, state and task; steer: redirect a running sub-agent at its next tool-batch boundary; follow_up: queue an instruction after its current task; stop: end it and return its partial output."},"agentId":{"type":"string","description":"Sub-agent id from spawn_agent or subagent list, or its sessionID from the background-result report. Required for steer, follow_up and stop; omit for list."},"instruction":{"type":"string","description":"Required for steer and follow_up: the redirect or follow-up instruction."},"reason":{"type":"string","description":"Optional for stop: stop reason included with partial output."}},"required":["action"],"additionalProperties":false}""";

    private const string Description =
        "Inspect or control the sub-agents started by `spawn_agent` in this session. "
        + "`action: \"list\"` lists the session's running sub-agents and the idle ones it can still continue (idle inside the reuse window, "
        + "in memory or stored): check it before spawning work a child of the same kind already did, then pass that child's agentId as "
        + "`resumeId` to `spawn_agent` to continue it. "
        + "`action: \"steer\"` redirects a running sub-agent at its next tool-batch boundary (skips remaining calls in the current batch), or appends to a queued sub-agent's task; `\"follow_up\"` "
        + "queues an instruction to run after its current task while keeping its context; `\"stop\"` ends a running or queued sub-agent "
        + "without affecting caller or siblings and returns its partial output later as a `&lt;background-result kind=\"subagent\"&gt;` message. "
        + "Requires `agentId` for steer/follow_up/stop and `instruction` for steer/follow_up; optional `reason` for stop.";

    private readonly ISubAgentControl control;

    public SubAgentControlTool(ISubAgentControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        this.control = control;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    /// <summary>
    /// Write: steer/follow_up/stop change this session's sub-agents (list rides the same tool), so the model is not told
    /// it is read-only. Not asking the user is the approval policy's own rule (<see cref="DefaultApprovalPolicy"/>).
    /// </summary>
    public ToolSideEffect SideEffect => ToolSideEffect.Write;

    public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (AgentScope.Current is null)
        {
            return new ValueTask<ToolResult>(new ToolResult($"{Name} is only available inside a running agent.", IsError: true));
        }

        string action;
        string? id = null;
        string? instruction;
        string? reason;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ValueTask<ToolResult>(new ToolResult(
                    ToolArgumentError.NotAnObject(Name, ToolArgumentError.KindOf(root.ValueKind)),
                    IsError: true));
            }

            if (!root.TryGetProperty("action", out var actionElement) || actionElement.ValueKind == JsonValueKind.Null)
            {
                return new ValueTask<ToolResult>(new ToolResult(
                    ToolArgumentError.RequiredArgument(Name, "action"),
                    IsError: true));
            }

            if (actionElement.ValueKind != JsonValueKind.String)
            {
                return new ValueTask<ToolResult>(new ToolResult(
                    ToolArgumentError.WrongType(Name, "action", ToolArgumentError.KindOf(actionElement.ValueKind)),
                    IsError: true));
            }

            action = actionElement.GetString()!.Trim().ToLowerInvariant();
            if (root.TryGetProperty("agentId", out var idElement) && idElement.ValueKind != JsonValueKind.Null)
            {
                if (idElement.ValueKind != JsonValueKind.String)
                {
                    return new ValueTask<ToolResult>(new ToolResult(
                        ToolArgumentError.WrongType(Name, "agentId", ToolArgumentError.KindOf(idElement.ValueKind)),
                        IsError: true));
                }

                id = idElement.GetString();
            }

            instruction = JsonArguments.OptionalString(root, "instruction");
            reason = JsonArguments.OptionalString(root, "reason");
        }
        catch (JsonException exception)
        {
            return new ValueTask<ToolResult>(new ToolResult(
                ToolArgumentError.NotJson(Name, exception.Message),
                IsError: true));
        }

        if (action == ListAction)
        {
            return new ValueTask<ToolResult>(ListResultAsync(ct));
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            return new ValueTask<ToolResult>(new ToolResult(
                ToolArgumentError.RequiredArgument(Name, "agentId"),
                IsError: true));
        }

        if (action is SteerAction or FollowUpAction)
        {
            if (string.IsNullOrWhiteSpace(instruction))
            {
                return new ValueTask<ToolResult>(new ToolResult(
                    ToolArgumentError.RequiredArgument(Name, "instruction"),
                    IsError: true));
            }

            var result = action == SteerAction ? control.Steer(id, instruction) : control.FollowUp(id, instruction);
            var accepted = action == SteerAction
                ? "the instruction is delivered at its next tool-batch boundary"
                : "the instruction is delivered when its current task ends";
            return new ValueTask<ToolResult>(Report(result, id, accepted));
        }

        if (action == StopAction)
        {
            return new ValueTask<ToolResult>(
                Report(control.Stop(id, reason), id, "it stops and its partial output is returned to you"));
        }

        return new ValueTask<ToolResult>(new ToolResult(
            ToolArgumentError.Refusal(Name, $"'action' must be \"list\", \"steer\", \"follow_up\" or \"stop\", not '{action}'"),
            IsError: true));
    }

    private async Task<ToolResult> ListResultAsync(CancellationToken ct)
    {
        IReadOnlyList<SubAgentSummary> items;
        try
        {
            items = await control.ListAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} could not list this session's sub-agents: {exception.Message}", IsError: true);
        }

        if (items.Count == 0)
        {
            return new ToolResult("No sub-agents of this session are running or reusable right now.");
        }

        var now = DateTimeOffset.UtcNow;
        var builder = new StringBuilder(256);
        builder.Append("Sub-agents of this session (pass an idle one's agentId as `resumeId` to `spawn_agent` to continue it; a stored one is rebuilt from its history):");
        foreach (var item in items)
        {
            builder.Append("\n- ").Append(item.AgentId)
                .Append(" · ").Append(item.Kind)
                .Append(" · ").Append(item.Model.Model)
                .Append(" on ").Append(string.IsNullOrWhiteSpace(item.Model.ProviderId) ? "the default provider" : item.Model.ProviderId)
                .Append(" · thinking ").Append(SpawnAgentTool.ThinkingName(item.Model.Thinking))
                .Append(item.Running
                    ? " · running · in memory"
                    : " · idle, finished " + Ago(now - (item.FinishedAt ?? now)) + (item.InMemory ? " · in memory" : " · stored"));
            if (!string.IsNullOrWhiteSpace(item.Task))
            {
                var task = item.Task.ReplaceLineEndings(" ");
                builder.Append(" · task: ").Append(task.Length <= 120 ? task : task[..120] + "…");
            }
        }

        return new ToolResult(builder.ToString());
    }

    private static string Ago(TimeSpan elapsed) => elapsed switch
    {
        { TotalSeconds: < 60 } => "moments ago",
        { TotalMinutes: < 60 } => $"{Math.Max(1, (int)elapsed.TotalMinutes)}m ago",
        _ => $"{Math.Max(1, (int)elapsed.TotalHours)}h ago",
    };

    private static ToolResult Report(SubAgentControlResult result, string id, string accepted) => result switch
    {
        SubAgentControlResult.Accepted => new ToolResult($"accepted: {accepted}."),
        SubAgentControlResult.NotFound => new ToolResult($"not found: no sub-agent '{id}' exists in this session.", IsError: true),
        SubAgentControlResult.AlreadyFinished => new ToolResult($"already finished: sub-agent '{id}' has ended.", IsError: true),
        _ => new ToolResult($"{Name} failed for sub-agent '{id}'.", IsError: true),
    };
}
