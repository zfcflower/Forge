using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A <c>resumeId</c> names a child, so it continues that child even after the scheduler stopped holding it: memory pressure
/// dropped its history, its reuse window closed, or the id was written the way a model writes it. The reuse window still
/// bounds the automatic pick, and a child of another session's tree stays unreachable.
/// </summary>
public sealed class SubAgentResumeByIdTests : IDisposable
{
    private const string BadgeTask =
        "Fix the run count in src/Forge.App/Views/SubAgentView.axaml so the digit is centred in its badge.";

    private readonly string directory = TempDirectories.Create("forge-subagent-resume-id-");


    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_child_dropped_under_memory_pressure_is_continued_by_its_id_from_the_store()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "pressure"), ct);
        var scheduler = Scheduler(store, new Clock());

        var first = await Spawn(scheduler, root.Id, "Worker", BadgeTask, ct);
        Assert.False(first.IsError, first.Text);
        Assert.Equal(1, scheduler.TrimIdleModelSubAgents());
        Assert.False(scheduler.TryGetInstance(first.AgentId, out _));

        var second = await Spawn(scheduler, root.Id, "Worker", "Keep the badge centred.", ct, resumeId: first.AgentId);

        Assert.False(second.IsError, second.Text);
        Assert.Equal(first.AgentId, second.AgentId);
        Assert.True(scheduler.TryGetInstance(first.AgentId, out var continued));

        // The child came back with its own conversation, not as a fresh child handed the same id.
        Assert.Equal(
            [BadgeTask, "done.", "Keep the badge centred.", "done."],
            continued.History.Select(MessageText).ToArray());
    }

    [Fact]
    public async Task An_id_past_its_reuse_window_still_resumes_explicitly_while_the_automatic_pick_stays_off()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new Clock();
        await using var store = new SqliteSessionStore(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "window"), ct);
        var scheduler = Scheduler(store, clock);

        var first = await Spawn(scheduler, root.Id, "Worker", BadgeTask, ct);
        Assert.False(first.IsError, first.Text);

        // Past the window the child is no longer the automatic pick's business: the spawn starts a fresh child.
        clock.Now += TimeSpan.FromHours(2);
        var automatic = await Spawn(scheduler, root.Id, "Worker", "Write the release notes for the next version.", ct);
        Assert.False(automatic.IsError, automatic.Text);
        Assert.False(automatic.Resumed);
        Assert.NotEqual(first.AgentId, automatic.AgentId);

        // The id its parent names is a different matter: it still continues that conversation from the store.
        var explicitResume = await Spawn(scheduler, root.Id, "Worker", "Keep the badge centred.", ct, resumeId: first.AgentId);
        Assert.False(explicitResume.IsError, explicitResume.Text);
        Assert.Equal(first.AgentId, explicitResume.AgentId);
        Assert.True(scheduler.TryGetInstance(first.AgentId, out var continued));
        Assert.Equal(BadgeTask, MessageText(continued.History[0]));
    }

    [Fact]
    public async Task A_resumed_id_is_matched_without_case_and_the_tool_trims_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "case"), ct);
        var scheduler = Scheduler(store, new Clock());
        var reports = new ReportQueue();
        scheduler.BackgroundReports = reports.Enqueue;

        var pool = new AgentSlotPool(4);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var context = new ToolContext(root.Id, directory) { AgentId = "main", AgentName = "main", MessageSeq = 1 };
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: null, reviewArguments: false);

        var firstReport = reports.Next(ct);
        var started = await tool.InvokeAsync(
            new ToolCall("c1", SpawnAgentTool.Name, $$"""{"kind":"Worker","task":"{{BadgeTask}}"}"""),
            context,
            ct);
        Assert.False(started.IsError, started.Content);
        await firstReport;

        // A model writes the id, and it writes it with the whitespace around it the other optional strings tolerate.
        var secondReport = reports.Next(ct);
        var resumed = await tool.InvokeAsync(
            new ToolCall("c2", SpawnAgentTool.Name, """{"kind":"Worker","task":"Keep the badge centred.","resumeId":" worker-1 "}"""),
            context,
            ct);

        Assert.False(resumed.IsError, resumed.Content);
        Assert.StartsWith("Resumed Worker 'Worker-1'", resumed.Content, StringComparison.Ordinal);
        await secondReport;

        // An id nobody ever issued is still an id that does not exist.
        var unknown = await tool.InvokeAsync(
            new ToolCall("c3", SpawnAgentTool.Name, """{"kind":"Worker","task":"Keep the badge centred.","resumeId":"Worker-77"}"""),
            context,
            ct);
        Assert.True(unknown.IsError);
        Assert.Equal("No sub-agent with id 'Worker-77' exists.", unknown.Content);
    }

    [Fact]
    public async Task A_trimmed_child_is_resumed_from_the_store_by_its_session_id_written_with_other_case_and_spaces()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "trimmed-id"), ct);
        var scheduler = Scheduler(store, new Clock());
        var reports = new ReportQueue();
        scheduler.BackgroundReports = reports.Enqueue;

        var pool = new AgentSlotPool(4);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var context = new ToolContext(root.Id, directory) { AgentId = "main", AgentName = "main", MessageSeq = 1 };
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: null, reviewArguments: false);

        var firstReport = reports.Next(ct);
        var started = await tool.InvokeAsync(
            new ToolCall("c1", SpawnAgentTool.Name, $$"""{"kind":"Worker","task":"{{BadgeTask}}"}"""),
            context,
            ct);
        Assert.False(started.IsError, started.Content);
        await firstReport;
        Assert.True(scheduler.TryGetInstance("Worker-1", out var child));

        // The roster drops the idle child; only the store still knows which conversation the id names.
        Assert.Equal(1, scheduler.TrimIdleModelSubAgents());
        Assert.False(scheduler.TryGetInstance("Worker-1", out _));

        var sessionId = child.SessionId.ToUpperInvariant();
        var secondReport = reports.Next(ct);
        var resumed = await tool.InvokeAsync(
            new ToolCall("c2", SpawnAgentTool.Name, $$"""{"kind":"Worker","task":"Keep the badge centred.","resumeId":" {{sessionId}} "}"""),
            context,
            ct);

        Assert.False(resumed.IsError, resumed.Content);
        Assert.StartsWith("Resumed Worker 'Worker-1'", resumed.Content, StringComparison.Ordinal);
        Assert.Contains("restored from saved history", resumed.Content, StringComparison.Ordinal);
        await secondReport;
        Assert.True(scheduler.TryGetInstance("Worker-1", out var continued));
        Assert.Equal(child.SessionId, continued.SessionId);
        Assert.Equal(
            [BadgeTask, "done.", "Keep the badge centred.", "done."],
            continued.History.Select(MessageText).ToArray());
    }

    [Fact]
    public async Task A_trimmed_child_of_another_kind_is_refused_before_its_history_is_read()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "other-kind"), ct);
        var scheduler = Scheduler(store, new Clock());

        var first = await Spawn(scheduler, root.Id, "Worker", BadgeTask, ct);
        Assert.False(first.IsError, first.Text);
        Assert.Equal(1, scheduler.TrimIdleModelSubAgents());

        var wrongKind = await Spawn(scheduler, root.Id, "Scout", "Inspect the badge styles.", ct, resumeId: first.AgentId);

        Assert.True(wrongKind.IsError);
        Assert.Equal($"Sub-agent '{first.AgentId}' is a Worker, not a Scout.", wrongKind.Text);
        Assert.False(scheduler.TryGetInstance(first.AgentId, out _));
    }

    [Fact]
    public async Task A_stored_child_that_never_spoke_is_still_continued_by_its_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new Clock();
        await using var store = new SqliteSessionStore(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "silent"), ct);
        var child = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "Worker: stopped before answering")
            {
                ParentSessionId = root.Id,
                AgentKind = "Worker",
                Task = "Stopped before answering.",
            },
            ct);
        await store.AppendAsync(child.Id, ChatMessage.User("Stopped before answering."), null, ct);
        await ((ISubAgentStateStore)store).SaveSubAgentStateAsync(
            new SubAgentState(child.Id, "Worker-1", "Worker", new ModelSettings("m"), clock.Now - TimeSpan.FromMinutes(5)),
            ct);
        var scheduler = Scheduler(store, clock);

        // The row holds the task and nothing the child ever said; the resume the id names still continues it, the way a
        // child still on the roster would be continued.
        var resumed = await Spawn(scheduler, root.Id, "Worker", "Keep the badge centred.", ct, resumeId: "Worker-1");

        Assert.False(resumed.IsError, resumed.Text);
        Assert.Equal("Worker-1", resumed.AgentId);
        Assert.True(scheduler.TryGetInstance("Worker-1", out var continued));
        Assert.Equal(child.Id, continued.SessionId);
        Assert.Equal(
            ["Stopped before answering.", "Keep the badge centred.", "done."],
            continued.History.Select(MessageText).ToArray());
    }

    [Fact]
    public async Task A_child_of_another_sessions_tree_is_not_reachable_by_its_id()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var owner = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "owner"), ct);
        var other = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "other"), ct);
        var scheduler = Scheduler(store, new Clock());

        var child = await Spawn(scheduler, owner.Id, "Worker", BadgeTask, ct);
        Assert.False(child.IsError, child.Text);

        // The store restore of the explicit id looks only inside the caller's own tree, so another session's child stays
        // exactly as invisible as an id that never existed.
        var foreign = await Spawn(scheduler, other.Id, "Worker", "Keep the badge centred.", ct, resumeId: child.AgentId);

        Assert.True(foreign.IsError);
        Assert.Equal($"No sub-agent with id '{child.AgentId}' exists.", foreign.Text);
    }

    [Fact]
    public async Task The_store_finds_one_child_by_agent_id_or_session_id_without_regard_to_case()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var states = (ISubAgentStateStore)store;
        var owner = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "lookup"), ct);
        var other = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "elsewhere"), ct);
        var child = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "Worker: fix the badge.") { ParentSessionId = owner.Id, AgentKind = "Worker", Task = "fix the badge." },
            ct);
        var foreign = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "Worker: release notes.") { ParentSessionId = other.Id, AgentKind = "Worker", Task = "release notes." },
            ct);
        var finishedAt = new DateTimeOffset(2026, 11, 24, 12, 30, 0, TimeSpan.Zero);
        await states.SaveSubAgentStateAsync(
            new SubAgentState(child.Id, "Worker-1", "Worker", new ModelSettings("m", ThinkingEffort.High, 4096), finishedAt)
            {
                Reusable = false,
            },
            ct);
        await states.SaveSubAgentStateAsync(
            new SubAgentState(foreign.Id, "Worker-1", "Worker", new ModelSettings("m"), finishedAt),
            ct);

        var byAgentId = await states.FindSubAgentStateAsync(owner.Id, "worker-1", ct);

        Assert.NotNull(byAgentId);
        Assert.Equal(child.Id, byAgentId.State.SessionId);
        Assert.Equal("Worker-1", byAgentId.State.AgentId);
        Assert.Equal("Worker", byAgentId.State.Kind);
        Assert.Equal(new ModelSettings("m", ThinkingEffort.High, 4096), byAgentId.State.Model);
        Assert.Equal(finishedAt, byAgentId.State.FinishedAt);
        Assert.False(byAgentId.State.Reusable);
        Assert.Equal(owner.Id, byAgentId.OwningSession);
        Assert.Equal(1, byAgentId.Depth);

        // The child session id names the same row, written in other case.
        var bySessionId = await states.FindSubAgentStateAsync(owner.Id, child.Id.ToUpperInvariant(), ct);
        Assert.NotNull(bySessionId);
        Assert.Equal(child.Id, bySessionId.State.SessionId);

        // Another session's child and an id nobody stored are both absent from this tree.
        Assert.Null(await states.FindSubAgentStateAsync(owner.Id, foreign.Id, ct));
        Assert.Null(await states.FindSubAgentStateAsync(owner.Id, "Worker-44", ct));
    }

    [Fact]
    public async Task The_model_control_lists_the_sessions_running_and_continuable_children_only()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "list"), ct);
        var other = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "other list"), ct);
        var scheduler = Scheduler(store, new Clock());
        scheduler.RootSessionId = root.Id;

        var worker = await Spawn(scheduler, root.Id, "Worker", BadgeTask, ct);
        Assert.False(worker.IsError, worker.Text);
        var foreign = await Spawn(scheduler, other.Id, "Worker", BadgeTask, ct);
        Assert.False(foreign.IsError, foreign.Text);

        var pool = new AgentSlotPool(4);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using (AgentScope.Enter(NoOpAgentEventSink.Instance, "root", permit!))
        {
            var item = Assert.Single(await scheduler.ModelControl.ListAsync(ct));
            Assert.Equal(worker.AgentId, item.AgentId);
            Assert.Equal("Worker", item.Kind);
            Assert.Equal(new ModelSettings("m"), item.Model);
            Assert.False(item.Running);
            Assert.True(item.InMemory);
            Assert.NotNull(item.FinishedAt);
            Assert.Equal(BadgeTask, item.Task);
        }

        // Dropped from memory, the same child is still listed - now as stored (rebuilt on demand when resumed).
        Assert.Equal(2, scheduler.TrimIdleModelSubAgents());
        using (AgentScope.Enter(NoOpAgentEventSink.Instance, "root", permit!))
        {
            var item = Assert.Single(await scheduler.ModelControl.ListAsync(ct));
            Assert.Equal(worker.AgentId, item.AgentId);
            Assert.False(item.InMemory);
            Assert.Equal(BadgeTask, item.Task);
        }

        // A caller outside this tree reaches nothing.
        using (AgentScope.Enter(NoOpAgentEventSink.Instance, "stranger", permit!))
        {
            Assert.Empty(await scheduler.ModelControl.ListAsync(ct));
        }
    }

    private static SubAgentScheduler Scheduler(SqliteSessionStore store, TimeProvider clock)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog(
            [
                new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"])),
                new AgentDefinition("Scout", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"])),
            ]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            store,
            new AgentOptions { SubAgentReuseClock = clock, MaxSubAgentDepth = 2 });

        // The loop persists what it runs: without that the store has no conversation to hand back to a resumed child.
        scheduler.Runner = async (instance, message, _, ct) =>
        {
            instance.Add(message, await store.AppendAsync(instance.SessionId, message, null, ct));
            var answer = ChatMessage.Assistant("done.");
            instance.Add(answer, await store.AppendAsync(instance.SessionId, answer, null, ct));
            return new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn);
        };
        return scheduler;
    }

    private Task<SubAgentOutcome> Spawn(
        SubAgentScheduler scheduler,
        string rootSessionId,
        string kind,
        string task,
        CancellationToken ct,
        string? resumeId = null) =>
        scheduler.SpawnAsync(
            kind,
            task,
            resumeId: resumeId,
            new ToolContext(rootSessionId, directory, 0),
            new IgnoreSink(),
            "main",
            ct,
            reuse: true);

    private static string MessageText(ChatMessage message) =>
        string.Concat(message.Content.OfType<TextBlock>().Select(static block => block.Text));

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Hands out one awaited completion per background report, so a test waits for the child it just started.</summary>
    private sealed class ReportQueue
    {
        private readonly Queue<TaskCompletionSource> waiters = new();

        public ValueTask Enqueue(BackgroundChildReport report)
        {
            lock (waiters)
            {
                waiters.Dequeue().TrySetResult();
            }

            return ValueTask.CompletedTask;
        }

        public Task Next(CancellationToken ct)
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (waiters)
            {
                waiters.Enqueue(source);
            }

            return source.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    private sealed class IgnoreSink : IAgentEventSink
    {
        public void Emit(AgentEvent value)
        {
        }
    }
}
