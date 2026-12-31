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
        "Fix the run count in src/Forge.App/UI/Controls/ForgeTranscript.cs so the digit is centred in its badge.";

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
    public async Task Trimmed_children_answer_already_finished_to_their_own_tree_only()
    {
        var scheduler = Scheduler();
        scheduler.RootSessionId = "session";
        var own = await Spawn(scheduler, BadgeTask);
        Assert.False(own.IsError, own.Text);
        Assert.True(scheduler.TryGetInstance(own.AgentId, out var ownInstance));
        var ownSessionId = ownInstance.SessionId;

        var foreign = await scheduler.SpawnAsync(
            "Worker",
            BadgeTask,
            resumeId: null,
            new ToolContext("another", "wd", 0),
            new IgnoreSink(),
            "main",
            CancellationToken.None,
            reuse: true);
        Assert.False(foreign.IsError, foreign.Text);
        Assert.True(scheduler.TryGetInstance(foreign.AgentId, out var foreignInstance));
        var foreignSessionId = foreignInstance.SessionId;

        Assert.Equal(2, scheduler.TrimIdleModelSubAgents());
        Assert.False(scheduler.TryGetInstance(own.AgentId, out _));
        Assert.False(scheduler.TryGetInstance(foreign.AgentId, out _));

        // A live child of the same tree, the caller shape the model's tools run inside when they run in a sub-agent.
        var sibling = await Spawn(scheduler, BadgeTask);
        Assert.False(sibling.IsError, sibling.Text);
        Assert.True(scheduler.TryGetInstance(sibling.AgentId, out var siblingInstance));

        var pool = new AgentSlotPool(4);

        using (var permit = pool.TryAcquire())
        {
            Assert.NotNull(permit);
            using var root = AgentScope.Enter(NoOpAgentEventSink.Instance, "root", permit!);

            // The model's control surface still knows the dropped child by its agent id and by its child session id.
            Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.ModelControl.FollowUp(own.AgentId, "next"));
            Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.ModelControl.Steer(ownSessionId, "next"));
            Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.ModelControl.Stop(own.AgentId, null));

            // Another tree's ended child and an id never handed out stay unknown to the model.
            Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(foreign.AgentId, null));
            Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(foreignSessionId, null));
            Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop("Worker-99", null));
        }

        // A delegated child of the same tree is still that tree: it reaches its trimmed sibling, never another tree's.
        using (var permit = pool.TryAcquire())
        {
            Assert.NotNull(permit);
            using var child = AgentScope.Enter(NoOpAgentEventSink.Instance, siblingInstance, permit!);
            Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.ModelControl.FollowUp(own.AgentId, "next"));
            Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.ModelControl.Steer(ownSessionId, "next"));
            Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(foreign.AgentId, null));
            Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(foreignSessionId, null));
        }

        // A caller outside any known tree (a user-driven session's own scope resolves to nothing) reaches neither.
        using (var permit = pool.TryAcquire())
        {
            Assert.NotNull(permit);
            using var stranger = AgentScope.Enter(NoOpAgentEventSink.Instance, "stranger", permit!);
            Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(own.AgentId, null));
            Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(ownSessionId, null));
            Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(foreign.AgentId, null));
        }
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
    public async Task Trimming_keeps_the_row_reusable_so_a_restart_restores_the_child()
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
                // Dropping the idle history must not bar the child from reuse: the stored row still names it as reusable.
                Assert.True(state.Reusable);
                Assert.Equal(BadgeTask, state.Task);
                var restored = PersistentScheduler(reopened);
                await restored.RestoreAsync(rootId, CancellationToken.None);
                Assert.Single(restored.Instances);
                Assert.True(restored.IsSubAgentResumable(agentId));

                var second = await restored.SpawnAsync(
                    "Worker",
                    "Keep the badge centred.",
                    resumeId: null,
                    new ToolContext(rootId, directory, 0),
                    new IgnoreSink(),
                    "main",
                    CancellationToken.None,
                    reuse: true);
                Assert.False(second.IsError, second.Text);
                Assert.True(second.Resumed);
                Assert.Equal(agentId, second.AgentId);
                await reopened.DisposeAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_plain_spawn_after_a_trim_continues_the_trimmed_child_from_its_stored_history()
    {
        var directory = TempDirectories.Create("forge-subagent-trim-restore-");
        try
        {
            Directory.CreateDirectory(directory);
            await using var store = new SqliteSessionStore(directory);
            var root = await ((ISessionCatalog)store)
                .CreateAsync(new SessionCreate(directory, "trim restore"), CancellationToken.None);
            var scheduler = PersistentScheduler(store);
            var first = await scheduler.SpawnAsync(
                "Worker",
                BadgeTask,
                resumeId: null,
                new ToolContext(root.Id, directory, 0),
                new IgnoreSink(),
                "main",
                CancellationToken.None,
                reuse: true);
            Assert.False(first.IsError, first.Text);

            // The idle history leaves memory; the store still holds the conversation.
            Assert.Equal(1, scheduler.TrimIdleModelSubAgents());
            Assert.False(scheduler.TryGetInstance(first.AgentId, out _));

            // A plain spawn of the same kind and model identity rebuilds the child and continues its conversation.
            var second = await scheduler.SpawnAsync(
                "Worker",
                "Keep the badge centred.",
                resumeId: null,
                new ToolContext(root.Id, directory, 0),
                new IgnoreSink(),
                "main",
                CancellationToken.None,
                reuse: true);
            Assert.False(second.IsError, second.Text);
            Assert.True(second.Resumed);
            Assert.Equal(first.AgentId, second.AgentId);
            Assert.True(scheduler.TryGetInstance(first.AgentId, out var continued));
            Assert.Equal(
                [BadgeTask, "done.", "Keep the badge centred.", "done."],
                continued.History.Select(MessageText).ToArray());

            // The finished run stays reusable: being trimmed once does not bar the child from the pool for good.
            var state = Assert.Single(await ((ISubAgentStateStore)store).LoadSubAgentStatesAsync(root.Id, CancellationToken.None)).State;
            Assert.True(state.Reusable);
            Assert.Equal("Keep the badge centred.", state.Task);
            Assert.True(scheduler.IsSubAgentResumable(first.AgentId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task The_idle_limit_evicts_the_oldest_child_and_a_plain_spawn_restores_it_from_the_store()
    {
        var directory = TempDirectories.Create("forge-subagent-idle-limit-");
        try
        {
            Directory.CreateDirectory(directory);
            await using var store = new SqliteSessionStore(directory);
            var root = await ((ISessionCatalog)store)
                .CreateAsync(new SessionCreate(directory, "idle limit"), CancellationToken.None);
            var clock = new Clock();
            var scheduler = PersistentScheduler(store, clock, idleLimit: 1);
            var context = new ToolContext(root.Id, directory, 0);

            var first = await scheduler.SpawnAsync(
                "Worker", BadgeTask, resumeId: null, context, new IgnoreSink(), "main", CancellationToken.None, reuse: true);
            Assert.False(first.IsError, first.Text);
            clock.Now += TimeSpan.FromMinutes(5);

            // A different model identity starts a second child; finishing it keeps only the newest idle child in memory.
            var second = await scheduler.SpawnAsync(
                "Worker",
                "List printer queue jobs and summarize failed jobs.",
                resumeId: null,
                context,
                new IgnoreSink(),
                "main",
                CancellationToken.None,
                model: new ModelSettings("m2"),
                reuse: true);
            Assert.False(second.IsError, second.Text);
            Assert.NotEqual(first.AgentId, second.AgentId);
            Assert.False(scheduler.TryGetInstance(first.AgentId, out _));
            Assert.True(scheduler.TryGetInstance(second.AgentId, out _));
            clock.Now += TimeSpan.FromMinutes(5);

            // The first child's stored state still answers a plain spawn of its model identity.
            var third = await scheduler.SpawnAsync(
                "Worker",
                "Keep the badge centred.",
                resumeId: null,
                context,
                new IgnoreSink(),
                "main",
                CancellationToken.None,
                reuse: true);
            Assert.False(third.IsError, third.Text);
            Assert.True(third.Resumed);
            Assert.Equal(first.AgentId, third.AgentId);
            Assert.True(scheduler.TryGetInstance(first.AgentId, out var restored));
            Assert.Equal(
                [BadgeTask, "done.", "Keep the badge centred.", "done."],
                restored.History.Select(MessageText).ToArray());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task Trimming_keeps_the_most_recently_finished_children_up_to_the_keep_allowance()
    {
        var directory = TempDirectories.Create("forge-subagent-trim-keep-");
        try
        {
            Directory.CreateDirectory(directory);
            await using var store = new SqliteSessionStore(directory);
            var root = await ((ISessionCatalog)store)
                .CreateAsync(new SessionCreate(directory, "trim keep"), CancellationToken.None);
            var clock = new Clock();
            var scheduler = PersistentScheduler(store, clock);
            var context = new ToolContext(root.Id, directory, 0);
            var first = await scheduler.SpawnAsync(
                "Worker", BadgeTask, resumeId: null, context, new IgnoreSink(), "main", CancellationToken.None, reuse: true);
            Assert.False(first.IsError, first.Text);
            clock.Now += TimeSpan.FromMinutes(5);
            var second = await scheduler.SpawnAsync(
                "Worker",
                "List printer queue jobs and summarize failed jobs.",
                resumeId: null,
                context,
                new IgnoreSink(),
                "main",
                CancellationToken.None,
                model: new ModelSettings("m2"),
                reuse: true);
            Assert.False(second.IsError, second.Text);
            clock.Now += TimeSpan.FromMinutes(5);

            Assert.Equal(1, scheduler.TrimIdleModelSubAgents(keepPerSession: 1));
            Assert.False(scheduler.TryGetInstance(first.AgentId, out _));
            Assert.True(scheduler.TryGetInstance(second.AgentId, out _));
            Assert.Equal(0, scheduler.TrimIdleModelSubAgents(keepPerSession: 1));
            Assert.True(scheduler.TryGetInstance(second.AgentId, out _));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task Restored_children_keep_finished_ownership_through_expiry_prune_and_takeover()
    {
        var directory = TempDirectories.Create("forge-subagent-restore-ownership-");
        try
        {
            Directory.CreateDirectory(directory);
            var clock = new Clock();
            var now = clock.Now;
            string rootId;
            string ownId = string.Empty;
            string ownSessionId = string.Empty;
            string laterId = string.Empty;
            string laterSessionId = string.Empty;
            string foreignId = string.Empty;
            string foreignSessionId = string.Empty;

            await using (var store = new SqliteSessionStore(directory))
            {
                var root = await ((ISessionCatalog)store)
                    .CreateAsync(new SessionCreate(directory, "restore ownership"), CancellationToken.None);
                rootId = root.Id;
                var scheduler = PersistentScheduler(store, clock);
                scheduler.RootSessionId = rootId;

                var own = await scheduler.SpawnAsync(
                    "Worker",
                    BadgeTask,
                    resumeId: null,
                    new ToolContext(rootId, directory, 0),
                    new IgnoreSink(),
                    "main",
                    CancellationToken.None,
                    reuse: true);
                Assert.False(own.IsError, own.Text);
                ownId = own.AgentId;
                Assert.True(scheduler.TryGetInstance(ownId, out var ownInstance));
                ownSessionId = ownInstance.SessionId;

                clock.Now += TimeSpan.FromMinutes(30);
                // A different model keeps this a second, independent child instead of an auto-reused Worker-1.
                var later = await scheduler.SpawnAsync(
                    "Worker",
                    "List printer queue jobs and summarize failed jobs.",
                    resumeId: null,
                    new ToolContext(rootId, directory, 0),
                    new IgnoreSink(),
                    "main",
                    CancellationToken.None,
                    model: new ModelSettings("m2"),
                    reuse: true);
                Assert.False(later.IsError, later.Text);
                laterId = later.AgentId;
                Assert.NotEqual(ownId, laterId);
                Assert.True(scheduler.TryGetInstance(laterId, out var laterInstance));
                laterSessionId = laterInstance.SessionId;
                await store.DisposeAsync();
            }

            await using (var reopened = new SqliteSessionStore(directory))
            {
                // A restart at t0+50m: both children still inside the reuse window and restored from their rows.
                clock.Now = now + TimeSpan.FromMinutes(50);
                var scheduler = PersistentScheduler(reopened, clock);
                scheduler.RootSessionId = rootId;
                await scheduler.RestoreAsync(rootId, CancellationToken.None);
                Assert.True(scheduler.TryGetInstance(ownId, out _));
                Assert.True(scheduler.TryGetInstance(laterId, out _));

                // A child of another root session sharing the store: never restored here, and never this tree's to reach.
                var otherRoot = await ((ISessionCatalog)reopened)
                    .CreateAsync(new SessionCreate(directory, "other tree"), CancellationToken.None);
                var foreign = await scheduler.SpawnAsync(
                    "Worker",
                    BadgeTask,
                    resumeId: null,
                    new ToolContext(otherRoot.Id, directory, 0),
                    new IgnoreSink(),
                    "main",
                    CancellationToken.None,
                    reuse: true);
                Assert.False(foreign.IsError, foreign.Text);
                foreignId = foreign.AgentId;
                Assert.True(scheduler.TryGetInstance(foreignId, out var foreignInstance));
                foreignSessionId = foreignInstance.SessionId;

                // t0+65m: the restored child's own row has expired and the prune drops its idle instance again.
                clock.Now = now + TimeSpan.FromMinutes(65);
                Assert.False(scheduler.IsSubAgentResumable(ownId));
                Assert.False(scheduler.TryGetInstance(ownId, out _));
                Assert.True(scheduler.TryGetInstance(laterId, out _));
                Assert.True(scheduler.TryGetInstance(foreignId, out _));

                var pool = new AgentSlotPool(4);
                using (var permit = pool.TryAcquire())
                {
                    Assert.NotNull(permit);
                    using var root = AgentScope.Enter(NoOpAgentEventSink.Instance, "root", permit!);
                    Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.ModelControl.Stop(ownId, null));
                    Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.ModelControl.Steer(ownSessionId, "next"));
                    Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(foreignId, null));
                    Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(foreignSessionId, null));
                }

                using (var permit = pool.TryAcquire())
                {
                    Assert.NotNull(permit);
                    using var stranger = AgentScope.Enter(NoOpAgentEventSink.Instance, "stranger", permit!);
                    Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(ownId, null));
                    Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(ownSessionId, null));
                }

                // t0+95m: the second restored child's row has expired too, and a host takeover drops its idle instance.
                clock.Now = now + TimeSpan.FromMinutes(95);
                var rebuilt = PersistentScheduler(reopened, clock);
                rebuilt.RootSessionId = rootId;
                rebuilt.TakeOverFrom(scheduler);
                Assert.False(rebuilt.TryGetInstance(laterId, out _));

                using (var permit = pool.TryAcquire())
                {
                    Assert.NotNull(permit);
                    using var root = AgentScope.Enter(NoOpAgentEventSink.Instance, "root", permit!);
                    Assert.Equal(SubAgentControlResult.AlreadyFinished, rebuilt.ModelControl.Stop(laterId, null));
                    Assert.Equal(SubAgentControlResult.AlreadyFinished, rebuilt.ModelControl.Steer(laterSessionId, "next"));
                    Assert.Equal(SubAgentControlResult.AlreadyFinished, rebuilt.ModelControl.Stop(laterSessionId, null));
                    Assert.Equal(SubAgentControlResult.AlreadyFinished, rebuilt.ModelControl.Stop(ownId, null));
                    Assert.Equal(SubAgentControlResult.NotFound, rebuilt.ModelControl.Stop(foreignId, null));
                }

                using (var permit = pool.TryAcquire())
                {
                    Assert.NotNull(permit);
                    using var stranger = AgentScope.Enter(NoOpAgentEventSink.Instance, "stranger", permit!);
                    Assert.Equal(SubAgentControlResult.NotFound, rebuilt.ModelControl.Stop(laterId, null));
                    Assert.Equal(SubAgentControlResult.NotFound, rebuilt.ModelControl.Stop(laterSessionId, null));
                }

                await reopened.DisposeAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    private static SubAgentScheduler PersistentScheduler(
        SqliteSessionStore store,
        TimeProvider? clock = null,
        int idleLimit = AgentOptions.DefaultSubAgentIdleLimit)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            store,
            new AgentOptions
            {
                MaxSubAgentDepth = 2,
                SubAgentReuseClock = clock ?? TimeProvider.System,
                SubAgentIdleLimit = idleLimit,
            });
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
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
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

    private static string MessageText(ChatMessage message) =>
        string.Concat(message.Content.OfType<TextBlock>().Select(static block => block.Text));

    private sealed class IgnoreSink : IAgentEventSink
    {
        public void Emit(AgentEvent value)
        {
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
