using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// OpenCode's <c>compaction_jobs</c> metadata: direct active child sessions, running ones listed in full, idle ones limited
/// to the ten most recently active, titles cleaned and cut to 120 characters, automation sessions omitted unless delegated,
/// and a child with its own background shell/Code Mode work listed as running.
/// </summary>
public sealed class CompactionJobsTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-compaction-jobs-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Metadata_lists_running_and_recent_idle_children_with_cleaned_titles_and_no_background_jobs()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "root", Ct);
        var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var longTitle = await store.CreateAsync(
            new SessionCreate(directory, "  " + new string('x', 130) + "  ") { ParentSessionId = root.Id, AgentKind = "Worker" },
            Ct);
        await store.TouchAsync(longTitle.Id, baseTime.AddMinutes(30), Ct);
        var cleanTitle = await store.CreateAsync(
            new SessionCreate(directory, "  Hello   world  ") { ParentSessionId = root.Id, AgentKind = "Scout" },
            Ct);
        await store.TouchAsync(cleanTitle.Id, baseTime.AddMinutes(29), Ct);

        var idle = new List<SessionInfo>();
        for (var index = 0; index < 10; index++)
        {
            var child = await store.CreateAsync(
                new SessionCreate(directory, $"idle {index}") { ParentSessionId = root.Id, AgentKind = "Worker" },
                Ct);
            await store.TouchAsync(child.Id, baseTime.AddMinutes(index), Ct);
            idle.Add(child);
        }

        var automation = await store.CreateAsync(
            new SessionCreate(directory, "automation child")
            {
                ParentSessionId = root.Id,
                AgentKind = "Worker",
                AutomationId = "automation-1",
                AutomationRunId = "run-1",
            },
            Ct);
        await store.TouchAsync(automation.Id, baseTime.AddMinutes(40), Ct);

        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
            new PromptLayers("sys", null, null),
            new PromptComposer(),
            store,
            new AgentOptions { MaxSubAgentDepth = 2 })
        {
            RootSessionId = root.Id,
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Runner = async (_, _, _, _) =>
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return new AgentRunResult("done", TokenUsage.Empty, StopReason.EndTurn);
        };
        var runningTask = scheduler.SpawnAsync(
            "Worker",
            "long running task",
            resumeId: null,
            new ToolContext(root.Id, directory, 0),
            NoOpAgentEventSink.Instance,
            "root",
            Ct);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            var metadata = await scheduler.CompactionMetadataAsync(root.Id, Ct);

            using var document = JsonDocument.Parse(metadata);
            Assert.False(document.RootElement.TryGetProperty("background", out _));
            var entries = document.RootElement.GetProperty("subagents").EnumerateArray().ToList();
            Assert.Equal(11, entries.Count);

            var running = entries[0];
            Assert.Equal("running", running.GetProperty("status").GetString());
            Assert.Equal("Worker", running.GetProperty("agent").GetString());
            Assert.Contains("long running task", running.GetProperty("title").GetString(), StringComparison.Ordinal);

            var idleEntries = entries.Skip(1).ToList();
            Assert.All(idleEntries, static entry => Assert.Equal("idle", entry.GetProperty("status").GetString()));
            Assert.Equal("Scout", idleEntries[1].GetProperty("agent").GetString());
            Assert.Equal("Hello world", idleEntries[1].GetProperty("title").GetString());
            var truncated = idleEntries[0].GetProperty("title").GetString()!;
            Assert.Equal(120, truncated.Length);
            Assert.Equal(new string('x', 119) + "…", truncated);
            Assert.DoesNotContain(idleEntries, entry => entry.GetProperty("id").GetString() == automation.Id);
            Assert.DoesNotContain(idleEntries, entry => entry.GetProperty("id").GetString() == idle[0].Id);
            Assert.DoesNotContain(idleEntries, entry => entry.GetProperty("id").GetString() == idle[1].Id);
        }
        finally
        {
            release.TrySetResult();
            await runningTask;
        }
    }

    [Fact]
    public async Task An_automation_child_is_listed_while_delegated_as_a_background_subagent()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "root", Ct);
        var child = await store.CreateAsync(
            new SessionCreate(directory, "automation work")
            {
                ParentSessionId = root.Id,
                AgentKind = "Worker",
                AutomationId = "automation-1",
                AutomationRunId = "run-1",
            },
            Ct);
        await store.AppendAsync(child.Id, ChatMessage.User("do the work"), null, Ct);
        await store.AppendAsync(child.Id, ChatMessage.Assistant("done"), null, Ct);
        var clock = new FixedClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await ((ISubAgentStateStore)store).SaveSubAgentStateAsync(
            new SubAgentState(child.Id, "Worker-1", "Worker", new ModelSettings("m"), clock.GetUtcNow())
            {
                Reusable = true,
            },
            Ct);

        var scheduler = Scheduler(store, root.Id, clock);
        await scheduler.RestoreAsync(root.Id, Ct);
        Assert.True(scheduler.TryGetInstance("Worker-1", out _));
        Assert.Equal(string.Empty, await scheduler.CompactionMetadataAsync(root.Id, Ct));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Runner = async (_, _, _, _) =>
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return new AgentRunResult("done", TokenUsage.Empty, StopReason.EndTurn);
        };

        var spawn = await scheduler.StartBackgroundAsync(
            "Worker",
            "continue the work",
            resumeId: "Worker-1",
            new ToolContext(root.Id, directory, 0),
            NoOpAgentEventSink.Instance,
            "root",
            onCompleted: () => completed.TrySetResult(),
            ct: Ct);
        try
        {
            Assert.Null(spawn.Refusal);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            var metadata = await scheduler.CompactionMetadataAsync(root.Id, Ct);

            using var document = JsonDocument.Parse(metadata);
            var entry = Assert.Single(document.RootElement.GetProperty("subagents").EnumerateArray());
            Assert.Equal(child.Id, entry.GetProperty("id").GetString());
            Assert.Equal("Worker", entry.GetProperty("agent").GetString());
            Assert.Equal("running", entry.GetProperty("status").GetString());
        }
        finally
        {
            release.TrySetResult();
            if (spawn.Refusal is null)
            {
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            }
        }
    }

    [Fact]
    public async Task Running_children_are_all_listed_before_idle_ones_within_the_twenty_entry_cap()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "root", Ct);
        var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var idle = new List<SessionInfo>();
        for (var index = 0; index < 12; index++)
        {
            var child = await store.CreateAsync(
                new SessionCreate(directory, $"idle {index}") { ParentSessionId = root.Id, AgentKind = "Worker" },
                Ct);
            await store.TouchAsync(child.Id, baseTime.AddMinutes(index), Ct);
            idle.Add(child);
        }

        var scheduler = Scheduler(store, root.Id);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedCount = 0;
        scheduler.Runner = async (_, _, _, _) =>
        {
            await release.Task.ConfigureAwait(false);
            return new AgentRunResult("done", TokenUsage.Empty, StopReason.EndTurn);
        };
        var running = new List<string>();
        try
        {
            for (var index = 0; index < 12; index++)
            {
                var spawn = await scheduler.StartBackgroundAsync(
                    "Worker",
                    $"running {index}",
                    resumeId: null,
                    new ToolContext(root.Id, directory, 0),
                    NoOpAgentEventSink.Instance,
                    "root",
                    reuse: false,
                    onCompleted: () =>
                    {
                        if (Interlocked.Increment(ref completedCount) == 12)
                        {
                            completed.TrySetResult();
                        }
                    },
                    ct: Ct);
                Assert.Null(spawn.Refusal);
                running.Add(spawn.ChildSessionId);
            }

            var metadata = await scheduler.CompactionMetadataAsync(root.Id, Ct);

            using var document = JsonDocument.Parse(metadata);
            var entries = document.RootElement.GetProperty("subagents").EnumerateArray().ToList();
            Assert.Equal(20, entries.Count);
            var runningEntries = entries.Take(12).ToList();
            Assert.All(runningEntries, static entry => Assert.Equal("running", entry.GetProperty("status").GetString()));
            Assert.Equal(
                running.Order(StringComparer.Ordinal),
                runningEntries.Select(static entry => entry.GetProperty("id").GetString()!).Order(StringComparer.Ordinal));
            var idleEntries = entries.Skip(12).ToList();
            Assert.All(idleEntries, static entry => Assert.Equal("idle", entry.GetProperty("status").GetString()));
            Assert.Equal(
                idle.Skip(4).Select(static item => item.Id).Order(StringComparer.Ordinal),
                idleEntries.Select(static entry => entry.GetProperty("id").GetString()!).Order(StringComparer.Ordinal));
        }
        finally
        {
            release.TrySetResult();
            if (running.Count == 12)
            {
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            }
        }
    }

    [Fact]
    public async Task A_child_with_its_own_background_work_counts_as_running_and_blocks_root_idle()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "root", Ct);
        var child = await store.CreateAsync(
            new SessionCreate(directory, "agent session")
            {
                ParentSessionId = root.Id,
                AgentKind = "Worker",
            },
            Ct);
        var scheduler = Scheduler(store, root.Id);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Runner = async (_, _, _, _) =>
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return new AgentRunResult("done", TokenUsage.Empty, StopReason.EndTurn);
        };

        var spawn = await scheduler.StartBackgroundAsync(
            "Worker",
            "work under the agent session",
            resumeId: null,
            new ToolContext(child.Id, directory, 0),
            NoOpAgentEventSink.Instance,
            "unknown",
            reuse: false,
            onCompleted: () => completed.TrySetResult(),
            ct: Ct);
        try
        {
            Assert.Null(spawn.Refusal);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            Assert.True(scheduler.HasOutstandingBackground(root.Id));
            var metadata = await scheduler.CompactionMetadataAsync(root.Id, Ct);

            using var document = JsonDocument.Parse(metadata);
            var entry = Assert.Single(document.RootElement.GetProperty("subagents").EnumerateArray());
            Assert.Equal(child.Id, entry.GetProperty("id").GetString());
            Assert.Equal("running", entry.GetProperty("status").GetString());
        }
        finally
        {
            release.TrySetResult();
            if (spawn.Refusal is null)
            {
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            }
        }
    }

    [Fact]
    public async Task A_child_with_its_own_background_tool_job_counts_as_running()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "root", Ct);
        var child = await store.CreateAsync(
            new SessionCreate(directory, "busy child")
            {
                ParentSessionId = root.Id,
                AgentKind = "Worker",
            },
            Ct);
        var scheduler = Scheduler(store, root.Id);
        scheduler.HasOutstandingBackgroundWork = sessionId => sessionId == child.Id;

        var metadata = await scheduler.CompactionMetadataAsync(root.Id, Ct);

        using var document = JsonDocument.Parse(metadata);
        var entry = Assert.Single(document.RootElement.GetProperty("subagents").EnumerateArray());
        Assert.Equal(child.Id, entry.GetProperty("id").GetString());
        Assert.Equal("running", entry.GetProperty("status").GetString());
    }

    private static SubAgentScheduler Scheduler(ISessionStore store, string rootId, TimeProvider? clock = null) =>
        new(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
            new PromptLayers("sys", null, null),
            new PromptComposer(),
            store,
            new AgentOptions { MaxSubAgentDepth = 2, SubAgentReuseClock = clock ?? TimeProvider.System })
        {
            RootSessionId = rootId,
        };

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
