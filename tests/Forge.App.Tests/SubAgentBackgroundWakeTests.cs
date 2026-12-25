using System.Runtime.CompilerServices;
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
    public async Task The_live_run_set_never_reads_quiet_while_a_finished_child_hands_over_to_its_next_round()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var scheduler = Scheduler(store, root.Id, clock, maxDepth: 2);
        await scheduler.RestoreAsync(root.Id, ct);

        // Every announcement of a possible change records what the tree's live-run check reads at that moment: a quiet
        // reading before the work is really over is what makes a still-working session announce itself as finished.
        var observed = new List<bool>();
        var quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.LiveRunsChanged += () =>
        {
            var live = scheduler.HasLiveRuns;
            lock (observed)
            {
                observed.Add(live);
            }

            if (!live)
            {
                quiet.TrySetResult();
            }
        };

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        scheduler.Runner = async (_, _, _, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                return new AgentRunResult("round 1", TokenUsage.Empty, StopReason.EndTurn);
            }

            return new AgentRunResult("round 2", TokenUsage.Empty, StopReason.EndTurn);
        };
        var reports = new List<string>();
        scheduler.BackgroundReports = report =>
        {
            lock (reports)
            {
                reports.Add(report.Report);
                if (reports.Count == 2)
                {
                    secondReported.TrySetResult();
                }
            }

            return ValueTask.CompletedTask;
        };

        var first = ChatMessage.Synthetic(
            "&lt;background-result kind=\"shell\" id=\"shell-1\" state=\"completed\"&gt;\none\n&lt;/background-result&gt;",
            description: "first job",
            source: SyntheticSources.Shell);
        var late = ChatMessage.Synthetic(
            "&lt;background-result kind=\"shell\" id=\"shell-2\" state=\"completed\"&gt;\ntwo\n&lt;/background-result&gt;",
            description: "late job",
            source: SyntheticSources.Shell);
        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, first));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, late));
        releaseFirst.TrySetResult();

        await secondReported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await quiet.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        lock (reports)
        {
            Assert.Equal(["round 1", "round 2"], reports);
        }

        // Two rounds ran, and the reading stayed live from the first spawn until the last round was over: the stretch
        // between a run leaving the live set and the continuation round it wakes being registered must not read quiet.
        lock (observed)
        {
            var quietAt = observed.IndexOf(false);
            Assert.True(quietAt >= 0, "the run set must read quiet once the last round is over");
            Assert.DoesNotContain(true, observed.Skip(quietAt));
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
                return ValueTask.FromResult<string?>("shaped:" + outcome.Text);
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

    [Fact]
    public async Task A_stop_scoped_to_another_session_does_not_suppress_an_idle_childs_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var scheduler = Scheduler(store, root.Id, clock, maxDepth: 2);
        await scheduler.RestoreAsync(root.Id, ct);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Runner = static (_, _, _, _) =>
            Task.FromResult(new AgentRunResult("woke", TokenUsage.Empty, StopReason.EndTurn));
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        Assert.Equal(0, scheduler.StopBackgroundRuns("other-session"));
        var receipt = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\nhi\n</background-result>",
            description: "echo hi",
            source: SyntheticSources.Shell);

        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, receipt));
        var report = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("woke", report.Report);
    }

    [Fact]
    public async Task A_stop_scoped_to_the_owning_session_suppresses_its_childs_wake()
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

        Assert.Equal(0, scheduler.StopBackgroundRuns(root.Id));
        var receipt = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\nlate\n</background-result>",
            description: "late job",
            source: SyntheticSources.Shell);

        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, receipt));
        Assert.Equal(0, Volatile.Read(ref runs));
        var stored = await StoredMessagesAsync(store, child.Id, ct);
        Assert.Equal("late job", stored[^1].Description);
    }

    [Fact]
    public async Task A_wake_notice_is_persisted_before_the_wake_round_starts()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var scheduler = Scheduler(store, root.Id, clock, maxDepth: 2);
        await scheduler.RestoreAsync(root.Id, ct);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? storedBeforeRun = null;
        scheduler.Runner = async (_, _, _, _) =>
        {
            var rows = await StoredMessagesAsync(store, child.Id, ct);
            storedBeforeRun = rows[^1].Description;
            return new AgentRunResult("done", TokenUsage.Empty, StopReason.EndTurn);
        };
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
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal("echo hi", storedBeforeRun);
        var stored = await StoredMessagesAsync(store, child.Id, ct);
        Assert.Single(stored, message => message.Description == "echo hi");
        Assert.True(scheduler.TryGetInstance("Worker-1", out var instance));
        Assert.Single(instance.History, message => message.Description == "echo hi");
    }

    [Fact]
    public async Task A_stopped_childs_wake_suppression_survives_prompt_takeover()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var previous = Scheduler(store, root.Id, clock, maxDepth: 2);
        await previous.RestoreAsync(root.Id, ct);
        Assert.Equal(0, previous.StopBackgroundRuns(root.Id));

        var scheduler = Scheduler(store, root.Id, clock, maxDepth: 2);
        scheduler.TakeOverFrom(previous);
        var runs = 0;
        scheduler.Runner = (_, _, _, _) =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(new AgentRunResult("should not run", TokenUsage.Empty, StopReason.EndTurn));
        };
        var receipt = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\nlate\n</background-result>",
            description: "late job",
            source: SyntheticSources.Shell);

        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(child.Id, receipt));
        Assert.Equal(0, Volatile.Read(ref runs));
        var stored = await StoredMessagesAsync(store, child.Id, ct);
        Assert.Equal("late job", stored[^1].Description);
    }

    [Fact]
    public async Task A_scoped_stop_of_a_nested_childs_direct_parent_suppresses_its_wake()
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
        var runs = 0;
        scheduler.Runner = (_, _, _, _) =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(new AgentRunResult("should not run", TokenUsage.Empty, StopReason.EndTurn));
        };

        Assert.Equal(0, scheduler.StopBackgroundRuns(parent.Id));
        var receipt = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\nlate\n</background-result>",
            description: "late job",
            source: SyntheticSources.Shell);

        Assert.True(await scheduler.TryDeliverSyntheticToChildAsync(grandchild.Id, receipt));
        Assert.Equal(0, Volatile.Read(ref runs));
        var stored = await StoredMessagesAsync(store, grandchild.Id, ct);
        Assert.Equal("late job", stored[^1].Description);
    }

    [Fact]
    public async Task A_wake_round_persists_a_queued_redirect_as_its_own_message()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var rootEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRoot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new QueuedRedirectProvider(rootEntered, releaseRoot);
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions { MaxParallelSubAgents = 1, SubAgentReuseClock = clock },
        });
        var rootAgent = host.CreateRoot(root.Id, directory);
        await host.RestoreSubAgentsAsync(root.Id, ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SubAgents.SessionEvents = value =>
        {
            if (value is AgentSubAgentStarted { ChildId: "Worker-1" })
            {
                started.TrySetResult();
            }
        };
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SubAgents.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };
        var rootTurn = Task.Run(async () =>
        {
            await foreach (var _ in host.RunAsync(rootAgent, "hold the slot", ct).ConfigureAwait(false))
            {
            }
        }, ct);

        try
        {
            await rootEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var receipt = ChatMessage.Synthetic(
                "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\nhi\n</background-result>",
                description: "echo hi",
                source: SyntheticSources.Shell);
            Assert.True(await host.SubAgents.TryDeliverSyntheticToChildAsync(child.Id, receipt));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(SubAgentControlResult.Accepted, host.SubAgentControl.Steer("Worker-1", "redirect after wait"));
        }
        finally
        {
            releaseRoot.TrySetResult();
        }

        await rootTurn.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var report = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("woke after redirect", report.Report);

        var stored = await StoredMessagesAsync(store, child.Id, ct);
        var noticeIndex = stored.FindIndex(static message => message.Description == "echo hi");
        var redirectIndex = stored.FindIndex(static message => message.Role == MessageRole.User
            && message.Content.OfType<TextBlock>().Any(static block => block.Text == "redirect after wait"));
        Assert.True(noticeIndex >= 0, "the wake notice is missing from the stored history");
        Assert.True(redirectIndex > noticeIndex, "the queued redirect is missing or precedes the wake notice");
        Assert.Single(stored, static message => message.Description == "echo hi");
        Assert.Single(stored, static message => message.Content.OfType<TextBlock>().Any(static block => block.Text == "redirect after wait"));
        lock (provider.ChildRequests)
        {
            var request = Assert.Single(provider.ChildRequests);
            var messages = request.Messages.ToList();
            var noticeAt = messages.FindIndex(static message => message.Description == "echo hi");
            var redirectAt = messages.FindIndex(static message => message.Role == MessageRole.User
                && message.Content.OfType<TextBlock>().Any(static block => block.Text == "redirect after wait"));
            Assert.True(noticeAt >= 0 && redirectAt > noticeAt, "the wake request must carry the notice before the queued redirect");
        }
    }

    [Fact]
    public async Task A_real_loop_wake_round_sees_the_persisted_notice_once()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await SeedChildAsync(store, root.Id, "Worker-1", clock.GetUtcNow(), ct);
        var provider = new WakeProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
        });
        host.CreateRoot(root.Id, directory);
        await host.RestoreSubAgentsAsync(root.Id, ct);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SubAgents.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        var receipt = ChatMessage.Synthetic(
            "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">\nhi\n</background-result>",
            description: "echo hi",
            source: SyntheticSources.Shell);
        Assert.True(await host.SubAgents.TryDeliverSyntheticToChildAsync(child.Id, receipt));

        var report = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("woke", report.Report);
        var stored = await StoredMessagesAsync(store, child.Id, ct);
        var persisted = Assert.Single(stored, static message => message.Description == "echo hi");
        Assert.Equal(MessageKind.Synthetic, persisted.Kind);
        Assert.Equal(SyntheticSources.Shell, persisted.Source);
        lock (provider.Requests)
        {
            var request = Assert.Single(provider.Requests);
            Assert.Single(request.Messages, static message => message.Description == "echo hi");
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

    private sealed class WakeProvider : IChatProvider
    {
        public List<ChatRequest> Requests { get; } = [];

        public string Id => "wake";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            lock (Requests)
            {
                Requests.Add(request);
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("woke")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class QueuedRedirectProvider(TaskCompletionSource rootEntered, TaskCompletionSource releaseRoot) : IChatProvider
    {
        public List<ChatRequest> ChildRequests { get; } = [];

        public string Id => "queued-redirect";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (request.Messages.Any(static message => message.Role == MessageRole.User
                && message.Content.OfType<TextBlock>().Any(static block => block.Text == "hold the slot")))
            {
                rootEntered.TrySetResult();
                await releaseRoot.Task.WaitAsync(ct);
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("root done")]),
                    TokenUsage.Empty,
                    StopReason.EndTurn);
                yield break;
            }

            lock (ChildRequests)
            {
                ChildRequests.Add(request);
            }

            var redirected = request.Messages.Any(static message => message.Role == MessageRole.User
                && message.Content.OfType<TextBlock>().Any(static block => block.Text == "redirect after wait"));
            await Task.CompletedTask;
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(redirected ? "woke after redirect" : "woke without redirect")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
