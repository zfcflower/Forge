using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The merged <c>subagent</c> control tool: each action reaches its control handle with the right arguments, and malformed
/// actions fail before touching the scheduler. Spawning stays in <c>spawn_agent</c>.
/// </summary>
public sealed class SubAgentControlToolTests
{
    private sealed class RecordingControl : ISubAgentControl
    {
        public List<(string Action, string AgentId, string? Value)> Calls { get; } = [];

        public SubAgentControlResult Result { get; set; } = SubAgentControlResult.Accepted;

        public SubAgentControlResult Steer(string agentId, string instruction)
        {
            Calls.Add(("steer", agentId, instruction));
            return Result;
        }

        public SubAgentControlResult FollowUp(string agentId, string instruction)
        {
            Calls.Add(("follow_up", agentId, instruction));
            return Result;
        }

        public SubAgentControlResult Stop(string agentId, string? reason)
        {
            Calls.Add(("stop", agentId, reason));
            return Result;
        }
    }

    [Fact]
    public async Task The_subagent_tool_dispatches_each_action_and_validates_arguments()
    {
        var control = new RecordingControl();
        var tool = new SubAgentControlTool(control);
        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var context = new ToolContext("session", Directory.GetCurrentDirectory()) { AgentId = "main" };
        var ct = TestContext.Current.CancellationToken;

        var steer = await tool.InvokeAsync(
            new ToolCall("c1", SubAgentControlTool.Name, """{"action":"steer","agentId":"Worker-1","instruction":"stop after this file"}"""),
            context,
            ct);
        Assert.False(steer.IsError, steer.Content);
        Assert.Equal("accepted: the instruction is delivered at its next tool-batch boundary.", steer.Content);

        var follow = await tool.InvokeAsync(
            new ToolCall("c2", SubAgentControlTool.Name, """{"action":"follow_up","agentId":"Worker-1","instruction":"then run tests"}"""),
            context,
            ct);
        Assert.False(follow.IsError, follow.Content);
        Assert.Equal("accepted: the instruction is delivered when its current task ends.", follow.Content);

        var stop = await tool.InvokeAsync(
            new ToolCall("c3", SubAgentControlTool.Name, """{"action":"stop","agentId":"Worker-1","reason":"done"}"""),
            context,
            ct);
        Assert.False(stop.IsError, stop.Content);
        Assert.Equal("accepted: it stops and its partial output is returned to you.", stop.Content);

        Assert.Equal(
            [
                ("steer", "Worker-1", "stop after this file"),
                ("follow_up", "Worker-1", "then run tests"),
                ("stop", "Worker-1", "done"),
            ],
            control.Calls);

        var missing = await tool.InvokeAsync(
            new ToolCall("c4", SubAgentControlTool.Name, """{"action":"steer","agentId":"Worker-1"}"""),
            context,
            ct);
        Assert.True(missing.IsError);
        Assert.Contains("requires a non-empty 'instruction'", missing.Content);
        Assert.Equal(3, control.Calls.Count);

        var unknown = await tool.InvokeAsync(
            new ToolCall("c5", SubAgentControlTool.Name, """{"action":"pause","agentId":"Worker-1"}"""),
            context,
            ct);
        Assert.True(unknown.IsError);
        Assert.Contains("'action' must be", unknown.Content);
        Assert.Equal(3, control.Calls.Count);
    }

    [Fact]
    public async Task The_subagent_tool_validates_context_and_optional_stop_reason()
    {
        var control = new RecordingControl();
        var tool = new SubAgentControlTool(control);
        var ct = TestContext.Current.CancellationToken;
        var context = new ToolContext("session", Directory.GetCurrentDirectory()) { AgentId = "main" };

        // Outside a running agent the tool never reaches the scheduler.
        var outside = await tool.InvokeAsync(
            new ToolCall("c0", SubAgentControlTool.Name, """{"action":"stop","agentId":"Worker-1"}"""),
            context,
            ct);
        Assert.True(outside.IsError);
        Assert.Contains("only available inside a running agent", outside.Content);
        Assert.Empty(control.Calls);

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);

        var missingAction = await tool.InvokeAsync(
            new ToolCall("c1", SubAgentControlTool.Name, """{"agentId":"Worker-1"}"""),
            context,
            ct);
        Assert.True(missingAction.IsError);
        Assert.Contains("requires an 'action'", missingAction.Content);

        var missingId = await tool.InvokeAsync(
            new ToolCall("c2", SubAgentControlTool.Name, """{"action":"stop"}"""),
            context,
            ct);
        Assert.True(missingId.IsError);
        Assert.Contains("requires an 'agentId'", missingId.Content);

        var stopWithoutReason = await tool.InvokeAsync(
            new ToolCall("c3", SubAgentControlTool.Name, """{"action":"stop","agentId":"Worker-1"}"""),
            context,
            ct);
        Assert.False(stopWithoutReason.IsError, stopWithoutReason.Content);
        Assert.Equal([("stop", "Worker-1", (string?)null)], control.Calls);
    }
}
