using Forge.App.Git;
using Forge.Core.Tools;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A review database created before blocked-approval rounds were recorded gains the column when opened and keeps writing
/// the count with its step verdict rows.
/// </summary>
public sealed class ReviewStoreBlockedRoundsMigrationTests : IDisposable
{
    private const string Session = "s1";
    private readonly string root = TempDirectories.Create("forge-review-blocked-migration-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(root);
    }

    [Fact]
    public async Task An_old_step_verdict_table_gains_blocked_rounds_and_round_trips_the_count()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = Path.Combine(root, "old-db");
        Directory.CreateDirectory(data);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(data, ReviewStore.DatabaseFileName)}"))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE step_review_verdicts (
                    session_id TEXT NOT NULL,
                    step_id TEXT NOT NULL,
                    verdict INTEGER NOT NULL,
                    commit_id TEXT NULL,
                    at TEXT NOT NULL,
                    rounds INTEGER NOT NULL DEFAULT 0,
                    reviewed_shas_json TEXT NULL,
                    PRIMARY KEY (session_id, step_id)
                ) WITHOUT ROWID;
                INSERT INTO step_review_verdicts (session_id, step_id, verdict, commit_id, at, rounds, reviewed_shas_json)
                VALUES ('s1', 'old-step', 2, 'abc1234', '2026-01-01T00:00:00.0000000+00:00', 1, NULL);
                """;
            await command.ExecuteNonQueryAsync(ct);
        }

        using var store = new ReviewStore(data);
        var existing = Assert.Single(await store.GetStepVerdictsAsync(Session, ct));
        Assert.Equal("old-step", existing.StepId);
        Assert.Equal(0, existing.BlockedRounds);

        await store.SaveStepVerdictAsync(
            new StepVerdictRow(Session, "new-step", 0, null, DateTimeOffset.UtcNow, 0, null, BlockedRounds: 2),
            ct);

        var rows = await store.GetStepVerdictsAsync(Session, ct);
        var saved = Assert.Single(rows, row => row.StepId == "new-step");
        Assert.Equal(0, saved.Verdict);
        Assert.Equal(2, saved.BlockedRounds);
        Assert.Equal(0, Assert.Single(rows, row => row.StepId == "old-step").BlockedRounds);
    }

    [Fact]
    public async Task Blocked_rounds_recorded_without_a_verdict_survive_a_restart_as_no_verdict()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = Path.Combine(root, "ledger");
        Directory.CreateDirectory(data);
        using var reviews = new ReviewStore(data);
        var store = new StepReviewLedgerStore(reviews);
        var first = new StepReviewLedger(store);

        Assert.Equal(1, first.NoteBlockedApproval(Session, "blocked-step"));
        Assert.Equal(2, first.NoteBlockedApproval(Session, "blocked-step"));
        await first.FlushAsync();

        var second = new StepReviewLedger(store);
        await second.EnsureLoadedAsync(Session, ct);
        Assert.Null(second.Find(Session, "blocked-step"));
        Assert.Equal(2, second.BlockedRounds(Session, "blocked-step"));
    }
}
