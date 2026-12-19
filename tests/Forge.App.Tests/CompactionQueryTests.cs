using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Targeted compaction queries return only the rows a page or check needs, so replay and manual admission do not read every
/// historical compaction row.
/// </summary>
public sealed class CompactionQueryTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-compaction-query-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Range_and_latest_completed_compaction_queries_use_exact_bounds_and_status()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "compaction queries", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        var first = await store.AppendCompactionAsync(row.Id, Running(row), ct);
        await store.UpdateCompactionAsync(Completed(row, first, "first"), ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        var failed = await store.AppendCompactionAsync(row.Id, Running(row), ct);
        await store.UpdateCompactionAsync(
            new CompactionRecord(row.Id, failed, CompactionStatus.Failed, CompactionReason.Manual, string.Empty, Error: "failed"),
            ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        var latest = await store.AppendCompactionAsync(row.Id, Running(row), ct);
        await store.UpdateCompactionAsync(Completed(row, latest, "latest"), ct);
        var running = await store.AppendCompactionAsync(row.Id, Running(row), ct);

        var range = await store.GetCompactionsAsync(row.Id, first + 1, running + 1, ct);
        Assert.Equal([failed, latest, running], range.Select(static record => record.Seq));

        Assert.Equal([first], (await store.GetCompactionsAsync(row.Id, first, first + 1, ct)).Select(static record => record.Seq));
        Assert.Empty(await store.GetCompactionsAsync(row.Id, first, first, ct));
        Assert.Empty(await store.GetCompactionsAsync(row.Id, running + 1, running + 2, ct));

        var newestCompleted = await store.GetLatestCompletedCompactionAsync(row.Id, ct);
        Assert.NotNull(newestCompleted);
        Assert.Equal(latest, newestCompleted.Seq);
        Assert.Equal("latest", newestCompleted.Summary);

        var missing = await store.CreateSessionAsync(directory, "none", ct);
        Assert.Null(await store.GetLatestCompletedCompactionAsync(missing.Id, ct));
    }

    [Fact]
    public async Task Replaying_a_page_reads_only_the_compactions_inside_its_range()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "page compactions", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        var older = await store.AppendCompactionAsync(row.Id, Running(row), ct);
        await store.UpdateCompactionAsync(Completed(row, older, "older"), ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);
        var newer = await store.AppendCompactionAsync(row.Id, Running(row), ct);
        await store.UpdateCompactionAsync(Completed(row, newer, "newer"), ct);
        var boundary = await store.AppendAsync(row.Id, ChatMessage.User("q3"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a3"), null, ct);

        var probe = new ProbeSessionStore(store);
        var beforeNewer = await TranscriptReplay.ReadPageAsync(probe, null, row.Id, boundary, 2, ct);
        Assert.Equal([newer], beforeNewer.Compactions.Select(static record => record.Seq));

        var beforeExcluded = await TranscriptReplay.ReadPageAsync(probe, null, row.Id, newer, 2, ct);
        Assert.Empty(beforeExcluded.Compactions);

        var newest = await TranscriptReplay.ReadPageAsync(probe, null, row.Id, long.MaxValue, 100, ct);
        Assert.Equal([older, newer], newest.Compactions.Select(static record => record.Seq));
        Assert.Equal(0, probe.FullCompactionReads);
    }

    private static CompactionRecord Running(SessionInfo row) =>
        new(row.Id, 0, CompactionStatus.Running, CompactionReason.Manual, string.Empty);

    private static CompactionRecord Completed(SessionInfo row, long seq, string summary) =>
        new(row.Id, seq, CompactionStatus.Completed, CompactionReason.Manual, summary);
}
