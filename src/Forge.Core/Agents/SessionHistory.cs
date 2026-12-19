using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// Loads a session's active model context the way OpenCode does: the latest completed compaction checkpoint (with its
/// recent context rebuilt from the messages it references) followed by every message stored after that compaction.
/// The same load sanitizes crash leftovers and returns the entries, projected history and compaction state together so a
/// resumed instance never rebuilds its request from an unsanitized store read.
/// </summary>
internal static class SessionHistory
{
    internal const string InterruptedToolResultText = "This tool call was interrupted before its result was recorded.";

    internal sealed record SessionHistoryLoad(
        IReadOnlyList<AgentMessage> History,
        SessionCompactionState State,
        bool CompactionsSettled);

    internal static async Task<IReadOnlyList<AgentMessage>> LoadAsync(
        ISessionStore store,
        string sessionId,
        ModelSettings model,
        CancellationToken ct,
        string? credentialId = null)
    {
        var loaded = await LoadCoreAsync(store, sessionId, model, null, persistRepair: false, credentialId, ct).ConfigureAwait(false);
        return SessionProjection.ToHistory(loaded.Entries, model, credentialId);
    }

    internal static async Task<SessionHistoryLoad> LoadForResumeAsync(
        ISessionStore store,
        string sessionId,
        ModelSettings model,
        CancellationToken ct,
        string? credentialId = null)
    {
        var loaded = await LoadCoreAsync(store, sessionId, model, null, persistRepair: true, credentialId, ct).ConfigureAwait(false);
        return new SessionHistoryLoad(
            SessionProjection.ToHistory(loaded.Entries, model, credentialId),
            new SessionCompactionState(loaded.Entries),
            loaded.Compactions.All(static row => row.Status != CompactionStatus.Running));
    }

    /// <summary>
    /// The session's active context as stored entries: the latest completed compaction row, followed by messages with a
    /// greater sequence. The compaction entry's <see cref="CompactionEntry.RecentText"/> is reconstructed on demand from the
    /// messages between its <see cref="CompactionRecord.KeepSeq"/> and its own sequence.
    /// </summary>
    internal static Task<IReadOnlyList<CompactionEntry>> LoadEntriesAsync(
        ISessionStore store,
        string sessionId,
        ModelSettings model,
        CancellationToken ct,
        string? credentialId = null) =>
        LoadEntriesAsync(store, sessionId, model, null, ct, credentialId);

    internal static async Task<IReadOnlyList<CompactionEntry>> LoadEntriesAsync(
        ISessionStore store,
        string sessionId,
        ModelSettings model,
        IReadOnlyList<CompactionRecord>? compactions,
        CancellationToken ct,
        string? credentialId = null)
    {
        var loaded = await LoadCoreAsync(store, sessionId, model, compactions, persistRepair: false, credentialId, ct).ConfigureAwait(false);
        return loaded.Entries;
    }

    private sealed record LoadedSession(List<CompactionEntry> Entries, IReadOnlyList<CompactionRecord> Compactions);

    private static async Task<LoadedSession> LoadCoreAsync(
        ISessionStore store,
        string sessionId,
        ModelSettings model,
        IReadOnlyList<CompactionRecord>? compactions,
        bool persistRepair,
        string? credentialId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(model);
        var rows = compactions ?? await store.GetCompactionsAsync(sessionId, ct).ConfigureAwait(false);
        CompactionRecord? latest = null;
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            if (rows[index].Status == CompactionStatus.Completed
                && SessionProjection.Replayable(rows[index], model, credentialId))
            {
                latest = rows[index];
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
            entries.Add(new CompactionEntry(
                stored.Seq,
                stored.Message,
                stored.Usage,
                stored.At,
                ModelKey: stored.ModelKey,
                InjectedTokens: stored.InjectedTokens));
        }

        var sanitized = await SanitizeAsync(store, sessionId, model, entries, persistRepair, credentialId, ct).ConfigureAwait(false);
        return new LoadedSession(sanitized, rows);
    }

    /// <summary>
    /// The raw stored messages after the latest completed non-native compaction, skipping provider-native windows the way
    /// OpenCode's <c>SessionHistory.load(db, sessionID, "local")</c> does. Native trigger compaction keeps its recent user
    /// task inputs from this view so an earlier native window never hides the original transcript.
    /// </summary>
    internal static async Task<List<ChatMessage>> LoadLocalMessagesAsync(
        ISessionStore store,
        string sessionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var from = 1L;
        var compactions = await store.GetCompactionsAsync(sessionId, ct).ConfigureAwait(false);
        for (var index = compactions.Count - 1; index >= 0; index--)
        {
            var row = compactions[index];
            if (row.Status == CompactionStatus.Completed && string.IsNullOrEmpty(row.NativeJson))
            {
                from = row.Seq + 1;
                break;
            }
        }

        var messages = new List<ChatMessage>();
        await foreach (var stored in store.ReadAsync(sessionId, from, null, ct).ConfigureAwait(false))
        {
            if (SessionProjection.InContext(stored.Message))
            {
                messages.Add(stored.Message);
            }
        }

        return messages;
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

        var entries = new List<CompactionEntry>();
        await foreach (var stored in store.ReadAsync(sessionId, keepSeq, compaction.Seq - 1, ct).ConfigureAwait(false))
        {
            entries.Add(new CompactionEntry(stored.Seq, stored.Message, stored.Usage, stored.At, ModelKey: stored.ModelKey));
        }

        return SessionRecentText.RecentText(entries, keepSeq, compaction.Seq);
    }

    /// <summary>
    /// Repairs the one broken frame a crash can leave in an active context: an orphaned tool result is dropped, an
    /// unanswered tool call at the end gets synthetic error results appended on resume (and persisted, so a later user
    /// message cannot turn it into a middle orphan), and an older middle orphan has its unmatched tool call blocks removed.
    /// Read-only loads strip an end orphan in memory instead of writing to the store while a live turn may still be running.
    /// </summary>
    private static async Task<List<CompactionEntry>> SanitizeAsync(
        ISessionStore store,
        string sessionId,
        ModelSettings model,
        List<CompactionEntry> entries,
        bool persistRepair,
        string? credentialId,
        CancellationToken ct)
    {
        var result = new List<CompactionEntry>(entries.Count);
        var pendingCalls = new List<string>();
        var pendingAssistant = -1;
        foreach (var entry in entries)
        {
            var (head, tail) = SessionProjection.Project(entry, model, credentialId);
            if (head is null && tail is null)
            {
                result.Add(entry);
                continue;
            }

            if (entry.Message is { Role: MessageRole.Tool } toolMessage)
            {
                if (pendingCalls.Count == 0)
                {
                    continue;
                }

                var kept = new List<ContentBlock>(toolMessage.Content.Count);
                var keptResults = 0;
                foreach (var block in toolMessage.Content)
                {
                    if (block is ToolResultBlock resultBlock)
                    {
                        if (pendingCalls.Remove(resultBlock.CallId))
                        {
                            kept.Add(block);
                            keptResults++;
                        }
                    }
                    else
                    {
                        kept.Add(block);
                    }
                }

                if (keptResults == 0)
                {
                    continue;
                }

                result.Add(kept.Count == toolMessage.Content.Count
                    ? entry
                    : entry with { Message = toolMessage with { Content = kept } });
                if (pendingCalls.Count == 0)
                {
                    pendingAssistant = -1;
                }

                continue;
            }

            if (pendingCalls.Count > 0)
            {
                RepairMiddleOrphan(result, pendingAssistant, pendingCalls);
                pendingCalls.Clear();
                pendingAssistant = -1;
            }

            result.Add(entry);
            if (entry.Message is { Role: MessageRole.Assistant } assistant)
            {
                foreach (var block in assistant.Content)
                {
                    if (block is ToolCallBlock call)
                    {
                        pendingCalls.Add(call.Id);
                    }
                }

                if (pendingCalls.Count > 0)
                {
                    pendingAssistant = result.Count - 1;
                }
            }
        }

        if (pendingCalls.Count > 0)
        {
            if (persistRepair)
            {
                var blocks = new List<ContentBlock>(pendingCalls.Count);
                foreach (var callId in pendingCalls)
                {
                    blocks.Add(new ToolResultBlock(callId, HarnessMarkers.Reminder(InterruptedToolResultText), IsError: true));
                }

                var message = new ChatMessage(MessageRole.Tool, blocks);
                var seq = await store.AppendAsync(sessionId, message, null, ct).ConfigureAwait(false);
                result.Add(new CompactionEntry(seq, message, null, DateTimeOffset.UtcNow));
            }
            else
            {
                RepairMiddleOrphan(result, pendingAssistant, pendingCalls);
                pendingCalls.Clear();
            }
        }

        return result;
    }

    private static void RepairMiddleOrphan(List<CompactionEntry> entries, int index, List<string> pendingCalls)
    {
        if (index < 0 || index >= entries.Count || entries[index].Message is not { Role: MessageRole.Assistant } message)
        {
            return;
        }

        var content = new List<ContentBlock>(message.Content.Count);
        var changed = false;
        foreach (var block in message.Content)
        {
            if (block is ToolCallBlock call && pendingCalls.RemoveAll(id => string.Equals(id, call.Id, StringComparison.Ordinal)) > 0)
            {
                changed = true;
                continue;
            }

            content.Add(block);
        }

        if (!changed)
        {
            return;
        }

        if (content.Count == 0)
        {
            entries.RemoveAt(index);
        }
        else
        {
            entries[index] = entries[index] with { Message = message with { Content = content } };
        }
    }
}
