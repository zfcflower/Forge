namespace Forge.Abstractions;

/// <summary>
/// Lifecycle of a stored session. <see cref="Deleted"/> is a soft delete: the row and its messages stay and only a purge
/// removes them; the workspace directory is never moved to the system trash by the status itself (removal flows own
/// directory cleanup explicitly).
/// </summary>
public enum SessionStatus { Active, Archived, Deleted }

/// <summary>The source tags of <see cref="SessionUsageRecord"/> rows that are not turns or compaction rows.</summary>
public static class SessionUsageSource
{
    /// <summary>The hidden model call that names a session.</summary>
    public const string Title = "title";
}

/// <summary>
/// One model request's usage recorded against a session outside the message and compaction rows (for example a background
/// title request); <see cref="Source"/> names the kind of request.
/// </summary>
public sealed record SessionUsageRecord(
    string SessionId,
    string Source,
    TokenUsage Usage,
    string? ProviderId = null,
    string? Model = null,
    DateTimeOffset At = default);

/// <summary>Extra per-request session usage (title calls and future auxiliary requests), keyed by session id.</summary>
public interface ISessionUsageStore
{
    Task RecordAsync(SessionUsageRecord record, CancellationToken ct);

    /// <summary>Every recorded usage row of the session, oldest first.</summary>
    Task<IReadOnlyList<SessionUsageRecord>> ListAsync(string sessionId, CancellationToken ct);
}

/// <summary>
/// Shared binding, lineage, model, and automation metadata carried on both <see cref="SessionCreate"/> and
/// <see cref="SessionInfo"/>.
/// </summary>
public abstract record SessionMetadata
{
    public string? ProjectId { get; init; }

    public string? WorktreePath { get; init; }

    public string? Branch { get; init; }

    /// <summary>
    /// Working directory chosen for the session (<c>/cd</c>); null means the session's workspace path. The row keeps its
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

    /// <summary>Branch this session's worktree was forked from (parallel fork); null for a session that is not a fork.</summary>
    public string? ForkOfBranch { get; init; }

    /// <summary>Commit the fork branch started from; set together with <see cref="ForkOfBranch"/>.</summary>
    public string? ForkBaseSha { get; init; }

    /// <summary>Root of the handover / fork lineage; a store returns the session's own id when none is recorded.</summary>
    public string? LineageRootId { get; init; }

    /// <summary>How the session's context began.</summary>
    public SessionOrigin Origin { get; init; } = SessionOrigin.Cold;

    /// <summary>Automation that created this session; null for a session the user created.</summary>
    public string? AutomationId { get; init; }

    /// <summary>Run that created this session; set together with <see cref="AutomationId"/>.</summary>
    public string? AutomationRunId { get; init; }

    /// <summary>The conversation this session was forked from; null for an original session. Child agents keep <see cref="ParentSessionId"/>.</summary>
    public string? ForkSessionId { get; init; }

    /// <summary>The source boundary sequence of the fork (before this seq; <see cref="long.MaxValue"/> for a full-history fork).</summary>
    public long? ForkBoundarySeq { get; init; }
}

/// <summary>
/// The agent's working directory (a worktree, the repository root, or a general-area scratch folder); model-spawned
/// sub-agent sessions carry <see cref="SessionMetadata.ParentSessionId"/>.
/// </summary>
public sealed record SessionInfo(string Id, string WorkspacePath, string Title, DateTimeOffset CreatedAt) : SessionMetadata
{
    public SessionStatus Status { get; init; } = SessionStatus.Active;

    /// <summary>
    /// The internal id of a spawned sub-agent child - its kind plus that kind's number (<c>"Worker-1"</c>) - which is what
    /// every surface calls it. Read from the sub-agent state store, never a column of the session row; null for a main
    /// session and for a child no state row names.
    /// </summary>
    public string? AgentId { get; init; }

    public DateTimeOffset LastActiveAt { get; init; }

    /// <summary>When the session was soft-deleted; null unless <see cref="Status"/> is <see cref="SessionStatus.Deleted"/>.</summary>
    public DateTimeOffset? DeletedAt { get; init; }

    /// <summary>Hash of the last composed stable prefix (system prompt + tool definitions); null until first computed.</summary>
    public string? PrefixFingerprint { get; init; }

    /// <summary>
    /// Who named <see cref="Title"/>: null while it is replaceable (the creation default or a legacy placeholder carried
    /// over before generated titles), <c>agent</c> for a title generated for the session, <c>user</c> for a name a person
    /// typed. Only a null source may still be replaced (see <see cref="ISessionCatalog.TryTitleAsync"/>).
    /// </summary>
    public string? TitleSource { get; init; }

    /// <summary>Persisted unread mark: set when a turn succeeds while no view of the session is on screen; cleared when seen.</summary>
    public bool Unread { get; init; }

    /// <summary>When the session was archived; null unless <see cref="Status"/> is <see cref="SessionStatus.Archived"/>.</summary>
    public DateTimeOffset? ArchivedAt { get; init; }
}

public sealed record SessionCreate(string WorkspacePath, string Title) : SessionMetadata;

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
    /// Writes <paramref name="title"/> only while the session's title source is still null (creation default or legacy
    /// placeholder), and records <paramref name="source"/> as who wrote it. A generated title already written and a title
    /// a person renamed (<see cref="RenameAsync"/>) are never replaced. One conditional statement, so two writers cannot
    /// both think they were first. False = nothing was written.
    /// </summary>
    Task<bool> TryTitleAsync(string sessionId, string title, string source, CancellationToken ct);

    /// <summary>
    /// Replaces a title with <paramref name="title"/> only while the session still carries
    /// <paramref name="expectedTitle"/> from <paramref name="expectedSource"/>, so an explicit regeneration can replace a
    /// generated or hand-typed name while a rename that lands meanwhile still wins. The new title is stamped
    /// <see cref="SessionTitleSource.Agent"/>. False = nothing was written.
    /// </summary>
    Task<bool> TryRegenerateTitleAsync(
        string sessionId,
        string title,
        string expectedTitle,
        string? expectedSource,
        CancellationToken ct) => Task.FromResult(false);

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

    /// <summary>Records the stable-prefix hash; writes only when it differs from the stored value. Returns true when written.</summary>
    Task<bool> SetPrefixFingerprintAsync(string sessionId, string fingerprint, CancellationToken ct) =>
        Task.FromResult(false);

    /// <summary>Persists the session's unread flag (#4); a default implementation for test stores keeps their previous behavior.</summary>
    Task<bool> SetUnreadAsync(string sessionId, bool unread, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// Marks the session read by one client (desktop or a paired device): clears the global unread flag and records the
    /// device's last-read instant (#25). Returns false when the session does not exist.
    /// </summary>
    Task<bool> MarkReadAsync(string sessionId, string deviceId, DateTimeOffset at, CancellationToken ct) => Task.FromResult(false);

    /// <summary>Last read instant of every device that read the session, newest first; empty on stores without the table.</summary>
    Task<IReadOnlyList<SessionReadMark>> ListReadsAsync(string sessionId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SessionReadMark>>([]);
}

/// <summary>
/// Session lifecycle, retention, branch bookkeeping, and storage-notice operations implemented by durable session stores.
/// </summary>
public interface ISessionLifecycleStore
{
    /// <summary>
    /// <see cref="SessionStatus.Archived"/> or <see cref="SessionStatus.Deleted"/> back into Active (the restore flow),
    /// clearing <c>deleted_at</c>; a Deleted session's Deleted descendants become Archived (readable, not resumed). A
    /// session that is already Active is left as it is. Returns false when the session does not exist.
    /// </summary>
    Task<bool> ActivateAsync(string sessionId, CancellationToken ct);

    /// <summary>Sets Deleted + <c>deleted_at</c> on the sessions and all their descendants in one transaction; returns how many rows changed.</summary>
    Task<int> SoftDeleteAsync(IReadOnlyList<string> sessionIds, CancellationToken ct);

    /// <summary>
    /// Permanently deletes an Archived / Deleted session and its descendants: every <c>forge.db</c> row keyed by their
    /// session id (messages, search rows, summaries, todos, todo groups, plan summaries, turn checkpoints, the session
    /// rows), and <see cref="InvalidOperationException"/> when the session is still Active (archive it first). Returns the
    /// purged ids (self first), so the caller can clean files kept outside the database.
    /// </summary>
    Task<IReadOnlyList<string>> PurgeAsync(string sessionId, CancellationToken ct);

    /// <summary>Archived and Deleted sessions matching <paramref name="query"/> (its <see cref="SessionQuery.Status"/> is ignored); newest activity first.</summary>
    Task<IReadOnlyList<SessionInfo>> ListHistoryAsync(SessionQuery query, CancellationToken ct);

    /// <summary>
    /// Startup self-heal (section 7.6): every Active/Archived root session whose directory
    /// (<c>COALESCE(worktree_path, workspace_path)</c>) does not exist while its project root does becomes Deleted
    /// (descendants too). Sessions without a registered project, or whose project root is missing, are skipped.
    /// Writes one <see cref="StorageNoticeKinds.HealDeleted"/> notice when anything changed; returns the healed root ids.
    /// </summary>
    Task<IReadOnlyList<string>> HealMissingDirectoriesAsync(
        Func<string, bool> directoryExists,
        Func<string, bool> projectRootExists,
        CancellationToken ct);

    /// <summary>
    /// Branch rename bookkeeping (section 7.8), one transaction: <c>branch</c> of every session of
    /// <paramref name="projectId"/> whose worktree is <paramref name="worktreePath"/> (occupancy-key comparison), and
    /// <c>fork_of_branch</c> of every session of the project that pointed at <paramref name="oldBranch"/>. Returns rows changed.
    /// </summary>
    Task<int> RenameBranchAsync(string projectId, string worktreePath, string oldBranch, string newBranch, CancellationToken ct);

    /// <summary>Unacknowledged storage notices, oldest first.</summary>
    Task<IReadOnlyList<StorageNotice>> ReadNoticesAsync(CancellationToken ct);

    Task AcknowledgeNoticesAsync(IReadOnlyList<long> noticeIds, CancellationToken ct);
}
