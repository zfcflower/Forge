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

    private static AgentDefinition Kind(string name, IReadOnlyList<string>? tools = null) =>
        new(name, "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(tools));

    private static Task<SubAgentOutcome> Spawn(SubAgentScheduler scheduler, string kind, int depth) =>
        scheduler.SpawnAsync(kind, "task", null, new ToolContext("s", "wd", depth), new Sink(), "main", CancellationToken.None);

    [Fact]
    public async Task Sub_agents_cannot_spawn_at_any_depth_while_the_root_passes_the_gate()
    {
        // OpenCode agents may be unrestricted (null permissions); the depth gate alone decides delegation.
        var scheduler = Scheduler(Kind("open"));

        foreach (var depth in new[] { 1, 2 })
        {
            var refused = await Spawn(scheduler, "open", depth);
            Assert.True(refused.IsError);
            Assert.Contains("Sub-agents cannot spawn sub-agents", refused.Text, StringComparison.Ordinal);
        }

        // Depth 0 passes the delegation gate; no tools-list guard exists any more.
        var root = await Spawn(scheduler, "open", 0);
        Assert.DoesNotContain("Sub-agents cannot spawn sub-agents", root.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("no usable `tools` list", root.Text, StringComparison.Ordinal);
    }
}
