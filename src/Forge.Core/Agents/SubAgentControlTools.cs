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
/// <c>subagent</c>: redirect, follow up on, or stop a sub-agent started by <c>spawn_agent</c>. One schema and one
/// definition cover the three control intents; the <c>action</c> argument selects the handle.
/// </summary>
public sealed class SubAgentControlTool : ITool
{
    public const string Name = "subagent";

    public const string SteerAction = "steer";
    public const string FollowUpAction = "follow_up";
    public const string StopAction = "stop";

    private const string SchemaJson =
        """{"type":"object","properties":{"action":{"type":"string","enum":["steer","follow_up","stop"],"description":"steer: redirect a running sub-agent at its next tool-batch boundary; follow_up: queue an instruction after its current task; stop: end it and return its partial output."},"agentId":{"type":"string","description":"Sub-agent id from spawn_agent, or its sessionID from the background-result report."},"instruction":{"type":"string","description":"Required for steer and follow_up: the redirect or follow-up instruction."},"reason":{"type":"string","description":"Optional for stop: stop reason included with partial output."}},"required":["action","agentId"],"additionalProperties":false}""";

    private const string Description =
        "Control a sub-agent started by `spawn_agent` using its agentId (or the sessionID from its `<background-result>` report): `action: \"steer\"` redirects a running sub-agent at its next "
        + "tool-batch boundary (skips remaining calls in the current batch), or appends to a queued sub-agent's task; `\"follow_up\"` "
        + "queues an instruction to run after its current task while keeping its context; `\"stop\"` ends a running or queued sub-agent "
        + "without affecting caller or siblings and returns its partial output later as a `<background-result kind=\"subagent\">` message. Requires `instruction` for "
        + "steer/follow_up; optional `reason` for stop.";

    private readonly ISubAgentControl control;

    public SubAgentControlTool(ISubAgentControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        this.control = control;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (AgentScope.Current is null)
        {
            return new ValueTask<ToolResult>(new ToolResult($"{Name} is only available inside a running agent.", IsError: true));
        }

        string action;
        string id;
        string? instruction;
        string? reason;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ValueTask<ToolResult>(new ToolResult($"{Name} arguments must be a JSON object.", IsError: true));
            }

            if (!root.TryGetProperty("action", out var actionElement) || actionElement.ValueKind != JsonValueKind.String)
            {
                return new ValueTask<ToolResult>(new ToolResult($"{Name} requires an 'action' string (steer, follow_up or stop).", IsError: true));
            }

            if (!root.TryGetProperty("agentId", out var idElement) || idElement.ValueKind != JsonValueKind.String)
            {
                return new ValueTask<ToolResult>(new ToolResult($"{Name} requires an 'agentId' string.", IsError: true));
            }

            action = actionElement.GetString()!.Trim().ToLowerInvariant();
            id = idElement.GetString()!;
            instruction = JsonArguments.OptionalString(root, "instruction");
            reason = JsonArguments.OptionalString(root, "reason");
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return new ValueTask<ToolResult>(new ToolResult($"{Name} arguments are invalid: {exception.Message}", IsError: true));
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            return new ValueTask<ToolResult>(new ToolResult($"{Name} requires a non-empty 'agentId'.", IsError: true));
        }

        if (action is SteerAction or FollowUpAction)
        {
            if (string.IsNullOrWhiteSpace(instruction))
            {
                return new ValueTask<ToolResult>(
                    new ToolResult($"{Name} requires a non-empty 'instruction' for action '{action}'.", IsError: true));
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

        return new ValueTask<ToolResult>(
            new ToolResult($"{Name} 'action' must be \"steer\", \"follow_up\" or \"stop\", not '{action}'.", IsError: true));
    }

    private static ToolResult Report(SubAgentControlResult result, string id, string accepted) => result switch
    {
        SubAgentControlResult.Accepted => new ToolResult($"accepted: {accepted}."),
        SubAgentControlResult.NotFound => new ToolResult($"not found: no sub-agent '{id}' exists in this session.", IsError: true),
        SubAgentControlResult.AlreadyFinished => new ToolResult($"already finished: sub-agent '{id}' has ended.", IsError: true),
        _ => new ToolResult($"{Name} failed for sub-agent '{id}'.", IsError: true),
    };
}
