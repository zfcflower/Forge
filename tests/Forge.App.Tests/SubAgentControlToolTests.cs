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

        public List<SubAgentSummary> Listed { get; } = [];

        public Task<IReadOnlyList<SubAgentSummary>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SubAgentSummary>>(Listed);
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
        Assert.Contains(
            "SubagentRequest: there is no argument given that corresponds to the required parameter 'instruction'",
            missing.Content,
            StringComparison.Ordinal);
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
    public void The_subagent_tool_is_write_so_the_model_sees_no_read_only_label()
    {
        // Not asking the user is the approval policy's never-ask rule, not a read-only side effect on the tool.
        Assert.Equal(ToolSideEffect.Write, new SubAgentControlTool(new RecordingControl()).SideEffect);
    }

    [Fact]
    public async Task The_subagent_tool_lists_running_and_continuable_children_without_an_agent_id()
    {
        var control = new RecordingControl();
        var tool = new SubAgentControlTool(control);
        Assert.Contains("\"list\"", tool.Definition.InputSchemaJson, StringComparison.Ordinal);
        Assert.Contains("action: \"list\"", tool.Definition.Description, StringComparison.Ordinal);

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var context = new ToolContext("session", Directory.GetCurrentDirectory()) { AgentId = "main" };
        var ct = TestContext.Current.CancellationToken;

        var empty = await tool.InvokeAsync(new ToolCall("c0", SubAgentControlTool.Name, """{"action":"list"}"""), context, ct);
        Assert.False(empty.IsError, empty.Content);
        Assert.Equal("No sub-agents of this session are running or reusable right now.", empty.Content);
        Assert.Empty(control.Calls);

        control.Listed.Add(new SubAgentSummary(
            "Worker-1",
            "child-1",
            "Worker",
            new ModelSettings("deepseek-v4.1-flash", ThinkingEffort.Max, 65536, "opencode-go"),
            Running: false,
            InMemory: false,
            FinishedAt: DateTimeOffset.UtcNow.AddMinutes(-12).AddSeconds(-30),
            Task: "Locate the review panel UI"));
        control.Listed.Add(new SubAgentSummary(
            "Reviewer-2",
            "child-2",
            "Reviewer",
            new ModelSettings("muse-ember-1.1", ThinkingEffort.Max, null, "opencode-go"),
            Running: true,
            InMemory: true,
            FinishedAt: null,
            Task: null));

        var listed = await tool.InvokeAsync(new ToolCall("c1", SubAgentControlTool.Name, """{"action":"list"}"""), context, ct);
        Assert.False(listed.IsError, listed.Content);
        var lines = listed.Content.Split('\n');
        Assert.StartsWith("Sub-agents of this session", lines[0], StringComparison.Ordinal);
        Assert.Equal(
            "- Worker-1 · Worker · deepseek-v4.1-flash on opencode-go · thinking max · idle, finished 12m ago · stored · task: Locate the review panel UI",
            lines[1]);
        Assert.Equal(
            "- Reviewer-2 · Reviewer · muse-ember-1.1 on opencode-go · thinking max · running · in memory",
            lines[2]);
        Assert.Empty(control.Calls);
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
        Assert.Contains(
            "SubagentRequest: there is no argument given that corresponds to the required parameter 'action'",
            missingAction.Content,
            StringComparison.Ordinal);

        var missingId = await tool.InvokeAsync(
            new ToolCall("c2", SubAgentControlTool.Name, """{"action":"stop"}"""),
            context,
            ct);
        Assert.True(missingId.IsError);
        Assert.Contains(
            "SubagentRequest: there is no argument given that corresponds to the required parameter 'agentId'",
            missingId.Content,
            StringComparison.Ordinal);

        var stopWithoutReason = await tool.InvokeAsync(
            new ToolCall("c3", SubAgentControlTool.Name, """{"action":"stop","agentId":"Worker-1"}"""),
            context,
            ct);
        Assert.False(stopWithoutReason.IsError, stopWithoutReason.Content);
        Assert.Equal([("stop", "Worker-1", (string?)null)], control.Calls);
    }
}
