using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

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
        """{"type":"object","properties":{"action":{"type":"string","enum":["list","steer","follow_up","stop"],"description":"Operation to perform."},"agentId":{"type":"string","description":"Child agentId (from spawn_agent or subagent list) or report sessionID. Required for steer/follow_up/stop."},"instruction":{"type":"string","description":"Redirect or follow-up text (required for steer/follow_up)."},"reason":{"type":"string","description":"Optional stop reason (included with partial output)."}},"required":["action"],"additionalProperties":false}""";

    private const string Description =
        "Inspect or control this session's `spawn_agent` sub-agents. "
        + "`action: \"list\"` lists running and continuable idle children (within reuse window, in memory or stored; check before spawning to pass `agentId` as `resumeId`); "
        + "`\"steer\"` redirects a running child at its next tool-batch boundary (skipping remaining batch calls) or appends to a queued task; "
        + "`\"follow_up\"` queues a post-task instruction keeping context; "
        + "`\"stop\"` ends a running/queued child without affecting caller/siblings (returns partial `<background-result kind=\"subagent\">`).";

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
