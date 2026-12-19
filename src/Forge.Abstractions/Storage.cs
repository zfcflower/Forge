namespace Forge.Abstractions;

/// <summary>
/// Lifecycle of a stored session. <see cref="Deleted"/> is a soft delete: the row and its messages stay, the
/// directory went to the system trash (when Forge owned it), and only a purge removes the row.
/// </summary>
public enum SessionStatus { Active, Archived, Deleted }

    /// <summary>
    /// The agent's working directory (a worktree, the repository root, or a general-area scratch folder); model-spawned
    /// sub-agent sessions carry <see cref="ParentSessionId"/>.
    /// </summary>
public sealed record SessionInfo(string Id, string WorkspacePath, string Title, DateTimeOffset CreatedAt)
{
    public string? ProjectId { get; init; }

    public string? WorktreePath { get; init; }

    public string? Branch { get; init; }

    /// <summary>
    /// Working directory chosen for the session (<c>/cd</c>); null means <see cref="WorkspacePath"/>. The row keeps its
    /// project, worktree and ownership fields, so the tree and removal flows still follow the original workspace.
    /// </summary>
    public string? WorkingDirectory { get; init; }

    public string? ParentSessionId { get; init; }

    /// <summary>Agent kind of a sub-agent session (e.g. "Explore"); null for a main session.</summary>
    public string? AgentKind { get; init; }

    /// <summary>Full task text of a sub-agent session; null for a main session.</summary>
    public string? Task { get; init; }

    /// <summary>The model selected for this session, persisted with the row; null falls back to the app default.</summary>
    public ModelSettings? Model { get; init; }

    public SessionStatus Status { get; init; } = SessionStatus.Active;

    public DateTimeOffset LastActiveAt { get; init; }

    /// <summary>When the session was soft-deleted; null unless <see cref="Status"/> is <see cref="SessionStatus.Deleted"/>.</summary>
    public DateTimeOffset? DeletedAt { get; init; }

    /// <summary>Branch this session's worktree was forked from (parallel fork); null for a session that is not a fork.</summary>
    public string? ForkOfBranch { get; init; }

    /// <summary>Commit the fork branch started from; set together with <see cref="ForkOfBranch"/>.</summary>
    public string? ForkBaseSha { get; init; }

    /// <summary>Root of the handover / fork lineage; a store returns the session's own id when none is recorded.</summary>
    public string? LineageRootId { get; init; }

    /// <summary>How the session's context began.</summary>
    public SessionOrigin Origin { get; init; } = SessionOrigin.Cold;

    /// <summary>Hash of the last composed stable prefix (system prompt + tool definitions); null until first computed.</summary>
    public string? PrefixFingerprint { get; init; }

    /// <summary>Automation that created this session; null for a session the user created.</summary>
    public string? AutomationId { get; init; }

    /// <summary>Run that created this session; set together with <see cref="AutomationId"/>.</summary>
    public string? AutomationRunId { get; init; }

    /// <summary>
    /// Who named <see cref="Title"/>: null while it is still the creation default, <c>derived</c> for a placeholder the
    /// host derived from the first message, <c>agent</c> for a name the model wrote, <c>user</c> for a name a person typed.
    /// Only the first two may still be replaced (see <see cref="ISessionCatalog.TryTitleAsync"/>).
    /// </summary>
    public string? TitleSource { get; init; }
}

public sealed record SessionCreate(string WorkspacePath, string Title)
{
    public string? ProjectId { get; init; }

    public string? WorktreePath { get; init; }

    public string? Branch { get; init; }

    /// <summary>Working directory chosen for the session (<c>/cd</c>); null means <see cref="WorkspacePath"/>.</summary>
    public string? WorkingDirectory { get; init; }

    public string? ParentSessionId { get; init; }

    public string? AgentKind { get; init; }

    public string? Task { get; init; }

    /// <summary>The model selected for the new session; null uses the app default.</summary>
    public ModelSettings? Model { get; init; }

    /// <summary>Fork source branch; see <see cref="SessionInfo.ForkOfBranch"/>.</summary>
    public string? ForkOfBranch { get; init; }

    public string? ForkBaseSha { get; init; }

    /// <summary>Lineage root to record; null = the new session's own id.</summary>
    public string? LineageRootId { get; init; }

    public SessionOrigin Origin { get; init; } = SessionOrigin.Cold;

    /// <summary>See <see cref="SessionInfo.AutomationId"/>.</summary>
    public string? AutomationId { get; init; }

    public string? AutomationRunId { get; init; }
}

/// <summary>Filter for <see cref="ISessionCatalog.QueryAsync"/>; null members do not filter.</summary>
public sealed record SessionQuery
{
    public string? ProjectId { get; init; }

    public string? WorktreePath { get; init; }

    public SessionStatus? Status { get; init; }

    /// <summary>Null = any; empty string = main sessions only (no parent); otherwise children of that session.</summary>
    public string? ParentSessionId { get; init; }

    /// <summary>Exact workspace path; a value that is null does not filter.</summary>
    public string? WorkspacePath { get; init; }
}

/// <summary>
/// Session metadata beyond the message log: project/worktree binding, parent links, archive state and activity.
/// Implemented by the same store as <see cref="ISessionStore"/>; results are ordered by <see cref="SessionInfo.LastActiveAt"/> descending.
/// </summary>
public interface ISessionCatalog
{
    Task<SessionInfo> CreateAsync(SessionCreate request, CancellationToken ct);

    Task<IReadOnlyList<SessionInfo>> QueryAsync(SessionQuery query, CancellationToken ct);

    Task<bool> SetStatusAsync(string sessionId, SessionStatus status, CancellationToken ct);

    Task<bool> RenameAsync(string sessionId, string title, CancellationToken ct);

    /// <summary>
    /// Writes <paramref name="title"/> only while the session's title is still replaceable, and records
    /// <paramref name="source"/> as who wrote it. Precedence: <c>derived</c> replaces the creation default, <c>agent</c>
    /// replaces the default or a derived placeholder, and a title a person renamed (<see cref="RenameAsync"/>) is never
    /// replaced. One conditional statement, so two writers cannot both think they were first. False = nothing was written.
    /// </summary>
    Task<bool> TryTitleAsync(string sessionId, string title, string source, CancellationToken ct);

    Task TouchAsync(string sessionId, DateTimeOffset at, CancellationToken ct);

    /// <summary>Persists the model selected for a session (provider, model and reasoning effort).</summary>
    Task<bool> SetModelAsync(string sessionId, ModelSettings model, CancellationToken ct) =>
        Task.FromResult(false);

    /// <summary>Persists the agent kind the session's root agent runs. Null restores the default main agent.</summary>
    Task<bool> SetAgentKindAsync(string sessionId, string? agentKind, CancellationToken ct) =>
        Task.FromResult(false);

    /// <summary>
    /// Persists the session's working directory and appends the location-switched transcript message in one
    /// transaction; null <paramref name="directory"/> returns it to the stored workspace path. False when the session
    /// does not exist, leaving both unchanged.
    /// </summary>
    Task<bool> MoveWorkingDirectoryAsync(
        string sessionId,
        string? directory,
        ChatMessage message,
        CancellationToken ct) =>
        Task.FromResult(false);

    // ---- Session lifecycle. ----

    /// <summary>
    /// <see cref="SessionStatus.Archived"/> or <see cref="SessionStatus.Deleted"/> back into Active (the restore flow),
    /// clearing <c>deleted_at</c>; a Deleted session's Deleted descendants become Archived (readable, not resumed). A
    /// session that is already Active is left as it is. Returns false when the session does not exist.
    /// </summary>
    Task<bool> ActivateAsync(string sessionId, CancellationToken ct) =>
        throw new NotSupportedException(nameof(ActivateAsync));

    /// <summary>Sets Deleted + <c>deleted_at</c> on the sessions and all their descendants in one transaction; returns how many rows changed.</summary>
    Task<int> SoftDeleteAsync(IReadOnlyList<string> sessionIds, CancellationToken ct) =>
        throw new NotSupportedException(nameof(SoftDeleteAsync));

    /// <summary>
    /// Permanently deletes an Archived / Deleted session and its descendants: every <c>forge.db</c> row keyed by their
    /// session id (messages, search rows, summaries, todos, todo groups, plan summaries, turn checkpoints, the session
    /// rows), and <see cref="InvalidOperationException"/> when the session is still Active (archive it first). Returns the
    /// purged ids (self first), so the caller can clean files kept outside the database.
    /// </summary>
    Task<IReadOnlyList<string>> PurgeAsync(string sessionId, CancellationToken ct) =>
        throw new NotSupportedException(nameof(PurgeAsync));

    /// <summary>Archived and Deleted sessions matching <paramref name="query"/> (its <see cref="SessionQuery.Status"/> is ignored); newest activity first.</summary>
    Task<IReadOnlyList<SessionInfo>> ListHistoryAsync(SessionQuery query, CancellationToken ct) =>
        throw new NotSupportedException(nameof(ListHistoryAsync));

    /// <summary>
    /// Startup self-heal (section 7.6): every Active/Archived root session whose directory
    /// (<c>COALESCE(worktree_path, workspace_path)</c>) does not exist while its project root does becomes Deleted
    /// (descendants too). Sessions without a registered project, or whose project root is missing, are skipped.
    /// Writes one <see cref="StorageNoticeKinds.HealDeleted"/> notice when anything changed; returns the healed root ids.
    /// </summary>
    Task<IReadOnlyList<string>> HealMissingDirectoriesAsync(
        Func<string, bool> directoryExists,
        Func<string, bool> projectRootExists,
        CancellationToken ct) =>
        throw new NotSupportedException(nameof(HealMissingDirectoriesAsync));

    /// <summary>Records the stable-prefix hash; writes only when it differs from the stored value. Returns true when written.</summary>
    Task<bool> SetPrefixFingerprintAsync(string sessionId, string fingerprint, CancellationToken ct) =>
        throw new NotSupportedException(nameof(SetPrefixFingerprintAsync));

    /// <summary>
    /// Branch rename bookkeeping (section 7.8), one transaction: <c>branch</c> of every session of
    /// <paramref name="projectId"/> whose worktree is <paramref name="worktreePath"/> (occupancy-key comparison), and
    /// <c>fork_of_branch</c> of every session of the project that pointed at <paramref name="oldBranch"/>. Returns rows changed.
    /// </summary>
    Task<int> RenameBranchAsync(string projectId, string worktreePath, string oldBranch, string newBranch, CancellationToken ct) =>
        throw new NotSupportedException(nameof(RenameBranchAsync));

    /// <summary>Unacknowledged storage notices, oldest first.</summary>
    Task<IReadOnlyList<StorageNotice>> ReadNoticesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StorageNotice>>([]);

    Task AcknowledgeNoticesAsync(IReadOnlyList<long> noticeIds, CancellationToken ct) => Task.CompletedTask;
}

public sealed record StoredMessage(
    long Seq,
    ChatMessage Message,
    TokenUsage? Usage,
    DateTimeOffset At,
    string? ModelKey = null,
    int InjectedTokens = 0);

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

/// <summary>One search over session titles, user/assistant text and completed compaction summaries.</summary>
public sealed record SessionSearchQuery(
    string? Query,
    string? SessionId = null,
    string? ProjectId = null,
    string? Directory = null,
    bool? Subagents = null,
    int? Limit = null,
    int? Offset = null);

/// <summary>One indexed source of a matched session. <see cref="MessageId"/> is null for a title hit.</summary>
public sealed record SessionSearchMatch(string? MessageId, string Type, DateTimeOffset At, string Text);

/// <summary>A session matched by a search, with up to three source matches.</summary>
public sealed record SessionSearchHitSession(SessionInfo Session, IReadOnlyList<SessionSearchMatch> Matches);

/// <summary>Either a list of sessions or search results; <see cref="Next"/> is the offset of the next listed page.</summary>
public sealed record SessionSearchResult(
    IReadOnlyList<SessionSearchHitSession>? Results = null,
    IReadOnlyList<SessionInfo>? Sessions = null,
    int? Next = null);

public sealed record SessionReadQuery(
    string SessionId,
    string? MessageId = null,
    string Direction = "around",
    int Limit = 7,
    bool Full = false);

/// <summary>One visible transcript row returned by a session read: a stored message or a compaction row.</summary>
public sealed record SessionReadRow(
    string MessageId,
    string Type,
    DateTimeOffset At,
    ChatMessage? Message = null,
    CompactionRecord? Compaction = null,
    long Seq = 0);

public sealed record SessionReadResult(
    SessionInfo Session,
    IReadOnlyList<SessionReadRow> Messages,
    string? Older = null,
    string? Newer = null);

/// <summary>Cross-session full-text search and transcript paging (OpenCode's <c>opencode.session.search/read</c> backing service).</summary>
public interface ISessionSearchStore
{
    Task<SessionSearchResult> SearchSessionsAsync(SessionSearchQuery query, CancellationToken ct);

    /// <summary>Reads a page of visible rows; null when the session does not exist. Throws <see cref="SessionMessageNotFoundException"/> for a missing anchor.</summary>
    Task<SessionReadResult?> ReadSessionPageAsync(SessionReadQuery query, CancellationToken ct);
}

public sealed class SessionMessageNotFoundException(string sessionId, string messageId)
    : Exception($"Message {messageId} not found in session {sessionId}")
{
    public string SessionId { get; } = sessionId;

    public string MessageId { get; } = messageId;
}

public sealed class SessionSearchUnavailableException(string message) : Exception(message);

/// <summary>One tool and how many top-level calls the session made with it (see <c>ISessionStore.ToolCallsAsync</c>).</summary>
public sealed record ToolCallCount(string Name, int Calls);

public sealed record ArtifactInfo(string Id, string SessionId, string Name, long SizeBytes, DateTimeOffset At);

public interface ISessionStore
{
    Task<SessionInfo> CreateSessionAsync(string workspacePath, string title, CancellationToken ct);
    Task<SessionInfo?> GetSessionAsync(string sessionId, CancellationToken ct);
    Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string? workspacePath, CancellationToken ct);

    /// <summary>Appends one message and returns its sequence number (monotonic per session, starting at 1).</summary>
    /// <param name="modelKey">The model that produced an assistant message, when it carries token usage; null otherwise.</param>
    /// <param name="injectedTokens">The request-time tail's estimated tokens carried in that message's measured prompt; 0 otherwise.</param>
    Task<long> AppendAsync(
        string sessionId,
        ChatMessage message,
        TokenUsage? usage,
        CancellationToken ct,
        string? modelKey = null,
        int injectedTokens = 0);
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
            if (all[i].Message.Role == MessageRole.User
                && all[i].Message.Kind is not (MessageKind.Shell or MessageKind.LocationSwitched))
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
            if (message.Message.Role == MessageRole.User
                && message.Message.Kind is not (MessageKind.Shell or MessageKind.LocationSwitched))
            {
                inside++;
            }
        }

        return page with { TurnsBefore = above - inside };
    }

    /// <summary>Appends a running compaction row and returns its sequence number (shares the message sequence stream).</summary>
    Task<long> AppendCompactionAsync(string sessionId, CompactionRecord record, CancellationToken ct);

    /// <summary>Updates the summary, status and usage of the compaction row at <see cref="CompactionRecord.Seq"/>.</summary>
    Task UpdateCompactionAsync(CompactionRecord record, CancellationToken ct);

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
    /// Top-level tool calls this session made, by name: the <c>tool_call</c> blocks of its assistant messages, which is what the
    /// transcript stores. A call a script makes inside <c>run_code</c> is not a message of its own, so it counts as the script
    /// that made it. A store that cannot answer reports nothing rather than guessing.
    /// </summary>
    Task<IReadOnlyList<ToolCallCount>> ToolCallsAsync(string sessionId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ToolCallCount>>([]);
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
    /// checkpoints of <paramref name="fromTurn"/> and later. False when the session does not exist.
    /// </summary>
    Task<bool> DeleteFromAsync(string sessionId, long fromSeq, int fromTurn, CancellationToken ct);
}

/// <summary>
/// What the next process needs to continue a spawned sub-agent: its id (<c>"worker-1"</c>, the word the model resumes it by),
/// the kind it ran as, the model it started with, and when its last run ended. The session row already tells Core where and
/// whose child it is; this is the half that lived only in the scheduler's memory (forge-core "子 Agent 复用").
/// </summary>
public sealed record SubAgentState(string SessionId, string AgentId, string Kind, ModelSettings Model, DateTimeOffset? FinishedAt)
{
    /// <summary>False for a child a <c>reuse: false</c> spawn created (an automation's): it is never continued.</summary>
    public bool Reusable { get; init; } = true;
}

/// <summary>One restorable child: its state, where it ran, and how deep under the root it sits (a direct child is 1).</summary>
public sealed record RestorableSubAgent(SubAgentState State, string WorkingDirectory, int Depth, string OwningSession);

/// <summary>
/// Where spawned sub-agents outlive the process that ran them. A store that does not implement it cannot restore them, which
/// is what a test store or a script host looks like.
/// </summary>
public interface ISubAgentStateStore
{
    /// <summary>Inserts or replaces one child's state; called when the child is spawned and after every run ends.</summary>
    Task SaveSubAgentStateAsync(SubAgentState state, CancellationToken ct = default);

    /// <summary>Every spawned child below <paramref name="rootSessionId"/>, the descendants of its children included.</summary>
    Task<IReadOnlyList<RestorableSubAgent>> LoadSubAgentStatesAsync(string rootSessionId, CancellationToken ct = default);

    /// <summary>
    /// The one spawned child below <paramref name="rootSessionId"/> whose agent id or child session id is
    /// <paramref name="id"/>, matched without regard to case (a model types the id), or null when the tree holds none. The
    /// single-row read behind an explicit <c>resumeId</c>: it needs the child it names, not the whole tree's rows.
    /// </summary>
    Task<RestorableSubAgent?> FindSubAgentStateAsync(
        string rootSessionId,
        string id,
        CancellationToken ct = default);
}

/// <summary>
/// One root session's ACP agent session state (<c>provider_sessions</c>): which provider served it,
/// the agent's own session id, the directory and branch it was started in, and the agent's id and version. A continuation is
/// valid only while all of them still match.
/// </summary>
public sealed record ProviderSession(
    string SessionId,
    string ProviderId,
    string AgentSessionId,
    string Cwd,
    string? Branch,
    string? AgentId,
    string? AgentVersion,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Where an ACP provider remembers the agent session a root session is continuing. The table, its migration and its
/// per-session cleanup belong to <c>Forge.Core</c>; <c>Forge.Acp</c> only reads and writes one row.
/// </summary>
public interface IProviderSessionStore
{
    /// <summary>The stored state of one Forge session, or null when it has none.</summary>
    Task<ProviderSession?> GetAsync(string sessionId, CancellationToken ct = default);

    /// <summary>Inserts or replaces the session's state.</summary>
    Task SaveAsync(ProviderSession session, CancellationToken ct = default);

    /// <summary>Drops the session's state (a continuation that can no longer be used is invalidated by deleting it).</summary>
    Task DeleteAsync(string sessionId, CancellationToken ct = default);
}

public interface IArtifactStore
{
    Task<ArtifactInfo> PutAsync(string sessionId, string name, ReadOnlyMemory<byte> content, CancellationToken ct);
    Task<ArtifactInfo?> GetInfoAsync(string artifactId, CancellationToken ct);
    /// <summary>Reads a byte range; length null = to the end.</summary>
    Task<ReadOnlyMemory<byte>> ReadAsync(string artifactId, long offset, int? length, CancellationToken ct);

    /// <summary>
    /// Deletes every artifact of one session: its metadata rows and its content files, nothing of any other session.
    /// Idempotent (a session without artifacts deletes nothing and returns 0). Both parts are attempted even when one
    /// fails; a failure of either is thrown afterwards, so the caller can report it and the call can be repeated.
    /// Returns how many metadata rows were deleted.
    /// </summary>
    Task<int> DeleteSessionAsync(string sessionId, CancellationToken ct) =>
        throw new NotSupportedException(nameof(DeleteSessionAsync));
}
