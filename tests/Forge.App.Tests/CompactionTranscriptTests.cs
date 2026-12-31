using CushtyUI.Hosting;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Prototype;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

public sealed class CompactionTranscriptTests
{
    private static ForgeAppPaths CreatePaths(string tempRoot)
    {
        var dataDir = Path.Combine(tempRoot, "data");
        var wsDir = Path.Combine(tempRoot, "ws");
        var generalDir = Path.Combine(tempRoot, "general");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(generalDir);
        return new ForgeAppPaths(dataDir, Path.Combine(dataDir, "settings.json"), wsDir, generalDir);
    }

    [Fact]
    public async Task Opening_a_session_settles_a_stale_running_compaction_as_interrupted()
    {
        var tempRoot = TempDirectories.Create("forge-compaction-open-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var paths = CreatePaths(tempRoot);
            string sessionId;
            long runningSeq;
            await using (var store = new SqliteSessionStore(paths.UserDataDirectory))
            {
                var session = await store.CreateAsync(new SessionCreate(paths.WorkspaceDirectory, "stale"), ct);
                sessionId = session.Id;
                await store.AppendAsync(sessionId, ChatMessage.User("hello"), null, ct);
                runningSeq = await store.AppendCompactionAsync(
                    sessionId,
                    new CompactionRecord(sessionId, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
                    ct);
            }

            using var backend = new ForgeBackendService(paths);
            var page = await backend.LoadSessionPageAsync(sessionId, ct: ct);

            var row = Assert.Single(page.Compactions);
            Assert.Equal(runningSeq, row.Seq);
            Assert.Equal(CompactionStatus.Failed, row.Status);
            Assert.Equal("Compaction was interrupted", row.Error);
            Assert.Equal("compaction.interrupted", row.ErrorType);
            var mapped = ForgeTranscriptMapper.MapMessages(
                page.Page.Messages,
                page.Compactions,
                page.LatestCompletedCompactionSeq,
                page.Metrics,
                turnsBefore: page.Page.TurnsBefore);
            var compaction = Assert.Single(mapped, static item => item.Kind == ForgeTranscriptRowKind.CompactionDivider);
            Assert.Equal(ForgeCompactionKind.Interrupted, compaction.CompactionKind);
            Assert.Equal("Compaction was interrupted", compaction.CompactionError);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public async Task Opening_a_session_with_another_active_session_still_settles_its_stale_compaction()
    {
        var tempRoot = TempDirectories.Create("forge-compaction-other-busy-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var paths = CreatePaths(tempRoot);
            string sessionId;
            await using (var store = new SqliteSessionStore(paths.UserDataDirectory))
            {
                var session = await store.CreateAsync(new SessionCreate(paths.WorkspaceDirectory, "stale busy"), ct);
                sessionId = session.Id;
                await store.AppendAsync(sessionId, ChatMessage.User("hello"), null, ct);
                await store.AppendCompactionAsync(
                    sessionId,
                    new CompactionRecord(sessionId, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
                    ct);
            }

            using var backend = new ForgeBackendService(paths);
            using var otherTurn = backend.BeginActiveTurnForTest("other-session");
            var page = await backend.LoadSessionPageAsync(sessionId, ct: ct);

            var row = Assert.Single(page.Compactions);
            Assert.Equal(CompactionStatus.Failed, row.Status);
            Assert.Equal("compaction.interrupted", row.ErrorType);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public async Task Opening_a_model_less_session_falls_back_to_its_latest_text_checkpoint()
    {
        var tempRoot = TempDirectories.Create("forge-compaction-text-fallback-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var paths = CreatePaths(tempRoot);
            string sessionId;
            long textSeq;
            await using (var store = new SqliteSessionStore(paths.UserDataDirectory))
            {
                var session = await store.CreateAsync(new SessionCreate(paths.WorkspaceDirectory, "no model"), ct);
                sessionId = session.Id;
                await store.AppendAsync(sessionId, ChatMessage.User("question"), null, ct);
                textSeq = await store.AppendCompactionAsync(
                    sessionId,
                    new CompactionRecord(sessionId, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
                    ct);
                await store.UpdateCompactionAsync(
                    new CompactionRecord(
                        sessionId,
                        textSeq,
                        CompactionStatus.Completed,
                        CompactionReason.Auto,
                        "## Objective\n- earlier",
                        KeepSeq: 1),
                    ct);
            }

            using var backend = new ForgeBackendService(paths);
            var page = await backend.LoadSessionPageAsync(sessionId, ct: ct);

            Assert.Equal(textSeq, page.LatestCompletedCompactionSeq);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public void Mapping_without_an_active_compaction_marks_completed_rows_superseded_without_a_keep_boundary()
    {
        var at = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var messages = new List<StoredMessage>
        {
            new(1, ChatMessage.User("question"), null, at),
            new(2, ChatMessage.Assistant("answer"), null, at.AddSeconds(1)),
        };
        var compaction = new CompactionRecord(
            "session",
            3,
            CompactionStatus.Completed,
            CompactionReason.Auto,
            "## Objective\n- earlier",
            KeepSeq: 1,
            At: at.AddSeconds(2));

        var rows = ForgeTranscriptMapper.MapMessages(
            messages,
            [compaction],
            latestCompletedCompactionSeq: null);

        var row = Assert.Single(rows, static item => item.Kind == ForgeTranscriptRowKind.CompactionDivider);
        Assert.Equal(ForgeCompactionKind.Superseded, row.CompactionKind);
        Assert.DoesNotContain(rows, static item => item.Kind == ForgeTranscriptRowKind.KeepBoundary);
    }

    [Fact]
    public void Mapping_splits_a_stage_card_when_the_keep_boundary_starts_inside_it()
    {
        var at = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var messages = new List<StoredMessage>
        {
            new(1, ChatMessage.User("question"), null, at),
            new(
                2,
                new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "read", "{}")]),
                null,
                at.AddSeconds(1)),
            new(
                3,
                new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "one")]),
                null,
                at.AddSeconds(2)),
            new(
                4,
                new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c2", "read", "{}")]),
                null,
                at.AddSeconds(3)),
            new(
                5,
                new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c2", "two")]),
                null,
                at.AddSeconds(4)),
        };
        var compaction = new CompactionRecord(
            "session",
            6,
            CompactionStatus.Completed,
            CompactionReason.Auto,
            "## Objective\n- earlier",
            KeepSeq: 4,
            At: at.AddSeconds(5));

        var rows = ForgeTranscriptMapper.MapMessages(
            messages,
            [compaction],
            latestCompletedCompactionSeq: 6);

        var stages = rows.Where(static item => item.Kind == ForgeTranscriptRowKind.TurnProcess).ToList();
        Assert.Equal(2, stages.Count);
        Assert.Equal("c1", Assert.Single(stages[0].Steps!).Id);
        Assert.Equal("c2", Assert.Single(stages[1].Steps!).Id);
        var keep = Assert.Single(rows, static item => item.Kind == ForgeTranscriptRowKind.KeepBoundary);
        var keepIndex = rows.IndexOf(keep);
        Assert.Equal(keepIndex - 1, rows.IndexOf(stages[0]));
        Assert.Equal(keepIndex + 1, rows.IndexOf(stages[1]));
    }

    [Fact]
    public void Live_multi_step_stage_card_splits_at_a_retain_boundary_inside_it()
    {
        var tempRoot = TempDirectories.Create("forge-compaction-live-split-");
        try
        {
            var paths = CreatePaths(tempRoot);
            using var app = new ForgeWorkbenchPrototypeApp(paths.UserDataDirectory, paths.WorkspaceDirectory);
            using var host = new HeadlessHost(app, new HeadlessOptions { Render = false });

            var split = app.RunLiveStageKeepBoundarySplitForTest();

            Assert.Equal(2, split.StageCount);
            Assert.Equal(1, split.BeforeSteps);
            Assert.Equal(1, split.AfterSteps);
            Assert.Equal(split.BeforeStageIndex, split.AfterStageIndex);
            Assert.True(split.KeepBetween);
            Assert.True(split.LiveProcessSealed);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public async Task Opening_an_automation_session_resolves_its_explicit_model_for_the_active_compaction()
    {
        var tempRoot = TempDirectories.Create("forge-compaction-automation-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var paths = CreatePaths(tempRoot);
            var saved = ForgeSettingsStore.SaveAutomationConfig(
                paths.UserDataDirectory,
                new AutomationConfig
                {
                    Definitions =
                    [
                        new AutomationDefinition("auto-explicit", "Explicit model")
                        {
                            Prompt = "run",
                            Model = new ModelSettings("model-b"),
                        },
                    ],
                });
            Assert.True(saved.Ok, saved.Message);

            string sessionId;
            long textSeq;
            long nativeSeq;
            await using (var store = new SqliteSessionStore(paths.UserDataDirectory))
            {
                var session = await store.CreateAsync(
                    new SessionCreate(paths.WorkspaceDirectory, "automation replay")
                    {
                        AutomationId = "auto-explicit",
                        AutomationRunId = "run-1",
                    },
                    ct);
                sessionId = session.Id;
                await store.SetModelAsync(sessionId, new ModelSettings("model-a", ProviderId: "p"), ct);
                await store.AppendAsync(sessionId, ChatMessage.User("question"), null, ct);
                textSeq = await store.AppendCompactionAsync(
                    sessionId,
                    new CompactionRecord(sessionId, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
                    ct);
                await store.UpdateCompactionAsync(
                    new CompactionRecord(
                        sessionId,
                        textSeq,
                        CompactionStatus.Completed,
                        CompactionReason.Auto,
                        "## Objective\n- earlier",
                        KeepSeq: 1,
                        At: DateTimeOffset.UtcNow),
                    ct);
                nativeSeq = await store.AppendCompactionAsync(
                    sessionId,
                    new CompactionRecord(sessionId, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
                    ct);
                await store.UpdateCompactionAsync(
                    new CompactionRecord(
                        sessionId,
                        nativeSeq,
                        CompactionStatus.Completed,
                        CompactionReason.Auto,
                        string.Empty,
                        ProviderId: "p",
                        Model: "model-b",
                        At: DateTimeOffset.UtcNow)
                    {
                        NativeJson = """[{"type":"compaction","encrypted_content":"enc"}]""",
                    },
                    ct);
            }

            using var backend = new ForgeBackendService(paths);
            var page = await backend.LoadSessionPageAsync(sessionId, ct: ct);

            Assert.Equal(nativeSeq, page.LatestCompletedCompactionSeq);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public async Task Older_pages_read_the_opened_sessions_cached_active_compaction_without_replaying_the_latest_row()
    {
        var tempRoot = TempDirectories.Create("forge-compaction-prime-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var paths = CreatePaths(tempRoot);
            var saved = ForgeSettingsStore.SaveAutomationConfig(
                paths.UserDataDirectory,
                new AutomationConfig
                {
                    Definitions =
                    [
                        new AutomationDefinition("auto-explicit", "Explicit model")
                        {
                            Prompt = "run",
                            Model = new ModelSettings("model-b", ProviderId: "p"),
                        },
                    ],
                });
            Assert.True(saved.Ok, saved.Message);

            string sessionId;
            long textSeq;
            long nativeSeq;
            long firstPageOldest;
            await using (var store = new SqliteSessionStore(paths.UserDataDirectory))
            {
                var session = await store.CreateAsync(
                    new SessionCreate(paths.WorkspaceDirectory, "prime replay")
                    {
                        AutomationId = "auto-explicit",
                        AutomationRunId = "run-1",
                    },
                    ct);
                sessionId = session.Id;
                await store.AppendAsync(sessionId, ChatMessage.User("question one"), null, ct);
                await store.AppendAsync(sessionId, ChatMessage.Assistant("answer one"), null, ct);
                textSeq = await store.AppendCompactionAsync(
                    sessionId,
                    new CompactionRecord(sessionId, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
                    ct);
                await store.UpdateCompactionAsync(
                    new CompactionRecord(
                        sessionId,
                        textSeq,
                        CompactionStatus.Completed,
                        CompactionReason.Auto,
                        "## Objective\n- earlier",
                        KeepSeq: 1,
                        At: DateTimeOffset.UtcNow),
                    ct);
                nativeSeq = await store.AppendCompactionAsync(
                    sessionId,
                    new CompactionRecord(sessionId, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
                    ct);
                await store.UpdateCompactionAsync(
                    new CompactionRecord(
                        sessionId,
                        nativeSeq,
                        CompactionStatus.Completed,
                        CompactionReason.Auto,
                        string.Empty,
                        ProviderId: "p",
                        Model: "model-b",
                        At: DateTimeOffset.UtcNow)
                    {
                        NativeJson = """[{"type":"compaction","encrypted_content":"enc"}]""",
                    },
                    ct);
                for (var index = 0; index < 8; index++)
                {
                    await store.AppendAsync(sessionId, ChatMessage.User("later question " + index), null, ct);
                    await store.AppendAsync(sessionId, ChatMessage.Assistant("later answer " + index), null, ct);
                }

                var firstPage = await store.ReadTailAsync(sessionId, long.MaxValue, 5, null, ct);
                firstPageOldest = firstPage.Messages[0].Seq;
                Assert.True(firstPageOldest > nativeSeq);
            }

            using var backend = new ForgeBackendService(paths);
            var opened = await backend.LoadSessionPageAsync(sessionId, ct: ct);
            Assert.Equal(nativeSeq, opened.LatestCompletedCompactionSeq);

            // Change the latest full row behind the cache: a fresh full-row replay check would no longer pick it, while
            // scrolling an older page must stay on the cached resolution primed at open.
            await using (var mutator = new SqliteSessionStore(paths.UserDataDirectory))
            {
                var rows = await mutator.GetCompactionsAsync(sessionId, ct);
                var latest = rows.Single(row => row.Seq == nativeSeq);
                await mutator.UpdateCompactionAsync(latest with { NativeJson = "[]" }, ct);
            }

            var older = await backend.LoadSessionPageAsync(sessionId, firstPageOldest, 20, null, ct: ct);
            Assert.Contains(older.Compactions, row => row.Seq == textSeq);
            Assert.Equal(nativeSeq, older.LatestCompletedCompactionSeq);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public async Task Opening_marks_only_the_newest_compaction_replayable_by_the_session_model_active()
    {
        var tempRoot = TempDirectories.Create("forge-compaction-replay-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var paths = CreatePaths(tempRoot);
            string sessionId;
            long textSeq;
            long nativeSeq;
            await using (var store = new SqliteSessionStore(paths.UserDataDirectory))
            {
                var session = await store.CreateAsync(new SessionCreate(paths.WorkspaceDirectory, "replay"), ct);
                sessionId = session.Id;
                await store.SetModelAsync(sessionId, new ModelSettings("model-b", ProviderId: "p"), ct);
                await store.AppendAsync(sessionId, ChatMessage.User("question"), null, ct);
                textSeq = await store.AppendCompactionAsync(
                    sessionId,
                    new CompactionRecord(sessionId, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
                    ct);
                await store.UpdateCompactionAsync(
                    new CompactionRecord(
                        sessionId,
                        textSeq,
                        CompactionStatus.Completed,
                        CompactionReason.Auto,
                        "## Objective\n- earlier",
                        KeepSeq: 1,
                        At: DateTimeOffset.UtcNow),
                    ct);
                nativeSeq = await store.AppendCompactionAsync(
                    sessionId,
                    new CompactionRecord(sessionId, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
                    ct);
                await store.UpdateCompactionAsync(
                    new CompactionRecord(
                        sessionId,
                        nativeSeq,
                        CompactionStatus.Completed,
                        CompactionReason.Auto,
                        string.Empty,
                        ProviderId: "p",
                        Model: "model-a",
                        At: DateTimeOffset.UtcNow)
                    {
                        NativeJson = """[{"type":"compaction","encrypted_content":"enc"}]""",
                    },
                    ct);
            }

            using var backend = new ForgeBackendService(paths);
            var page = await backend.LoadSessionPageAsync(sessionId, ct: ct);

            Assert.Equal(textSeq, page.LatestCompletedCompactionSeq);
            var mapped = ForgeTranscriptMapper.MapMessages(
                page.Page.Messages,
                page.Compactions,
                page.LatestCompletedCompactionSeq,
                page.Metrics,
                turnsBefore: page.Page.TurnsBefore);
            var compactions = mapped.Where(static item => item.Kind == ForgeTranscriptRowKind.CompactionDivider).ToList();
            Assert.Equal(2, compactions.Count);
            Assert.Equal(
                ForgeCompactionKind.Divider,
                Assert.Single(compactions, item => item.Seq == textSeq).CompactionKind);
            Assert.Equal(
                ForgeCompactionKind.Superseded,
                Assert.Single(compactions, item => item.Seq == nativeSeq).CompactionKind);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }
}
