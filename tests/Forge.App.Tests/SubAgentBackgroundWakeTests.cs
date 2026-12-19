using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A background job started by a sub-agent reports back to the child session that ran it, not to the main owner session.
/// When the child is idle the scheduler wakes it for another round and reports that round's outcome to the child's parent,
/// matching OpenCode's per-session inbox and repeated sub-agent completion reports.
/// </summary>
public sealed class SubAgentBackgroundWakeTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-subagent-wake-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_background_result_wakes_an_idle_child_and_reports_the_new_round_to_its_parent()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var events = new List<AgentEvent>();
        var scheduler = Scheduler(store, root.Id, clock, maxDepth: 2);
        scheduler.SessionEvents = events.Add;
        await scheduler.RestoreAsync(root.Id, ct);

        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        ChatMessage? received = null;
        scheduler.Runner = async (_, message, _, _) =>
        {
            received = message;
            await Task.Yield();
            return new AgentRunResult("second done", TokenUsage.Empty, StopReason.EndTurn);
        };
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        const string receiptText = "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\nhi\n</background-result>";
        var receipt = ChatMessage.Synthetic(receiptText, description: "sleep 1", source: SyntheticSources.Shell);
        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, receipt));

        var report = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(root.Id, report.ParentSessionId);
        Assert.Equal("root", report.ParentAgentId);
        Assert.Equal("Worker", report.Kind);
        Assert.Equal(SessionReplyStatus.Completed, report.Status);
        Assert.Equal("second done", report.Report);
        Assert.NotNull(received);
        Assert.Equal(MessageKind.Synthetic, received.Kind);
        Assert.Equal(SyntheticSources.Shell, received.Source);
        Assert.Equal("sleep 1", received.Description);
        var started = Assert.Single(events.OfType<AgentSubAgentStarted>());
        Assert.Equal("Worker-1", started.ChildId);
        Assert.Equal(MessageKind.Synthetic, started.MessageKind);
        Assert.Equal(SyntheticSources.Shell, started.Source);
        Assert.Equal("sleep 1", started.Description);
    }

    [Fact]
    public async Task A_result_after_a_stop_is_stored_in_the_child_history_without_waking_it()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var scheduler = Scheduler(store, root.Id, clock, maxDepth: 2);
        await scheduler.RestoreAsync(root.Id, ct);
        var runs = 0;
        scheduler.Runner = (_, _, _, _) =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(new AgentRunResult("should not run", TokenUsage.Empty, StopReason.EndTurn));
        };

        Assert.Equal(0, scheduler.StopBackgroundRuns(null));
        var receipt = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-2\" state=\"completed\">\nlate\n</background-result>",
            description: "late job",
            source: SyntheticSources.Shell);

        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, receipt));

        Assert.Equal(0, Volatile.Read(ref runs));
        var stored = await StoredMessagesAsync(store, child.Id, ct);
        var last = stored[^1];
        Assert.Equal(MessageKind.Synthetic, last.Kind);
        Assert.Equal(SyntheticSources.Shell, last.Source);
        Assert.Equal("late job", last.Description);
        Assert.True(scheduler.TryGetInstance("Worker-1", out var instance));
        Assert.Equal(MessageKind.Synthetic, instance.History[^1].Kind);
    }

    [Fact]
    public async Task A_result_arriving_at_the_end_of_a_run_drives_a_continuation_round_and_reports_again()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var scheduler = Scheduler(store, root.Id, clock, maxDepth: 2);
        await scheduler.RestoreAsync(root.Id, ct);

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = new List<ChatMessage>();
        var reports = new List<BackgroundChildReport>();
        var calls = 0;
        scheduler.Runner = async (_, message, _, token) =>
        {
            var call = Interlocked.Increment(ref calls);
            lock (inputs)
            {
                inputs.Add(message);
            }

            if (call == 1)
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                return new AgentRunResult("round 1", TokenUsage.Empty, StopReason.EndTurn);
            }

            return new AgentRunResult("round 2", TokenUsage.Empty, StopReason.EndTurn);
        };
        scheduler.BackgroundReports = report =>
        {
            lock (reports)
            {
                reports.Add(report);
                if (reports.Count == 2)
                {
                    secondReported.TrySetResult();
                }
            }

            return ValueTask.CompletedTask;
        };

        var first = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\none\n</background-result>",
            description: "first job",
            source: SyntheticSources.Shell);
        var late = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-2\" state=\"completed\">\ntwo\n</background-result>",
            description: "late job",
            source: SyntheticSources.Shell);
        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, first));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, late));
        releaseFirst.TrySetResult();

        await secondReported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(2, Volatile.Read(ref calls));
        lock (inputs)
        {
            Assert.Equal(2, inputs.Count);
            Assert.Equal("first job", inputs[0].Description);
            Assert.Equal("late job", inputs[1].Description);
            Assert.Equal(MessageKind.Synthetic, inputs[1].Kind);
            Assert.Equal(SyntheticSources.Shell, inputs[1].Source);
        }

        lock (reports)
        {
            Assert.Equal(2, reports.Count);
            Assert.Equal("round 1", reports[0].Report);
            Assert.Equal("round 2", reports[1].Report);
        }
    }

    [Fact]
    public async Task A_nested_wake_is_registered_under_its_direct_parent_session()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var parent = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var grandchild = await SeedChildAsync(store, parent.Id, "Worker-2", clock.GetUtcNow(), ct);
        var scheduler = Scheduler(store, root.Id, clock, maxDepth: 3);
        await scheduler.RestoreAsync(root.Id, ct);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Runner = async (_, _, _, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            return new AgentRunResult("grand done", TokenUsage.Empty, StopReason.EndTurn);
        };
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        try
        {
            var receipt = ChatMessage.Synthetic(
                "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\nhi\n</background-result>",
                description: "echo hi",
                source: SyntheticSources.Shell);
            Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(grandchild.Id, receipt));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Empty(scheduler.RunningBackgroundLines(root.Id));
            var line = Assert.Single(scheduler.RunningBackgroundLines(parent.Id));
            Assert.Contains(grandchild.Id, line, StringComparison.Ordinal);
        }
        finally
        {
            release.TrySetResult();
        }

        var report = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(parent.Id, report.ParentSessionId);
        Assert.Equal("Worker-1", report.ParentAgentId);
        Assert.Equal("grand done", report.Report);
    }

    [Fact]
    public async Task A_dropped_child_is_restored_from_its_store_state_and_woken_when_a_result_arrives()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var scheduler = Scheduler(store, root.Id, clock, maxDepth: 2);
        await scheduler.RestoreAsync(root.Id, ct);
        Assert.Equal(1, scheduler.TrimIdleModelSubAgents());
        Assert.False(scheduler.TryGetInstance("Worker-1", out _));

        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Runner = static (_, _, _, _) =>
            Task.FromResult(new AgentRunResult("restored done", TokenUsage.Empty, StopReason.EndTurn));
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        var receipt = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\nhi\n</background-result>",
            description: "echo hi",
            source: SyntheticSources.Shell);
        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, receipt));

        var report = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(root.Id, report.ParentSessionId);
        Assert.Equal("Worker", report.Kind);
        Assert.Equal("restored done", report.Report);
    }

    [Fact]
    public async Task A_notice_arriving_during_report_delivery_waits_for_that_report_and_drives_the_next_round_in_order()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var scheduler = Scheduler(store, root.Id, clock, maxDepth: 2);
        await scheduler.RestoreAsync(root.Id, ct);

        var firstReportStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = new List<ChatMessage>();
        var reports = new List<string>();
        scheduler.Runner = async (_, message, _, token) =>
        {
            lock (inputs)
            {
                inputs.Add(message);
            }

            await Task.Yield();
            token.ThrowIfCancellationRequested();
            return new AgentRunResult(message.Description ?? "answer", TokenUsage.Empty, StopReason.EndTurn);
        };
        scheduler.BackgroundReports = report =>
        {
            bool first;
            lock (reports)
            {
                reports.Add(report.Report);
                first = report.Report == "first job";
            }

            if (first)
            {
                firstReportStarted.TrySetResult();
                return new ValueTask(releaseFirstReport.Task.WaitAsync(TimeSpan.FromSeconds(10), ct));
            }

            secondReported.TrySetResult();
            return ValueTask.CompletedTask;
        };

        var first = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\none\n</background-result>",
            description: "first job",
            source: SyntheticSources.Shell);
        var second = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-2\" state=\"completed\">\ntwo\n</background-result>",
            description: "second job",
            source: SyntheticSources.Shell);
        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, first));
        await firstReportStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, second));
        lock (inputs)
        {
            Assert.Single(inputs);
        }

        releaseFirstReport.TrySetResult();
        await secondReported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        lock (reports)
        {
            Assert.Equal(["first job", "second job"], reports);
        }

        lock (inputs)
        {
            Assert.Equal(2, inputs.Count);
            Assert.Equal("first job", inputs[0].Description);
            Assert.Equal("second job", inputs[1].Description);
        }
    }

    [Fact]
    public async Task A_report_shaper_runs_once_on_the_final_round_after_outstanding_background_work_finishes()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var scheduler = Scheduler(store, root.Id, clock, maxDepth: 2);
        var outstanding = 1;
        scheduler.HasOutstandingBackgroundWork = _ => Volatile.Read(ref outstanding) != 0;

        var runnerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalReported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        scheduler.Runner = async (_, _, _, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                runnerStarted.TrySetResult();
                await releaseFirstRun.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                return new AgentRunResult("interim", TokenUsage.Empty, StopReason.EndTurn);
            }

            await Task.Yield();
            return new AgentRunResult("final verdict", TokenUsage.Empty, StopReason.EndTurn);
        };
        var reports = new List<BackgroundChildReport>();
        scheduler.BackgroundReports = report =>
        {
            lock (reports)
            {
                reports.Add(report);
            }

            if (report.Report == "interim")
            {
                firstReported.TrySetResult(report);
            }
            else
            {
                finalReported.TrySetResult(report);
            }

            return ValueTask.CompletedTask;
        };
        var shapeCalls = 0;
        var started = await scheduler.StartBackgroundAsync(
            "Worker",
            "review this",
            resumeId: null,
            new ToolContext(root.Id, directory, 0) { AgentId = "root", AgentName = "root" },
            NoOpAgentEventSink.Instance,
            "root",
            shapeReport: outcome =>
            {
                Interlocked.Increment(ref shapeCalls);
                return ValueTask.FromResult("shaped:" + outcome.Text);
            },
            ct: ct);
        Assert.Null(started.Refusal);
        await runnerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        releaseFirstRun.TrySetResult();

        var firstReport = await firstReported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("interim", firstReport.Report);
        Assert.Equal(0, Volatile.Read(ref shapeCalls));

        Volatile.Write(ref outstanding, 0);
        var receipt = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\ndone\n</background-result>",
            description: "job",
            source: SyntheticSources.Shell);
        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(started.ChildSessionId, receipt));

        var finalReport = await finalReported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("shaped:final verdict", finalReport.Report);
        Assert.Equal(1, Volatile.Read(ref shapeCalls));
        lock (reports)
        {
            Assert.Equal(["interim", "shaped:final verdict"], reports.Select(static report => report.Report).ToArray());
        }
    }

    private static SubAgentScheduler Scheduler(SqliteSessionStore store, string rootId, TimeProvider clock, int maxDepth) =>
        new(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
            new PromptLayers("sys", null, null),
            new PromptComposer(),
            store,
            new AgentOptions { MaxSubAgentDepth = maxDepth, SubAgentReuseClock = clock })
        {
            RootSessionId = rootId,
        };

    private async Task<SessionInfo> SeedChildAsync(
        SqliteSessionStore store,
        string parentId,
        string agentId,
        DateTimeOffset finishedAt,
        CancellationToken ct)
    {
        var child = await store.CreateAsync(
            new SessionCreate(directory, "Worker: check") { ParentSessionId = parentId, AgentKind = "Worker" },
            ct);
        await store.AppendAsync(child.Id, ChatMessage.User("initial task"), null, ct);
        await store.AppendAsync(child.Id, ChatMessage.Assistant("first done"), null, ct);
        await ((ISubAgentStateStore)store).SaveSubAgentStateAsync(
            new SubAgentState(child.Id, agentId, "Worker", new ModelSettings("m"), finishedAt)
            {
                Reusable = true,
            },
            ct);
        return child;
    }

    private static async Task<List<ChatMessage>> StoredMessagesAsync(SqliteSessionStore store, string sessionId, CancellationToken ct)
    {
        var messages = new List<ChatMessage>();
        await foreach (var row in store.ReadAsync(sessionId, 1, null, ct))
        {
            messages.Add(row.Message);
        }

        return messages;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
