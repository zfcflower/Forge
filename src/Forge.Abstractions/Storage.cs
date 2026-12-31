namespace Forge.Abstractions;

/// <summary>
/// One stored message row. <paramref name="InjectedTokens"/> is the legacy request-time tail estimate captured in that row's
/// measured prompt before system updates became durable history rows; 0 for every current write.
/// </summary>
public sealed record StoredMessage(
    long Seq,
    ChatMessage Message,
    TokenUsage? Usage,
    DateTimeOffset At,
    string? ModelKey = null,
    int InjectedTokens = 0)
{
    /// <summary>Stable external message id independent of <see cref="Seq"/>; never reused after a committed rewind (#9).</summary>
    public string MessageId { get; init; } = string.Empty;
}

/// <summary>
/// One page of a session's messages read from the end: the messages in order, and how many user messages precede the page -
/// the number of rounds already played, which is what the transcript numbers its next round from.
/// </summary>
/// <param name="HasMore">The session has messages before this page.</param>
public sealed record SessionPage(IReadOnlyList<StoredMessage> Messages, long TurnsBefore, bool HasMore);

public enum CompactionStatus { Running, Completed, Failed }

public enum CompactionReason { Auto, Manual }

/// <summary>
/// One session compaction row, ordered with the session's messages by <see cref="Seq"/>. A completed row is the model-visible
/// checkpoint from that point on; <see cref="KeepSeq"/> names the first stored message serialized into its recent context.
/// </summary>
public sealed record CompactionRecord(
    string SessionId,
    long Seq,
    CompactionStatus Status,
    CompactionReason Reason,
    string Summary,
    string? ProviderId = null,
    string? Model = null,
    long? KeepSeq = null,
    string? Error = null,
    TokenUsage? Usage = null,
    string? MetadataJson = null,
    DateTimeOffset At = default)
{
    /// <summary>Provider-native window JSON when this row is a native compaction (empty summary).</summary>
    public string? NativeJson { get; init; }

    /// <summary>The manual request id this compaction answers, for idempotent admission.</summary>
    public string? InputId { get; init; }

    /// <summary>The delivery the manual request asked for (<c>steer</c> or <c>queue</c>); persisted so repeats answer the same inbox item.</summary>
    public string? InputDelivery { get; init; }

    /// <summary>Structured failure type, e.g. <c>compaction.interrupted</c>; null for a plain failure.</summary>
    public string? ErrorType { get; init; }

    /// <summary>Opaque credential identity that produced a native window; another identity does not replay it.</summary>
    public string? CredentialId { get; init; }
}

/// <summary>One tool and how many executed calls the session made with it (see <c>ISessionStore.ToolCallsAsync</c>).</summary>
public sealed record ToolCallCount(string Name, int Calls);

public interface ISessionStore
{
    Task<SessionInfo> CreateSessionAsync(string workspacePath, string title, CancellationToken ct);
    Task<SessionInfo?> GetSessionAsync(string sessionId, CancellationToken ct);
    Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string? workspacePath, CancellationToken ct);

    /// <summary>Appends one message and returns its sequence number (monotonic per session, starting at 1).</summary>
    /// <param name="modelKey">The model that produced an assistant message, when it carries token usage; null otherwise.</param>
    Task<long> AppendAsync(
        string sessionId,
        ChatMessage message,
        TokenUsage? usage,
        CancellationToken ct,
        string? modelKey = null);
    /// <summary>Reads messages with fromSeq &lt;= Seq &lt;= toSeq (toSeq null = to the end), in order.</summary>
    IAsyncEnumerable<StoredMessage> ReadAsync(string sessionId, long fromSeq, long? toSeq, CancellationToken ct);
    Task<long> LastSeqAsync(string sessionId, CancellationToken ct);

    /// <summary>
    /// The newest <paramref name="maxMessages"/> messages below <paramref name="beforeSeq"/> (<see cref="long.MaxValue"/> = the
    /// end), in order, with the turn count that precedes them: a transcript pages backwards from the end and has to number its
    /// rounds as if the whole session had been read. The default reads everything and takes the tail, so an implementer that
    /// cannot page is correct but slow; the SQLite store answers it with one bounded query. Shell and location-switched rows
    /// carry the user role but are context, not turns, so neither counts toward the rounds.
    /// <para>A page never starts inside a turn's content: it starts at the newest stored user message at or above its oldest
    /// message, so <paramref name="maxMessages"/> bounds the page from below rather than fixing its length. That is the
    /// store's own notion of a round boundary — one it can answer without the turn model, and a stored user message can also
    /// be an interjection inside a turn — so the reader, which has the turn rows, moves the start to the turn's opening user
    /// message before replaying (App: <c>TranscriptReplay.ReadPageAsync</c>). A seam inside a turn would draw that turn twice:
    /// once with its question, once as a round with no question of its own.</para>
    /// </summary>
    async Task<SessionPage> ReadTailAsync(string sessionId, long beforeSeq, int maxMessages, CancellationToken ct)
    {
        var all = new List<StoredMessage>();
        await foreach (var message in ReadAsync(sessionId, 1, beforeSeq == long.MaxValue ? null : beforeSeq - 1, ct))
        {
            all.Add(message);
        }

        var from = Math.Max(0, all.Count - Math.Max(1, maxMessages));
        while (from > 0 && all[from].Message.Role != MessageRole.User)
        {
            from--;
        }

        var page = all.GetRange(from, all.Count - from);
        var turnsBefore = 0L;
        for (var i = 0; i < from; i++)
        {
            if (IsTurnOpening(all[i]))
            {
                turnsBefore++;
            }
        }

        return new SessionPage(page, turnsBefore, from > 0);
    }

    /// <summary>
    /// The same page, for a reader that already counted the turns above the page boundary
    /// (<paramref name="turnsAboveBeforeSeq"/> = turn-opening user messages stored below <paramref name="beforeSeq"/>, which
    /// is the previous page's <see cref="SessionPage.TurnsBefore"/>): the page is numbered from that count minus the
    /// turn-opening user messages inside it, so the store need not walk the whole prefix again for a number the reader can
    /// derive (10k messages: the walk is 21-45 ms of every page, measured). Null asks the store to count, exactly like the
    /// overload above.
    /// <para>A store that cannot skip the walk keeps this default: the page is read the ordinary way and renumbered, which
    /// is correct but no faster. The count stays exact because the page it renumbers starts at its own oldest turn's user
    /// message: every turn-opening user message between the two boundaries is inside the page.</para>
    /// </summary>
    async Task<SessionPage> ReadTailAsync(
        string sessionId, long beforeSeq, int maxMessages, long? turnsAboveBeforeSeq, CancellationToken ct)
    {
        var page = await ReadTailAsync(sessionId, beforeSeq, maxMessages, ct).ConfigureAwait(false);
        if (turnsAboveBeforeSeq is not { } above || page.Messages.Count == 0)
        {
            return page;
        }

        var inside = 0L;
        foreach (var message in page.Messages)
        {
            if (IsTurnOpening(message))
            {
                inside++;
            }
        }

        return page with { TurnsBefore = above - inside };
    }

    private static bool IsTurnOpening(StoredMessage message) =>
        message.Message.Role == MessageRole.User
        && message.Message.Kind is not (MessageKind.Shell or MessageKind.LocationSwitched);

    /// <summary>Appends a running compaction row and returns its sequence number (shares the message sequence stream).</summary>
    Task<long> AppendCompactionAsync(string sessionId, CompactionRecord record, CancellationToken ct);

    /// <summary>Updates the summary, status and usage of the compaction row at <see cref="CompactionRecord.Seq"/>.</summary>
    Task UpdateCompactionAsync(CompactionRecord record, CancellationToken ct);

    /// <summary>
    /// Settles every compaction row of the session that is still Running as interrupted, returning the rows this call
    /// actually settled (newest first). A row another writer already completed or failed is never overwritten.
    /// </summary>
    async Task<IReadOnlyList<CompactionRecord>> SettleRunningCompactionsAsync(string sessionId, CancellationToken ct)
    {
        var rows = await GetCompactionsAsync(sessionId, ct).ConfigureAwait(false);
        List<CompactionRecord>? settled = null;
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            var row = rows[index];
            if (row.Status != CompactionStatus.Running)
            {
                continue;
            }

            var next = row with
            {
                Status = CompactionStatus.Failed,
                Error = CompactionErrors.InterruptedMessage,
                ErrorType = CompactionErrors.Interrupted,
            };
            await UpdateCompactionAsync(next, ct).ConfigureAwait(false);
            (settled ??= []).Add(next);
        }

        return settled ?? [];
    }

    /// <summary>
    /// Moves the compaction row at <paramref name="fromSeq"/> to the next sequence in the session's stream and applies
    /// <paramref name="record"/> (whose <see cref="CompactionRecord.Seq"/> is ignored). Returns the new sequence. A pending
    /// manual compaction admitted earlier executes at its boundary after later messages, so its checkpoint must sort after them.
    /// </summary>
    Task<long> MoveCompactionAsync(string sessionId, long fromSeq, CompactionRecord record, CancellationToken ct) =>
        throw new NotSupportedException(nameof(MoveCompactionAsync));

    /// <summary>
    /// All compaction rows of the session, oldest first.
    /// </summary>
    Task<IReadOnlyList<CompactionRecord>> GetCompactionsAsync(string sessionId, CancellationToken ct);

    /// <summary>
    /// The compaction rows of the session with <paramref name="fromSeq"/> &lt;= <see cref="CompactionRecord.Seq"/> &lt;
    /// <paramref name="beforeSeq"/>, oldest first. The default reads every row and filters, so an implementer that cannot
    /// query a range is correct but slow; the SQLite store answers it with one bounded query.
    /// </summary>
    async Task<IReadOnlyList<CompactionRecord>> GetCompactionsAsync(
        string sessionId,
        long fromSeq,
        long beforeSeq,
        CancellationToken ct)
    {
        if (beforeSeq <= fromSeq)
        {
            return [];
        }

        var rows = new List<CompactionRecord>();
        foreach (var row in await GetCompactionsAsync(sessionId, ct).ConfigureAwait(false))
        {
            if (row.Seq >= fromSeq && row.Seq < beforeSeq)
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>
    /// The newest completed compaction row of the session, or null when none completed. The default scans every row;
    /// the SQLite store reads the one row.
    /// </summary>
    async Task<CompactionRecord?> GetLatestCompletedCompactionAsync(string sessionId, CancellationToken ct)
    {
        var rows = await GetCompactionsAsync(sessionId, ct).ConfigureAwait(false);
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            if (rows[index].Status == CompactionStatus.Completed)
            {
                return rows[index];
            }
        }

        return null;
    }

    /// <summary>The compaction row that owns <paramref name="inputId"/>, including another session's row when it conflicts.</summary>
    Task<CompactionRecord?> FindCompactionByInputIdAsync(string inputId, CancellationToken ct) =>
        Task.FromResult<CompactionRecord?>(null);

    /// <summary>
    /// Executed tool calls this session made, by name: every call that ran, including the calls a <c>run_code</c> script made
    /// inside it (the script itself is one call too). Denied or refused calls never executed and are not counted. A store that
    /// does not keep the tally reports nothing rather than guessing.
    /// </summary>
    Task<IReadOnlyList<ToolCallCount>> ToolCallsAsync(string sessionId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ToolCallCount>>([]);

    /// <summary>
    /// Adds <paramref name="calls"/> executed calls of <paramref name="toolName"/> to <paramref name="sessionId"/>'s tally.
    /// Counted at execution time, so a call a script makes inside <c>run_code</c> is attributed to the tool that ran it. A
    /// store without a tally records nothing.
    /// </summary>
    Task RecordToolCallsAsync(string sessionId, string toolName, int calls, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Resolves a stable external message id (#9) to its sequence number; null when no message carries it.</summary>
    Task<long?> FindMessageSeqByExternalIdAsync(string sessionId, string messageId, CancellationToken ct) =>
        Task.FromResult<long?>(null);

    /// <summary>
    /// Records that <paramref name="sessionId"/>'s own turn is running, owned by this process: the durable claim a later
    /// startup resumes when this process dies before the turn really ends. A store that keeps no claims does nothing.
    /// </summary>
    Task ClaimTurnRunAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Deletes the turn claim: the turn really ended (its own outcome, or the user stopping it).</summary>
    Task ReleaseTurnRunAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Deletes one claim of any kind: the work it names is gone or was given up.</summary>
    Task ReleaseRunClaimAsync(RunClaimKind kind, string scope, string target, CancellationToken ct = default) =>
        Task.CompletedTask;

    /// <summary>Sets how many restarts have resumed a claim this process owns (a relaunched job inherits its predecessor's attempts).</summary>
    Task<bool> SetRunClaimAttemptsAsync(
        RunClaimKind kind,
        string scope,
        string target,
        int attempts,
        CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>Every durable run claim the store holds, earliest started first.</summary>
    Task<IReadOnlyList<RunClaim>> ListRunClaimsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RunClaim>>([]);

    /// <summary>
    /// Takes one orphaned claim over for this process - re-stamped as this process's and counted as one more resume
    /// attempt - only when the row still carried the owner and attempt count <paramref name="claim"/> names.
    /// </summary>
    Task<bool> TakeRunClaimAsync(RunClaim claim, CancellationToken ct = default) => Task.FromResult(false);
}

/// <summary>
/// History-level session operations beyond append: forking the settled history strictly before a message into a fresh session,
/// and removing a suffix of a session when a rewind is committed.
/// </summary>
public interface ISessionHistoryStore
{
    /// <summary>
    /// Copies the stored messages, compactions and per-turn metadata of <paramref name="sourceSessionId"/> strictly before
    /// <paramref name="beforeSeq"/> into the empty <paramref name="targetSessionId"/>. A value of <see cref="long.MaxValue"/>
    /// copies the whole session. Message and compaction sequence numbers and timestamps are kept; compaction request ids are
    /// cleared because they are idempotency keys of the source session. False when either session does not exist.
    /// </summary>
    Task<bool> CopyHistoryBeforeAsync(string sourceSessionId, string targetSessionId, long beforeSeq, CancellationToken ct);

    /// <summary>
    /// Deletes the messages and compactions at or after <paramref name="fromSeq"/>, together with the turn metrics and turn
    /// checkpoints of <paramref name="fromTurn"/> and later, and the session's provider continuation, tracked background
    /// jobs, queued inputs, pending synthetic deliveries and staged rewind. False when the session does not exist.
    /// </summary>
    Task<bool> DeleteFromAsync(string sessionId, long fromSeq, int fromTurn, CancellationToken ct);

    /// <summary>
    /// Deletes the messages and compactions at or after <paramref name="fromSeq"/>, together with the turn metrics and turn
    /// checkpoints of <paramref name="fromTurn"/> and later, without touching the session's provider continuation,
    /// background jobs, queued inputs, pending synthetic deliveries or staged rewind. False when the session does not exist.
    /// </summary>
    Task<bool> DeleteTurnAsync(string sessionId, long fromSeq, int fromTurn, CancellationToken ct);
}
