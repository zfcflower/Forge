using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The ACP primer summarizes the newest completed transcript text from a bounded tail read; a completed compaction's
/// summary stands in for the older history it replaced and shares the same character budget.
/// </summary>
public sealed class AcpTranscriptSummaryTests : IDisposable
{
    private const string Header = "Earlier in this Forge session";

    private readonly string directory = TempDirectories.Create("forge-acp-summary-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Without_a_compaction_the_summary_keeps_the_newest_lines_and_drops_the_current_prompt()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "summary", ct);
        for (var turn = 1; turn <= 26; turn++)
        {
            await store.AppendAsync(row.Id, ChatMessage.User($"user {turn}"), null, ct);
            await store.AppendAsync(row.Id, ChatMessage.Assistant($"assistant {turn}"), null, ct);
        }

        await store.AppendAsync(row.Id, ChatMessage.User("current prompt"), null, ct);
        var probe = new ProbeSessionStore(store);
        var summary = await SessionRuntime.BuildAcpTranscriptSummaryAsync(probe, row.Id, ct);

        Assert.NotNull(summary);
        Assert.StartsWith(Header, summary, StringComparison.Ordinal);
        Assert.Equal(0, probe.FullMessageReads);
        Assert.True(probe.TailReads > 0);
        var lines = summary.Split('\n');
        Assert.Equal("assistant: assistant 26", lines[1]);
        Assert.Equal("user: user 26", lines[2]);
        Assert.Contains("assistant: assistant 15", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("user: user 15", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("assistant: assistant 14", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("current prompt", summary, StringComparison.Ordinal);
        Assert.True(summary.Length <= SessionRuntime.AcpSummaryChars);
    }

    [Fact]
    public async Task A_completed_compaction_summary_replaces_older_messages_and_shares_the_budget()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "summary with compaction", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("before compaction"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("old reply"), null, ct);
        const string checkpoint = "## Objective\n- keep the checkpoint summary";
        await AppendCompactionAsync(store, row, CompactionStatus.Completed, checkpoint, "keep");
        await store.AppendAsync(row.Id, ChatMessage.User("newer question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("newer answer"), null, ct);
        await AppendCompactionAsync(store, row, CompactionStatus.Failed, "failed summary", "fail");
        await store.AppendAsync(row.Id, ChatMessage.User("current prompt"), null, ct);

        var summary = await SessionRuntime.BuildAcpTranscriptSummaryAsync(store, row.Id, ct);

        Assert.NotNull(summary);
        Assert.True(summary.Length <= SessionRuntime.AcpSummaryChars);
        Assert.DoesNotContain("before compaction", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("old reply", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("failed summary", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("current prompt", summary, StringComparison.Ordinal);
        Assert.Contains("assistant: newer answer", summary, StringComparison.Ordinal);
        Assert.Contains("user: newer question", summary, StringComparison.Ordinal);
        Assert.Contains("summary: " + checkpoint, summary, StringComparison.Ordinal);
        Assert.True(
            summary.IndexOf("assistant: newer answer", StringComparison.Ordinal)
            < summary.IndexOf("user: newer question", StringComparison.Ordinal));
        Assert.True(
            summary.IndexOf("user: newer question", StringComparison.Ordinal)
            < summary.IndexOf("summary: " + checkpoint, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Long_lines_and_checkpoints_clip_inside_the_shared_budget_and_empty_histories_return_null()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "long summary", ct);
        Assert.Null(await SessionRuntime.BuildAcpTranscriptSummaryAsync(store, row.Id, ct));

        await store.AppendAsync(row.Id, ChatMessage.User("current prompt"), null, ct);
        Assert.Null(await SessionRuntime.BuildAcpTranscriptSummaryAsync(store, row.Id, ct));

        var checkpoint = new string('S', 6_000);
        await AppendCompactionAsync(store, row, CompactionStatus.Completed, checkpoint, "long-checkpoint");
        await store.AppendAsync(row.Id, ChatMessage.Assistant("short reply after checkpoint"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.User("current prompt"), null, ct);

        var clippedCheckpoint = await SessionRuntime.BuildAcpTranscriptSummaryAsync(store, row.Id, ct);

        Assert.NotNull(clippedCheckpoint);
        Assert.True(clippedCheckpoint.Length <= SessionRuntime.AcpSummaryChars);
        Assert.Contains("summary: " + new string('S', 100), clippedCheckpoint, StringComparison.Ordinal);
        Assert.Contains("assistant: short reply after checkpoint", clippedCheckpoint, StringComparison.Ordinal);
        Assert.Contains("…", clippedCheckpoint, StringComparison.Ordinal);

        // A long recent message and a short checkpoint both stay inside the shared budget.
        var row2 = await store.CreateSessionAsync(directory, "long message", ct);
        await AppendCompactionAsync(store, row2, CompactionStatus.Completed, "short checkpoint", "short");
        await store.AppendAsync(row2.Id, ChatMessage.Assistant(new string('R', 6_000)), null, ct);
        await store.AppendAsync(row2.Id, ChatMessage.User("current prompt"), null, ct);

        var clippedMessage = await SessionRuntime.BuildAcpTranscriptSummaryAsync(store, row2.Id, ct);

        Assert.NotNull(clippedMessage);
        Assert.True(clippedMessage.Length <= SessionRuntime.AcpSummaryChars);
        Assert.Contains("summary: short checkpoint", clippedMessage, StringComparison.Ordinal);
        Assert.Contains("assistant: " + new string('R', 100), clippedMessage, StringComparison.Ordinal);
        Assert.Contains("…", clippedMessage, StringComparison.Ordinal);
    }

    private async Task AppendCompactionAsync(
        SqliteSessionStore store,
        SessionInfo row,
        CompactionStatus status,
        string summary,
        string inputId)
    {
        var seq = await store.AppendCompactionAsync(
            row.Id,
            new CompactionRecord(row.Id, 0, CompactionStatus.Running, CompactionReason.Manual, string.Empty),
            ct);
        await store.UpdateCompactionAsync(
            new CompactionRecord(row.Id, seq, status, CompactionReason.Manual, summary)
            {
                Error = status == CompactionStatus.Failed ? "failed" : null,
                InputId = inputId,
            },
            ct);
    }
}
