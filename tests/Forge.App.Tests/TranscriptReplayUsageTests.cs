using Forge.Abstractions;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Replaying a stored session sums the same five columns the live strip accumulates; the hour-lived cache write is the one
/// that used to be dropped, which under-reported a reopened session's spend (it is priced apart and is not part of the input).
/// </summary>
public sealed class TranscriptReplayUsageTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 18, 1, 0, 0, TimeSpan.Zero);

    private static List<StoredMessage> Session(params TokenUsage[] usages)
    {
        var messages = new List<StoredMessage> { new(1, ChatMessage.User("hi"), null, At) };
        long seq = 2;
        foreach (var usage in usages)
        {
            messages.Add(new StoredMessage(seq++, ChatMessage.Assistant("hello"), usage, At));
        }

        messages.Add(new StoredMessage(seq, ChatMessage.User("again"), null, At));
        return messages;
    }

    [Fact]
    public void The_hour_lived_cache_write_is_summed_with_the_other_four_columns()
    {
        var total = TranscriptReplay.Apply(
            new TranscriptViewModel(collapseOlderTurns: false),
            Session(new TokenUsage(1000, 200, 5000, 142, 42), new TokenUsage(500, 100, 0, 0, 8)),
            []);

        Assert.Equal(1500, total.InputTokens);
        Assert.Equal(300, total.OutputTokens);
        Assert.Equal(5000, total.CacheReadTokens);
        Assert.Equal(142, total.CacheWriteTokens);
        Assert.Equal(50, total.CacheWrite1hTokens);
    }

    [Fact]
    public void The_reopened_context_reading_is_the_newest_measured_assistant_until_a_completed_compaction()
    {
        var messages = new List<StoredMessage>
        {
            new(1, ChatMessage.User("hi"), null, At),
            new(2, ChatMessage.Assistant("first"), new TokenUsage(1_000, 100, 900, 0, 0), At),
            new(3, ChatMessage.User("more"), null, At),
            new(4, ChatMessage.Assistant("second"), new TokenUsage(2_000, 200, 1_800, 0, 0), At),
        };

        Assert.Equal(2_200, TranscriptReplay.LastMeasuredContextTokens(messages, []));

        var completed = new CompactionRecord(
            "session",
            5,
            CompactionStatus.Completed,
            CompactionReason.Auto,
            "summary",
            At: At);
        Assert.Null(TranscriptReplay.LastMeasuredContextTokens(messages, [completed]));

        // A failed compaction kept nothing compacted, so the previous measured reading still describes this context.
        Assert.Equal(2_200, TranscriptReplay.LastMeasuredContextTokens(messages, [completed with { Status = CompactionStatus.Failed }]));
        Assert.Null(TranscriptReplay.LastMeasuredContextTokens([new(1, ChatMessage.User("hi"), null, At)], []));
    }
}
