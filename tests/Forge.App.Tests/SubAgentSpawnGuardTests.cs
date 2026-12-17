using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Xunit;

namespace Forge.App.Tests;

public sealed class SubAgentSpawnGuardTests
{
    private sealed class Sink : IAgentEventSink
    {
        public List<AgentEvent> Events { get; } = [];

        public void Emit(AgentEvent value) => Events.Add(value);
    }

    private static SubAgentScheduler Scheduler(params AgentDefinition[] kinds) =>
        new(new AgentCatalog(kinds), new PromptLayers(string.Empty, null, null), new PromptComposer(), null, new AgentOptions());

    private static AgentDefinition Kind(string name, string[]? tools) => new(name, "d", "p", new ModelSettings("m"), tools);

    private static Task<SubAgentOutcome> Spawn(SubAgentScheduler scheduler, string kind, int depth) =>
        scheduler.SpawnAsync(kind, "task", null, new ToolContext("s", "wd", depth), new Sink(), "main", CancellationToken.None);

    // forge-core/R8
    [Fact]
    public async Task Model_spawned_children_cannot_spawn_at_any_depth_but_a_user_session_passes_the_gate()
    {
        var scheduler = Scheduler(Kind("open", null));

        // A model-spawned child is refused at the gate whatever its depth: there are no grandchildren.
        foreach (var depth in new[] { 1, 2 })
        {
            var refused = await Spawn(scheduler, "open", depth);
            Assert.True(refused.IsError);
            Assert.Contains("Sub-agents cannot spawn sub-agents", refused.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("no usable `tools` list", refused.Text, StringComparison.Ordinal);
        }

        // Depth 0 (the root's own agent) passes the gate and stops at the next check (this kind has no tools list).
        var root = await Spawn(scheduler, "open", 0);
        Assert.True(root.IsError);
        Assert.DoesNotContain("Sub-agents cannot spawn sub-agents", root.Text, StringComparison.Ordinal);
        Assert.Contains("no usable `tools` list", root.Text, StringComparison.Ordinal);

        // A user-driven agent session at depth 1 passes the gate too: the same kind stops at the tools-list check.
        scheduler.Runner = static (instance, message, sink, ct) =>
        {
            instance.Add(message, 0);
            instance.Add(ChatMessage.Assistant("done."), 1);
            return Task.FromResult(new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn));
        };
        var session = await scheduler.StartUserSessionAsync(
            Kind("open", null),
            ChatMessage.User("open the agent session"),
            sessionTitle: "Agent session",
            rootSessionId: "s",
            workingDirectory: "wd",
            new Sink(),
            CancellationToken.None);
        var fromSession = await scheduler.SpawnAsync(
            "open",
            "task",
            null,
            new ToolContext("s", "wd", 1),
            new Sink(),
            session.AgentId,
            CancellationToken.None);
        Assert.True(fromSession.IsError);
        Assert.DoesNotContain("Sub-agents cannot spawn sub-agents", fromSession.Text, StringComparison.Ordinal);
        Assert.Contains("no usable `tools` list", fromSession.Text, StringComparison.Ordinal);
    }

    // forge-core/R8
    [Fact]
    public async Task A_kind_without_a_usable_tools_list_is_refused_with_the_way_to_fix_it()
    {
        foreach (var tools in new string[]?[] { null, [] })
        {
            var outcome = await Spawn(Scheduler(Kind("loose", tools)), "loose", 0);

            Assert.True(outcome.IsError);
            Assert.Contains("no usable `tools` list", outcome.Text);
            Assert.Contains(".forge/agents", outcome.Text);
        }
    }
}
