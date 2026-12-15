using Forge.Abstractions;

namespace Forge.App.ViewModels;

/// <summary>
/// Reads single stored messages of one session for the transcript rows that keep only their facts: the drawer asks for the
/// text of the one selected step when it opens and releases it when the selection moves (see
/// <see cref="TurnBarViewModel"/>).
/// <para>Everything runs on the thread pool: the SQLite store's async surface is synchronous under the hood, and callers sit
/// on the UI thread. A missing session or message answers null; store failures propagate for the drawer to log once.</para>
/// </summary>
internal sealed class TranscriptMessageSource
{
    private readonly ISessionStore store;
    private readonly string sessionId;

    public TranscriptMessageSource(ISessionStore store, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        this.store = store;
        this.sessionId = sessionId;
    }

    /// <summary>The reader for a session, or null when there is no store to read from (rows then keep their text inline).</summary>
    public static TranscriptMessageSource? Create(ISessionStore? store, string? sessionId) =>
        store is null || string.IsNullOrEmpty(sessionId) ? null : new TranscriptMessageSource(store, sessionId);

    /// <summary>The stored arguments JSON of one call (its <see cref="ToolCallBlock"/> in the assistant message), or null.</summary>
    public async Task<string?> ReadToolArgumentsAsync(long seq, string callId, CancellationToken ct)
    {
        var stored = await ReadAsync(seq, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return null;
        }

        foreach (var block in stored.Message.Content)
        {
            if (block is ToolCallBlock call && string.Equals(call.Id, callId, StringComparison.Ordinal))
            {
                return call.ArgumentsJson;
            }
        }

        return null;
    }

    /// <summary>The flattened result text of one call (its <see cref="ToolResultBlock"/> in the tool message), or null.</summary>
    public async Task<string?> ReadToolResultAsync(long seq, string callId, CancellationToken ct)
    {
        var stored = await ReadAsync(seq, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return null;
        }

        foreach (var block in stored.Message.Content)
        {
            if (block is ToolResultBlock result && string.Equals(result.CallId, callId, StringComparison.Ordinal))
            {
                return result.Content;
            }
        }

        return null;
    }

    /// <summary>
    /// The text of the <paramref name="blockIndex"/>-th non-empty <see cref="ThinkingBlock"/> of the assistant message (the
    /// same ruler <c>AgentAssistantPersisted.ThinkingBlocks</c> counts), or null.
    /// </summary>
    public async Task<string?> ReadThinkingAsync(long seq, int blockIndex, CancellationToken ct)
    {
        var stored = await ReadAsync(seq, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return null;
        }

        var seen = 0;
        foreach (var block in stored.Message.Content)
        {
            if (block is ThinkingBlock thinking && thinking.Text.Length > 0)
            {
                if (seen == blockIndex)
                {
                    return thinking.Text;
                }

                seen++;
            }
        }

        return null;
    }

    private Task<StoredMessage?> ReadAsync(long seq, CancellationToken ct) =>
        Task.Run(
            async () =>
            {
                await foreach (var stored in store.ReadAsync(sessionId, seq, seq, ct).ConfigureAwait(false))
                {
                    return stored;
                }

                return null;
            },
            ct);
}
