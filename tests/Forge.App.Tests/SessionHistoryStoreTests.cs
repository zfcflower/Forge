using Forge.Abstractions;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The history operations behind fork and rewind: copying strict prefix history with its per-turn records and deleting a
/// suffix. Turn boundaries are keyed by the persisted tail position rather than a count of user rows, so a steering
/// message inside a turn never pulls that turn's metrics or checkpoints into a fork.
/// </summary>
public sealed class SessionHistoryStoreTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private readonly string directory = TempDirectories.Create("forge-history-store-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Copying_before_a_prompt_keeps_only_the_prior_turns_and_clears_compaction_input_ids()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        await using var metrics = new SqliteTurnMetricsStore(directory);
        await using var checkpoints = new SqliteTurnCheckpointStore(directory);
        var (source, target, boundary) = await SeedAsync(store, metrics, checkpoints);

        Assert.True(await store.CopyHistoryBeforeAsync(source.Id, target.Id, beforeSeq: boundary, CancellationToken.None));

        var copied = await ReadAllAsync(store, target.Id);
        Assert.Equal([1L, 2L, 4L, 5L], copied.Select(static stored => stored.Seq));
        Assert.Equal(
            ["turn one", "answer one", "steering", "answer one continued"],
            copied.Select(static stored => TextOf(stored.Message)));
        var compaction = Assert.Single(await store.GetCompactionsAsync(target.Id, CancellationToken.None));
        Assert.Equal(3, compaction.Seq);
        Assert.Null(compaction.InputId);
        Assert.Equal("summary", compaction.Summary);
        Assert.Equal([1], (await metrics.ListAsync(target.Id, CancellationToken.None)).Select(static row => row.Turn));
        Assert.Equal([0, 1], (await checkpoints.ListAsync(target.Id, CancellationToken.None)).Select(static row => row.Turn));
    }

    [Fact]
    public async Task Deleting_from_a_prompt_removes_the_tail_and_later_writes_reuse_the_freed_sequence()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        await using var metrics = new SqliteTurnMetricsStore(directory);
        await using var checkpoints = new SqliteTurnCheckpointStore(directory);
        var (source, _, boundary) = await SeedAsync(store, metrics, checkpoints);
        Assert.Equal(7, await store.LastSeqAsync(source.Id, CancellationToken.None));

        // The metric span resolves the boundary to turn 2 even when the supplied turn number is stale (99).
        Assert.True(await store.DeleteFromAsync(source.Id, boundary, fromTurn: 99, CancellationToken.None));

        var remaining = await ReadAllAsync(store, source.Id);
        Assert.Equal([1L, 2L, 4L, 5L], remaining.Select(static stored => stored.Seq));
        Assert.Equal(3, Assert.Single(await store.GetCompactionsAsync(source.Id, CancellationToken.None)).Seq);
        Assert.Equal([1], (await metrics.ListAsync(source.Id, CancellationToken.None)).Select(static row => row.Turn));
        Assert.Equal([0, 1], (await checkpoints.ListAsync(source.Id, CancellationToken.None)).Select(static row => row.Turn));
        Assert.Equal(5, await store.LastSeqAsync(source.Id, CancellationToken.None));

        Assert.Equal(6, await store.AppendAsync(source.Id, ChatMessage.User("replacement"), null, CancellationToken.None));
    }

    [Fact]
    public async Task Deleting_a_turn_keeps_the_sessions_provider_jobs_inbox_and_staged_rewind()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        await using var metrics = new SqliteTurnMetricsStore(directory);
        await using var checkpoints = new SqliteTurnCheckpointStore(directory);
        var (source, _, boundary) = await SeedAsync(store, metrics, checkpoints);
        var ct = CancellationToken.None;
        await store.EnqueueAsync(
            new SessionInboxItem("inbox-1", source.Id, SessionInboxKind.User, SessionInboxDelivery.Queue, "queued", EnqueuedAt: At),
            ct);
        await ((IProviderSessionStore)store).SaveAsync(
            new ProviderSession(source.Id, "acp", "agent-1", Directory.GetCurrentDirectory(), null, null, null, At),
            ct);
        await ((IBackgroundJobStore)store).AddBackgroundJobAsync(
            new BackgroundJobRecord("job-1", source.Id, source.Id, null, BackgroundJobKinds.Shell, "echo", At),
            ct);
        await ((ISessionRevertStore)store).StageAsync(new SessionRevertRecord(source.Id, 1, 0, "[]", At), ct);

        Assert.True(await store.DeleteTurnAsync(source.Id, boundary, fromTurn: 99, ct));

        var remaining = await ReadAllAsync(store, source.Id);
        Assert.Equal([1L, 2L, 4L, 5L], remaining.Select(static stored => stored.Seq));
        Assert.Equal(3, Assert.Single(await store.GetCompactionsAsync(source.Id, ct)).Seq);
        Assert.Equal([1], (await metrics.ListAsync(source.Id, ct)).Select(static row => row.Turn));
        Assert.Equal([0, 1], (await checkpoints.ListAsync(source.Id, ct)).Select(static row => row.Turn));
        Assert.Equal("inbox-1", Assert.Single(await store.ListInboxAsync(source.Id, ct)).Id);
        Assert.Equal("agent-1", (await ((IProviderSessionStore)store).GetAsync(source.Id, ct))!.AgentSessionId);
        Assert.Equal("job-1", Assert.Single(await ((IBackgroundJobStore)store).ListBackgroundJobsAsync(source.Id, ct)).Id);
        Assert.NotNull(await store.GetStagedAsync(source.Id, ct));
    }

    [Fact]
    public async Task Releasing_a_committed_path_drops_every_sessions_claim_on_it_and_leaves_other_ones_alone()
    {
        Directory.CreateDirectory(directory);
        await using var checkpoints = new SqliteTurnCheckpointStore(directory);
        var ct = TestContext.Current.CancellationToken;
        var worktree = Path.Combine(directory, "repo");
        await checkpoints.RecordWrittenPathsAsync("session-a", worktree, ["src/shared.cs", "src/kept.cs"], ct);
        await checkpoints.RecordWrittenPathsAsync("session-b", worktree, ["src/shared.cs"], ct);

        await checkpoints.ReleaseWrittenPathsAsync(worktree, ["src/shared.cs"], ct);

        Assert.Equal(
            [new SessionWrittenPath("session-a", "src/kept.cs")],
            await checkpoints.ListWrittenPathsAsync(worktree, ct));
    }

    private static async Task<(SessionInfo Source, SessionInfo Target, long Boundary)> SeedAsync(
        SqliteSessionStore store,
        SqliteTurnMetricsStore metrics,
        SqliteTurnCheckpointStore checkpoints)
    {
        var source = await store.CreateAsync(new SessionCreate(Directory.GetCurrentDirectory(), "source"), CancellationToken.None);
        var target = await store.CreateAsync(new SessionCreate(Directory.GetCurrentDirectory(), "target"), CancellationToken.None);
        await store.AppendAsync(source.Id, ChatMessage.User("turn one"), null, CancellationToken.None);
        await store.AppendAsync(source.Id, ChatMessage.Assistant("answer one"), null, CancellationToken.None);
        var compactionSeq = await store.AppendCompactionAsync(
            source.Id,
            new CompactionRecord(source.Id, 0, CompactionStatus.Completed, CompactionReason.Manual, "summary")
            {
                InputId = "request-1",
                At = At,
            },
            CancellationToken.None);
        Assert.Equal(3, compactionSeq);
        await store.AppendAsync(source.Id, ChatMessage.User("steering"), null, CancellationToken.None);
        await store.AppendAsync(source.Id, ChatMessage.Assistant("answer one continued"), null, CancellationToken.None);
        var boundary = await store.AppendAsync(source.Id, ChatMessage.User("turn two"), null, CancellationToken.None);
        await store.AppendAsync(source.Id, ChatMessage.Assistant("answer two"), null, CancellationToken.None);
        Assert.Equal(6, boundary);

        await metrics.WriteAsync(
            new TurnMetric(source.Id, 1, At, At.AddSeconds(1), TurnMetricStatus.Completed, LastSeq: 5),
            CancellationToken.None);
        await metrics.WriteAsync(
            new TurnMetric(source.Id, 2, At.AddSeconds(2), At.AddSeconds(3), TurnMetricStatus.Completed, LastSeq: 7),
            CancellationToken.None);

        await checkpoints.SetBaselineAsync(source.Id, Directory.GetCurrentDirectory(), "base-before", "base-after", At, CancellationToken.None);
        await checkpoints.BeginAsync(source.Id, 1, Directory.GetCurrentDirectory(), "one-before", At, CancellationToken.None);
        await checkpoints.CompleteAsync(source.Id, 1, "one-after", At.AddSeconds(1), CancellationToken.None);
        await checkpoints.BeginAsync(source.Id, 2, Directory.GetCurrentDirectory(), "two-before", At.AddSeconds(2), CancellationToken.None);
        await checkpoints.CompleteAsync(source.Id, 2, "two-after", At.AddSeconds(3), CancellationToken.None);
        return (source, target, boundary);
    }

    private static async Task<List<StoredMessage>> ReadAllAsync(ISessionStore store, string sessionId)
    {
        var messages = new List<StoredMessage>();
        await foreach (var stored in store.ReadAsync(sessionId, 1, long.MaxValue, CancellationToken.None))
        {
            messages.Add(stored);
        }

        return messages;
    }

    private static string TextOf(ChatMessage message) =>
        string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text));
}
