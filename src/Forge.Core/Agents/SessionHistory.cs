using Forge.Abstractions;
using Forge.Core.Storage;

namespace Forge.Core.Agents;

/// <summary>
/// Loads a session's active model context the way OpenCode does: the latest completed compaction checkpoint (with its
/// recent context rebuilt from the messages it references) followed by every message stored after that compaction.
/// </summary>
internal static class SessionHistory
{
    internal static async Task<IReadOnlyList<AgentMessage>> LoadAsync(
        ISessionStore store,
        string sessionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var entries = await LoadEntriesAsync(store, sessionId, ct).ConfigureAwait(false);
        var result = ToHistory(entries);

        // A crash can leave a leading orphaned tool result or a trailing unanswered tool call. Remove only that broken
        // frame; settled messages stay exactly as stored.
        while (result.Count > 0 && result[0].Message.Role == MessageRole.Tool)
        {
            result.RemoveAt(0);
        }

        while (result.Count > 0 && IsUnansweredToolTurn(result[^1].Message))
        {
            result.RemoveAt(result.Count - 1);
        }

        return result;
    }

    internal static List<AgentMessage> ToHistory(IEnumerable<CompactionEntry> entries)
    {
        var result = new List<AgentMessage>();
        foreach (var entry in entries)
        {
            if (entry.IsCompaction)
            {
                result.Add(new AgentMessage(
                    ChatMessage.User(SessionRecentText.Checkpoint(entry.Compaction!, entry.RecentText)),
                    entry.Seq));
            }
            else if (entry.Message is { } message)
            {
                result.Add(new AgentMessage(message, entry.Seq));
            }
        }

        return result;
    }

    /// <summary>
    /// The session's active context as stored entries: the latest completed compaction row, followed by messages with a
    /// greater sequence. The compaction entry's <see cref="CompactionEntry.RecentText"/> is reconstructed on demand from the
    /// messages between its <see cref="CompactionRecord.KeepSeq"/> and its own sequence.
    /// </summary>
    internal static async Task<IReadOnlyList<CompactionEntry>> LoadEntriesAsync(
        ISessionStore store,
        string sessionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var compactions = await store.GetCompactionsAsync(sessionId, ct).ConfigureAwait(false);
        CompactionRecord? latest = null;
        for (var index = compactions.Count - 1; index >= 0; index--)
        {
            if (compactions[index].Status == CompactionStatus.Completed)
            {
                latest = compactions[index];
                break;
            }
        }

        var entries = new List<CompactionEntry>();
        if (latest is { } compaction)
        {
            var recent = await RebuildRecentTextAsync(store, sessionId, compaction, ct).ConfigureAwait(false);
            entries.Add(new CompactionEntry(compaction.Seq, null, compaction.Usage, compaction.At, compaction, recent));
        }

        var from = latest is { } last ? last.Seq + 1 : 1;
        await foreach (var stored in store.ReadAsync(sessionId, from, null, ct).ConfigureAwait(false))
        {
            entries.Add(new CompactionEntry(stored.Seq, stored.Message, stored.Usage, stored.At, ModelKey: stored.ModelKey));
        }

        return entries;
    }

    private static async Task<string> RebuildRecentTextAsync(
        ISessionStore store,
        string sessionId,
        CompactionRecord compaction,
        CancellationToken ct)
    {
        if (compaction.KeepSeq is not { } keepSeq || keepSeq >= compaction.Seq)
        {
            return string.Empty;
        }

        var lines = new List<string>();
        await foreach (var stored in store.ReadAsync(sessionId, keepSeq, compaction.Seq - 1, ct).ConfigureAwait(false))
        {
            var text = SessionRecentText.MessageToText(stored.Message);
            if (text.Length > 0)
            {
                lines.Add(text);
            }
        }

        return string.Join("\n\n", lines);
    }

    /// <summary>An assistant turn whose tool results were never persisted, left behind by a crash mid-turn.</summary>
    private static bool IsUnansweredToolTurn(ChatMessage message)
    {
        if (message.Role != MessageRole.Assistant)
        {
            return false;
        }

        foreach (var block in message.Content)
        {
            if (block is ToolCallBlock)
            {
                return true;
            }
        }

        return false;
    }
}
