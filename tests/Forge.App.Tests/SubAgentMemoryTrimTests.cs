using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Memory pressure can drop the idle sub-agent histories the scheduler keeps for reuse: they are a large idle retention,
/// the sessions stay in the store, ids stay finished (no reuse and control answers AlreadyFinished), and a running child
/// is never touched.
/// </summary>
public sealed class SubAgentMemoryTrimTests
{
    private const string BadgeTask =
        "Fix the run count in src/Forge.App/Views/SubAgentView.axaml so the digit is centred in its badge.";

    [Fact]
    public async Task Trimming_idle_model_subagents_drops_their_instances_and_keeps_finished_control_semantics()
    {
        var scheduler = Scheduler();
        var first = await Spawn(scheduler, BadgeTask);
        Assert.False(first.IsError, first.Text);
        Assert.True(scheduler.TryGetInstance(first.AgentId, out _));
        Assert.True(scheduler.IsSubAgentResumable(first.AgentId));

        Assert.Equal(1, scheduler.TrimIdleModelSubAgents());
        Assert.Equal(0, scheduler.TrimIdleModelSubAgents());
        Assert.False(scheduler.IsSubAgentResumable(first.AgentId));

        Assert.False(scheduler.TryGetInstance(first.AgentId, out _));
        Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.Stop(first.AgentId, null));

        // The same task now starts a fresh child: the old conversation history is gone, its id is not reissued.
        var second = await Spawn(scheduler, BadgeTask);
        Assert.False(second.Resumed);
        Assert.NotEqual(first.AgentId, second.AgentId);
        Assert.True(scheduler.TryGetInstance(second.AgentId, out _));
    }

    [Fact]
    public async Task Trimming_never_drops_a_running_subagent()
    {
        var release = new TaskCompletionSource<AgentRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(release, entered);

        var running = Spawn(scheduler, BadgeTask);
        await entered.Task;

        // The first run is still executing, so its instance must survive the trim.
        Assert.Equal(0, scheduler.TrimIdleModelSubAgents());
        Assert.True(scheduler.TryGetInstance("Worker-1", out _));

        release.SetResult(new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn));
        var finished = await running;
        Assert.False(finished.IsError, finished.Text);
        Assert.Equal("Worker-1", finished.AgentId);
    }

    [Fact]
    public async Task Trimming_persists_not_reusable_so_a_restart_does_not_restore_the_child()
    {
        var directory = TempDirectories.Create("forge-subagent-trim-persist-");
        try
        {
            Directory.CreateDirectory(directory);
            string rootId;
            string agentId;
            await using (var store = new SqliteSessionStore(directory))
            {
                var root = await ((ISessionCatalog)store)
                    .CreateAsync(new SessionCreate(directory, "trim persistence"), CancellationToken.None);
                rootId = root.Id;
                var scheduler = PersistentScheduler(store);
                var outcome = await scheduler.SpawnAsync(
                    "Worker",
                    BadgeTask,
                    resumeId: null,
                    new ToolContext(rootId, directory, 0),
                    new IgnoreSink(),
                    "main",
                    CancellationToken.None,
                    reuse: true);
                Assert.False(outcome.IsError, outcome.Text);
                agentId = outcome.AgentId;
                Assert.True(scheduler.IsSubAgentResumable(agentId));
                Assert.Equal(1, scheduler.TrimIdleModelSubAgents());
                Assert.False(scheduler.IsSubAgentResumable(agentId));
                await store.DisposeAsync();
            }

            await using (var reopened = new SqliteSessionStore(directory))
            {
                var states = await ((ISubAgentStateStore)reopened).LoadSubAgentStatesAsync(rootId, CancellationToken.None);
                var state = Assert.Single(states).State;
                Assert.Equal(agentId, state.AgentId);
                Assert.False(state.Reusable);
                var restored = PersistentScheduler(reopened);
                await restored.RestoreAsync(rootId, CancellationToken.None);
                Assert.Empty(restored.Instances);
                Assert.False(restored.IsSubAgentResumable(agentId));
                await reopened.DisposeAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    private static SubAgentScheduler PersistentScheduler(SqliteSessionStore store)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ["read"])]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            store,
            new AgentOptions { MaxSubAgentDepth = 2 });
        scheduler.Runner = async (instance, message, _, ct) =>
        {
            instance.Add(message, await store.AppendAsync(instance.SessionId, message, null, ct));
            var answer = ChatMessage.Assistant("done.");
            instance.Add(answer, await store.AppendAsync(instance.SessionId, answer, null, ct));
            return new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn);
        };
        return scheduler;
    }

    private static SubAgentScheduler Scheduler(
        TaskCompletionSource<AgentRunResult>? release = null,
        TaskCompletionSource? entered = null)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ["read"])]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { MaxSubAgentDepth = 2 });

        scheduler.Runner = (instance, message, _, _) =>
        {
            instance.Add(message, 1);
            instance.Add(ChatMessage.Assistant("done."), 2);
            if (release is null || entered is null)
            {
                return Task.FromResult(new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn));
            }

            entered.TrySetResult();
            return release.Task;
        };
        return scheduler;
    }

    private static Task<SubAgentOutcome> Spawn(SubAgentScheduler scheduler, string task) =>
        scheduler.SpawnAsync(
            "Worker",
            task,
            resumeId: null,
            new ToolContext("session", "wd", 0),
            new IgnoreSink(),
            "main",
            CancellationToken.None,
            reuse: true);

    private sealed class IgnoreSink : IAgentEventSink
    {
        public void Emit(AgentEvent value)
        {
        }
    }
}
