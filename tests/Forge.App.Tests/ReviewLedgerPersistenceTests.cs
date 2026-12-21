using Forge.Abstractions;
using Forge.App.Git;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

public sealed class ReviewLedgerPersistenceTests : IDisposable
{
    private const string Session = "s1";
    private readonly string dir = TempDirectories.Create("forge-ledger-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private ReviewStore NewReviews() => new(dir);

    private static StepReviewLedger Ledger(ReviewStore reviews) => new(new StepReviewLedgerStore(reviews));

    [Fact]
    public async Task Verdict_commit_and_rounds_survive_a_new_ledger()
    {
        var reviews = NewReviews();
        var first = Ledger(reviews);
        first.Record(Session, "1", ReviewVerdict.RequestChanges, "c1");
        first.Record(Session, "1", ReviewVerdict.RequestChanges, "c2");
        first.Record(Session, "2", ReviewVerdict.Approve, "c3");
        await first.FlushAsync();

        var second = Ledger(reviews);
        await second.EnsureLoadedAsync(Session, CancellationToken.None);

        var one = second.Find(Session, "1");
        Assert.NotNull(one);
        Assert.Equal(ReviewVerdict.RequestChanges, one.Verdict);
        Assert.Equal("c2", one.CommitId);
        Assert.Equal(2, second.Rounds(Session, "1"));
        Assert.Equal(ReviewVerdict.Approve, second.Find(Session, "2")!.Verdict);
        Assert.Equal(0, second.Rounds(Session, "2"));
    }

    [Fact]
    public async Task Forget_is_persisted()
    {
        var reviews = NewReviews();
        var first = Ledger(reviews);
        first.Record(Session, "1", ReviewVerdict.Approve, "c1");
        first.Forget(Session, "1");
        await first.FlushAsync();

        var second = Ledger(reviews);
        await second.EnsureLoadedAsync(Session, CancellationToken.None);
        Assert.Null(second.Find(Session, "1"));
    }

    [Fact]
    public async Task Entry_recorded_in_this_host_wins_over_the_stored_one()
    {
        var reviews = NewReviews();
        var first = Ledger(reviews);
        first.Record(Session, "1", ReviewVerdict.Approve, "old");
        await first.FlushAsync();

        var second = Ledger(reviews);
        second.Record(Session, "1", ReviewVerdict.RequestChanges, "new");
        await second.EnsureLoadedAsync(Session, CancellationToken.None);
        Assert.Equal("new", second.Find(Session, "1")!.CommitId);
    }

    [Fact]
    public async Task Deleting_a_session_removes_its_verdicts()
    {
        var reviews = NewReviews();
        var first = Ledger(reviews);
        first.Record(Session, "1", ReviewVerdict.Approve, "c1");
        first.Record("other", "1", ReviewVerdict.Approve, "c9");
        await first.FlushAsync();

        await reviews.DeleteSessionAsync(Session, TestContext.Current.CancellationToken);

        var second = Ledger(reviews);
        await second.EnsureLoadedAsync(Session, CancellationToken.None);
        await second.EnsureLoadedAsync("other", CancellationToken.None);
        Assert.Null(second.Find(Session, "1"));
        Assert.NotNull(second.Find("other", "1"));
    }

    private sealed class FlakyStore : IStepReviewStore
    {
        public int Loads;

        public Task<IReadOnlyList<StepReviewEntry>> LoadAsync(string sessionId, CancellationToken ct)
        {
            if (++Loads == 1)
            {
                throw new IOException("locked");
            }

            return Task.FromResult<IReadOnlyList<StepReviewEntry>>([new StepReviewEntry("1", new StepReviewRecord(ReviewVerdict.Approve, "c", DateTimeOffset.UtcNow), 0)]);
        }

        public Task SaveAsync(string sessionId, StepReviewEntry entry, CancellationToken ct) => throw new IOException("locked");

        public Task DeleteAsync(string sessionId, string stepId, CancellationToken ct) => throw new IOException("locked");
    }

    [Fact]
    public async Task A_failing_store_never_throws_and_a_failed_load_is_retried()
    {
        var store = new FlakyStore();
        var ledger = new StepReviewLedger(store);

        await ledger.EnsureLoadedAsync(Session, CancellationToken.None);
        Assert.Null(ledger.Find(Session, "1"));

        ledger.Record(Session, "2", ReviewVerdict.Approve, "c");
        ledger.Forget(Session, "2");
        await ledger.FlushAsync();

        await ledger.EnsureLoadedAsync(Session, CancellationToken.None);
        Assert.Equal(2, store.Loads);
        Assert.NotNull(ledger.Find(Session, "1"));
    }

    [Fact]
    public async Task A_forget_before_the_load_runs_is_not_undone_by_the_stored_row()
    {
        var reviews = NewReviews();
        var first = Ledger(reviews);
        first.Record(Session, "1", ReviewVerdict.Approve, "c1");
        await first.FlushAsync();

        var second = Ledger(reviews);
        var loading = second.EnsureLoadedAsync(Session, CancellationToken.None);
        second.Forget(Session, "1");
        await loading;
        await second.FlushAsync();
        Assert.Null(second.Find(Session, "1"));

        var third = Ledger(reviews);
        await third.EnsureLoadedAsync(Session, CancellationToken.None);
        Assert.Null(third.Find(Session, "1"));
    }

    [Fact]
    public async Task Concurrent_records_and_forgets_leave_memory_and_database_in_the_same_state()
    {
        var reviews = NewReviews();
        for (var round = 0; round < 20; round++)
        {
            var ledger = Ledger(reviews);
            var step = "r" + round;
            await Task.WhenAll(
                Task.Run(() => ledger.Record(Session, step, ReviewVerdict.Approve, "c"), TestContext.Current.CancellationToken),
                Task.Run(() => ledger.Forget(Session, step), TestContext.Current.CancellationToken));
            await ledger.FlushAsync();

            var fresh = Ledger(reviews);
            await fresh.EnsureLoadedAsync(Session, CancellationToken.None);
            // Both sides must agree on the entry itself, not just on whether it exists: same verdict, commit and reviewed SHAs.
            Assert.Equal(ledger.Find(Session, step), fresh.Find(Session, step));
        }
    }

    [Fact]
    public void StepReviewRecord_equality_compares_ReviewedShas_by_sequence()
    {
        var at = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var a = new StepReviewRecord(ReviewVerdict.Approve, "c1", at, ["sha1", "sha2"]);
        var b = new StepReviewRecord(ReviewVerdict.Approve, "c1", at, ["sha1", "sha2"]);
        var reversed = new StepReviewRecord(ReviewVerdict.Approve, "c1", at, ["sha2", "sha1"]);
        var empty = new StepReviewRecord(ReviewVerdict.Approve, "c1", at, []);
        var nullShas = new StepReviewRecord(ReviewVerdict.Approve, "c1", at, null);

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, reversed);
        Assert.NotEqual(empty, nullShas);
        Assert.NotEqual(empty.GetHashCode(), nullShas.GetHashCode());
    }
}
