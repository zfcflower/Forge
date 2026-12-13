using Forge.Abstractions;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The turn-ledger store's persisted contract: what a row round-trips to, that a begun row cannot be reset by a second
/// begin, that a settle without a begin still leaves exactly one row - carrying the identity the completion's begin
/// record rode in on - and that the search surface finds a turn by a word only its conclusion carries.
/// </summary>
public sealed class SqliteTurnLedgerStoreTests : IDisposable
{
    private const string Session = "s1";
    private readonly string dir = TempDirectories.Create("forge-turn-ledger-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private static TurnLedgerBegin Begin(
        long? turn,
        string task = "fix the parser",
        long fromSeq = 4,
        DateTimeOffset? started = null) =>
        new(
            Session,
            turn,
            task,
            "anthropic",
            "claude-sonnet",
            "Root",
            0,
            fromSeq,
            started ?? new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));

    private static TurnLedgerCompletion Completion(
        long turn,
        string conclusion = "the answer as shown",
        long answerSeq = 12,
        long toSeq = 12,
        int failedCalls = 0,
        int? contextPercent = null) =>
        new(
            Session,
            turn,
            TurnLedgerStatus.Settled,
            conclusion,
            new TurnEvidence(["src/Forge.Core/Agents/ManagedContext.cs"], ["src/Forge.Core/Agents/AgentLoop.cs"], ["forge-core"], [new TurnMessage(5, "steer: use the other parser")], 4, toSeq, failedCalls),
            answerSeq,
            new DateTimeOffset(2026, 1, 2, 3, 4, 40, TimeSpan.Zero),
            ContextPercent: contextPercent);

    [Fact]
    public async Task A_begun_and_settled_turn_round_trips_every_column()
    {
        await using var store = new SqliteTurnLedgerStore(dir);
        var startedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var endedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 40, TimeSpan.Zero);
        await store.BeginAsync(Begin(7, started: startedAt), CancellationToken.None);
        await store.CompleteAsync(Completion(7, toSeq: 14, failedCalls: 2, contextPercent: 58), CancellationToken.None);

        var row = await store.GetAsync(Session, 7, CancellationToken.None);
        Assert.NotNull(row);
        Assert.Equal(Session, row.SessionId);
        Assert.Equal(7, row.TurnSequence);
        Assert.Equal(TurnLedgerStatus.Settled, row.Status);
        Assert.Equal("fix the parser", row.TaskText);
        Assert.Equal("the answer as shown", row.ConclusionText);
        Assert.Equal(["src/Forge.Core/Agents/ManagedContext.cs"], row.ReadFiles);
        Assert.Equal(["src/Forge.Core/Agents/AgentLoop.cs"], row.ChangedFiles);
        Assert.Equal(["forge-core"], row.Specs);
        Assert.Equal([new TurnMessage(5, "steer: use the other parser")], row.Messages);
        Assert.Equal(4, row.FromSeq);
        Assert.Equal(14, row.ToSeq);
        Assert.Equal(12, row.AnswerSeq);
        Assert.Equal("anthropic", row.ProviderId);
        Assert.Equal("claude-sonnet", row.Model);
        Assert.Equal("Root", row.AgentKind);
        Assert.Equal(0, row.AgentDepth);
        Assert.Equal(startedAt, row.CreatedAt);
        Assert.Equal(endedAt, row.UpdatedAt);
        Assert.Equal(2, row.FailedCalls);
        Assert.Equal(58, row.ContextPercent);
    }

    [Fact]
    public async Task A_row_this_turn_already_has_is_left_alone_by_a_second_begin()
    {
        await using var store = new SqliteTurnLedgerStore(dir);
        var first = Begin(1, task: "the real task");
        await store.BeginAsync(first, CancellationToken.None);
        var answered = await store.BeginAsync(Begin(1, task: "a retried turn's text"), CancellationToken.None);

        var row = await store.GetAsync(Session, 1, CancellationToken.None);
        Assert.NotNull(row);
        Assert.Equal(TurnLedgerStatus.Pending, row.Status);
        Assert.Equal("the real task", row.TaskText);
        Assert.Equal(first.StartedAt, row.CreatedAt);
        // One turn keeps exactly one row: the second begin neither reset the first nor added a second, and it answers
        // the number the row already has - a retried begin never leaves the caller guessing at a new one.
        Assert.Equal(1, answered);
        var rows = await store.ListRangeAsync(Session, 1, null, int.MaxValue, CancellationToken.None);
        var rowAgain = Assert.Single(rows);
        Assert.Equal(1, rowAgain.TurnSequence);
    }

    [Fact]
    public async Task A_settle_without_a_begin_creates_the_row_settled()
    {
        await using var store = new SqliteTurnLedgerStore(dir);
        await store.CompleteAsync(Completion(3), CancellationToken.None);

        var row = await store.GetAsync(Session, 3, CancellationToken.None);
        Assert.NotNull(row);
        Assert.Equal(TurnLedgerStatus.Settled, row.Status);
        Assert.Equal(string.Empty, row.TaskText);
        Assert.Equal(4, row.FromSeq);
    }

    [Fact]
    public async Task A_settle_that_creates_the_row_files_the_identity_the_begin_carried()
    {
        // No begin ever landed under any number, so the settle creates the row itself - and the begin record riding
        // the completion is what it files: the row is born settled but not anonymous.
        await using var store = new SqliteTurnLedgerStore(dir);
        await store.CompleteAsync(
            Completion(0) with
            {
                TurnSequence = null,
                Opened = Begin(null, task: "the task text of a turn whose begins both failed", fromSeq: 7) with
                {
                    AgentKind = "Researcher",
                    AgentDepth = 2
                }
            },
            CancellationToken.None);

        var row = Assert.Single(await store.ListRangeAsync(Session, 1, null, int.MaxValue, CancellationToken.None));
        Assert.Equal(1, row.TurnSequence);
        Assert.Equal(TurnLedgerStatus.Settled, row.Status);
        Assert.Equal("the task text of a turn whose begins both failed", row.TaskText);
        Assert.Equal("anthropic", row.ProviderId);
        Assert.Equal("claude-sonnet", row.Model);
        Assert.Equal("Researcher", row.AgentKind);
        Assert.Equal(2, row.AgentDepth);
        // The begin's from-seq wins over the completion's evidence (4), the way the row's own opener would know it.
        Assert.Equal(7, row.FromSeq);
    }

    [Fact]
    public async Task List_reads_one_sessions_turns_oldest_first()
    {
        await using var store = new SqliteTurnLedgerStore(dir);
        foreach (var turn in new long[] { 3, 1, 2 })
        {
            await store.BeginAsync(Begin(turn), CancellationToken.None);
        }

        // Another session's rows are not this session's timeline.
        await store.BeginAsync(Begin(9) with { SessionId = "s2" }, CancellationToken.None);

        var rows = await store.ListRangeAsync(Session, 1, null, int.MaxValue, CancellationToken.None);
        Assert.Equal([1L, 2L, 3L], rows.Select(static row => row.TurnSequence));
    }

    [Fact]
    public async Task The_live_list_keeps_a_folded_turns_numbers_but_not_its_text_and_a_range_reads_it_whole()
    {
        await using var store = new SqliteTurnLedgerStore(dir);
        foreach (var turn in new long[] { 1, 2, 3 })
        {
            await store.BeginAsync(Begin(turn, task: $"task {turn}"), CancellationToken.None);
            await store.CompleteAsync(Completion(turn, conclusion: $"answer {turn}", answerSeq: turn * 10, toSeq: turn * 10), CancellationToken.None);
        }

        await store.MarkFoldedAsync(Session, 2, CancellationToken.None);

        var live = await store.ListLiveAsync(Session, CancellationToken.None);
        Assert.Equal(
            [(1L, true, "", "", 10L), (2L, true, "", "", 20L), (3L, false, "task 3", "answer 3", 30L)],
            live.Select(static row => (row.TurnSequence, row.Folded, row.TaskText, row.ConclusionText, row.ToSeq)));
        Assert.All(live.Take(2), static row => Assert.Empty(row.ReadFiles));

        // The text of a folded turn is still stored: a range reads it back, whole, and stops at the cap it was given.
        var range = await store.ListRangeAsync(Session, 1, 2, int.MaxValue, CancellationToken.None);
        Assert.Equal(
            [("task 1", "answer 1"), ("task 2", "answer 2")],
            range.Select(static row => (row.TaskText, row.ConclusionText)));
        Assert.Equal([2L], (await store.ListRangeAsync(Session, 2, null, 1, CancellationToken.None)).Select(static row => row.TurnSequence));
    }

    [Theory]
    [InlineData(TurnLedgerStatus.AwaitingInput)]
    [InlineData(TurnLedgerStatus.Cancelled)]
    [InlineData(TurnLedgerStatus.Failed)]
    [InlineData(TurnLedgerStatus.Limit)]
    [InlineData(TurnLedgerStatus.Stalled)]
    public async Task A_turn_that_did_not_finish_on_its_own_keeps_how_it_ended(TurnLedgerStatus status)
    {
        await using var store = new SqliteTurnLedgerStore(dir);
        await store.BeginAsync(Begin(1), CancellationToken.None);
        await store.CompleteAsync(Completion(1) with { Status = status }, CancellationToken.None);

        Assert.Equal(status, Assert.Single(await store.ListRangeAsync(Session, 1, null, int.MaxValue, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Awaiting_input_round_trips_ask_user_message_previews_and_clears_them_when_folded()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteTurnLedgerStore(dir);
        var askSummary = new TurnMessage(
            8,
            "ask_user: Auth: (discussion requested, reason: unclear) clarify; Scope: " + new string('a', 129) + "…");
        var steer = new TurnMessage(10, "steer: use the other parser");
        var completion = new TurnLedgerCompletion(
            Session,
            1,
            TurnLedgerStatus.AwaitingInput,
            "Can you clarify the scope?",
            new TurnEvidence([], [], [], [askSummary, steer], 4, 12),
            12,
            new DateTimeOffset(2026, 1, 2, 3, 4, 40, TimeSpan.Zero));

        await store.BeginAsync(Begin(1), ct);
        await store.CompleteAsync(completion, ct);

        var fetched = await store.GetAsync(Session, 1, ct);
        Assert.NotNull(fetched);
        Assert.Equal(TurnLedgerStatus.AwaitingInput, fetched.Status);
        Assert.Equal([askSummary, steer], fetched.Messages);

        var liveUnfolded = await store.ListLiveAsync(Session, ct);
        Assert.Equal([askSummary, steer], Assert.Single(liveUnfolded).Messages);

        await store.MarkFoldedAsync(Session, 1, ct);
        var liveFolded = await store.ListLiveAsync(Session, ct);
        Assert.Empty(Assert.Single(liveFolded).Messages);
    }

    [Fact]
    public async Task A_begin_without_a_number_answers_the_number_its_insert_filed()
    {
        await using var store = new SqliteTurnLedgerStore(dir);
        Assert.Equal(1, await store.BeginAsync(Begin(null), CancellationToken.None));
        Assert.Equal(2, await store.BeginAsync(Begin(null), CancellationToken.None));
        // A caller's own number is answered back as filed, and the next allocation follows the maximum either
        // writer left behind - the reserved 9 counts, a gap does not skip numbers.
        Assert.Equal(9, await store.BeginAsync(Begin(9), CancellationToken.None));
        Assert.Equal(10, await store.BeginAsync(Begin(null), CancellationToken.None));
        // Every number a begin answered is a number its own insert filed, so the session's rows are exactly the
        // answered numbers, in order. What that pins is sequential allocation - and nothing about overlap:
        // Microsoft.Data.Sqlite's async surface runs synchronously, so two begins here never run at the same instant,
        // and a "read MAX+1, then insert" pair would answer these same numbers in this same order. That the number and
        // its insert share one transaction is a property of the write the code makes, not something this test observes.
        Assert.Equal(
            [1L, 2L, 9L, 10L],
            (await store.ListRangeAsync(Session, 1, null, int.MaxValue, CancellationToken.None)).Select(static row => row.TurnSequence));
    }

    [Fact]
    public async Task A_completion_with_a_null_number_files_row_one_on_an_empty_session()
    {
        await using var store = new SqliteTurnLedgerStore(dir);
        await store.CompleteAsync(Completion(0) with { TurnSequence = null }, CancellationToken.None);

        var row = Assert.Single(await store.ListRangeAsync(Session, 1, null, int.MaxValue, CancellationToken.None));
        Assert.Equal(1, row.TurnSequence);
        Assert.Equal(TurnLedgerStatus.Settled, row.Status);
        // Born settled: only the opener knows the task text, and the begin never landed.
        Assert.Equal(string.Empty, row.TaskText);
        Assert.Equal("the answer as shown", row.ConclusionText);
    }

    [Fact]
    public async Task A_page_reads_backwards_from_the_newest_and_says_whether_older_turns_remain()
    {
        await using var store = new SqliteTurnLedgerStore(dir);
        for (var turn = 1; turn <= 5; turn++)
        {
            await store.BeginAsync(Begin(turn), CancellationToken.None);
            await store.CompleteAsync(Completion(turn, toSeq: turn), CancellationToken.None);
        }

        // The newest page is the end of the timeline, read backwards and handed back oldest first.
        var newest = await store.ListPageAsync(Session, long.MaxValue, 2, CancellationToken.None);
        Assert.Equal([4L, 5L], newest.Rows.Select(row => row.TurnSequence));
        Assert.True(newest.HasOlder);
        Assert.Equal(5, newest.Total);

        var older = await store.ListPageAsync(Session, 4, 2, CancellationToken.None);
        Assert.Equal([2L, 3L], older.Rows.Select(row => row.TurnSequence));
        Assert.True(older.HasOlder);

        // A short page ends the timeline: the row that proved the previous page full is not counted as one of its own.
        var oldest = await store.ListPageAsync(Session, 2, 2, CancellationToken.None);
        Assert.Equal([1L], oldest.Rows.Select(row => row.TurnSequence));
        Assert.False(oldest.HasOlder);
        Assert.Equal(5, oldest.Total);

        // Another session's rows are not this timeline, and an empty one has nothing older.
        var foreign = await store.ListPageAsync("s2", long.MaxValue, 2, CancellationToken.None);
        Assert.Empty(foreign.Rows);
        Assert.False(foreign.HasOlder);
        Assert.Equal(0, foreign.Total);
    }

    [Fact]
    public async Task Search_finds_a_turn_by_a_word_only_its_conclusion_carries()
    {
        await using var store = new SqliteTurnLedgerStore(dir);
        await store.BeginAsync(Begin(1), CancellationToken.None);
        await store.CompleteAsync(Completion(1, conclusion: "the xylophone case is closed", toSeq: 9), CancellationToken.None);
        await store.BeginAsync(Begin(2), CancellationToken.None);
        await store.CompleteAsync(
            Completion(2, conclusion: "nothing about instruments", answerSeq: 21, toSeq: 21),
            CancellationToken.None);

        var hits = await store.SearchAsync(Session, "xylophone", 10, CancellationToken.None);

        var hit = Assert.Single(hits);
        Assert.Equal(1, hit.TurnSequence);
        Assert.Contains("xylophone", hit.Snippet, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(21)]
    public async Task An_existing_v16_or_v21_database_migrates_cleanly_to_v22_and_preserves_legacy_rows(int oldVersion)
    {
        var ct = TestContext.Current.CancellationToken;
        // Seed a valid database and rewrite turn_ledger back to its pre-v22 shape (without failed_calls / ctx_pct).
        await using (var initial = new SqliteTurnLedgerStore(dir))
        {
            await initial.BeginAsync(Begin(1, task: "legacy task", fromSeq: 1), ct);
            await initial.CompleteAsync(Completion(1, conclusion: "legacy answer", answerSeq: 3, toSeq: 3), ct);
        }

        SqliteConnection.ClearAllPools();
        await using (var raw = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(dir, "forge.db"),
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString()))
        {
            await raw.OpenAsync(ct);
            await raw.ExecuteAsync("ALTER TABLE turn_ledger DROP COLUMN failed_calls");
            await raw.ExecuteAsync("ALTER TABLE turn_ledger DROP COLUMN ctx_pct");
            await raw.ExecuteAsync($"PRAGMA user_version = {oldVersion}");
        }

        await using var store = new SqliteTurnLedgerStore(dir);
        var legacy = await store.GetAsync(Session, 1, ct);
        Assert.NotNull(legacy);
        Assert.Equal(0, legacy.FailedCalls);
        Assert.Null(legacy.ContextPercent);

        var legacyReceipt = Forge.Core.Agents.ManagedContext.RenderReceipt(legacy);
        Assert.DoesNotContain("failed_calls", legacyReceipt, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ctx\"", legacyReceipt, StringComparison.Ordinal);

        await store.BeginAsync(Begin(2, task: "new task", fromSeq: 4), ct);
        await store.CompleteAsync(Completion(2, conclusion: "new answer", answerSeq: 8, toSeq: 8, failedCalls: 3, contextPercent: 64), ct);

        var upgraded = await store.GetAsync(Session, 2, ct);
        Assert.NotNull(upgraded);
        Assert.Equal(3, upgraded.FailedCalls);
        Assert.Equal(64, upgraded.ContextPercent);
        var upgradedReceipt = Forge.Core.Agents.ManagedContext.RenderReceipt(upgraded);
        Assert.Contains("\"failed_calls\":3", upgradedReceipt, StringComparison.Ordinal);
        Assert.Contains("\"ctx\":\"64%\"", upgradedReceipt, StringComparison.Ordinal);

        SqliteConnection.ClearAllPools();
        await using var verify = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(dir, "forge.db"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
        await verify.OpenAsync(ct);
        await using var cmd = verify.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        Assert.Equal((long)StorageSchema.Version, (long)(await cmd.ExecuteScalarAsync(ct))!);
    }
}
