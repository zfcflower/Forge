namespace Forge.Abstractions;

/// <summary>
/// How a turn's ledger row ended. A turn always has exactly one row: <see cref="Pending"/> is what the loop writes before the
/// turn runs, and the row leaves it exactly once, for the state the turn ended in. The row records what a turn came from and
/// what it produced - it makes no claim about the reply's shape, because the harness asks the model for none; the only thing
/// it says about the end is whether the turn finished on its own, because a reply the run was cut off in reads as a finished
/// one to a model that was not told.
/// </summary>
public enum TurnLedgerStatus
{
    Pending,

    /// <summary>The model answered without asking for another tool: the reply is its own ending.</summary>
    Settled,

    /// <summary>
    /// The model ended its turn waiting for user input or plan approval (an unresolved <c>ask_user</c> discussion,
    /// dismissed questions, a pending <c>PlanApproval</c> gate, or a plain-text question): kept in the open tail until a
    /// later turn settles normally.
    /// </summary>
    AwaitingInput,

    /// <summary>The user stopped the turn; the reply is what it had said so far.</summary>
    Cancelled,

    /// <summary>The turn ended on an error (a provider failure, a throw); the reply is what it had said so far.</summary>
    Failed,

    /// <summary>
    /// Read from old rows only: the turn used up a request budget turns no longer have. The reply is what it had said so far.
    /// </summary>
    Limit,

    /// <summary>The harness stopped a run that kept asking the same question; the reply carries the stop note.</summary>
    Stalled,
}

/// <summary>
/// A user message that took part in a turn without opening it: a report delivered while the session was idle, an interjection,
/// a steering line. <paramref name="Text"/> is a one-line preview, never the whole message - the whole is one
/// <c>read_session</c> call away at <paramref name="Seq"/>.
/// </summary>
public sealed record TurnMessage(long Seq, string Text);

/// <summary>
/// The evidence pin a ledger row carries, all of it written by the harness rather than the model: the paths the turn read,
/// the paths it changed, the spec ids it read or changed, the other user messages inside the turn, and the message range the
/// turn covers. The two file lists are kept
/// apart on purpose - "what I looked at" and "what I changed" answer different questions, and only the second one is what a
/// later turn has to re-check. The range is the one immutable pointer: sequence numbers are assigned once and never rewritten,
/// which is why no line numbers appear here.
/// </summary>
public sealed record TurnEvidence(
    IReadOnlyList<string> ReadFiles,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<string> Specs,
    IReadOnlyList<TurnMessage> Messages,
    long FromSeq,
    long ToSeq,
    int FailedCalls = 0)
{
    public static TurnEvidence Empty { get; } = new([], [], [], [], 0, 0);
}

/// <summary>One stored ledger row: the whole of what a single task turn is reduced to.</summary>
/// <param name="TaskText">The turn's opening user message, verbatim.</param>
/// <param name="ConclusionText">The model's reply as the entry renders it: the reply as the turn ended it, trimmed. Empty only when
/// the reply was. The messages themselves stay in the session store.</param>
public sealed record TurnLedgerEntry(
    string SessionId,
    long TurnSequence,
    TurnLedgerStatus Status,
    string TaskText,
    string ConclusionText,
    IReadOnlyList<string> ReadFiles,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<string> Specs,
    IReadOnlyList<TurnMessage> Messages,
    long FromSeq,
    long ToSeq,
    long AnswerSeq,
    string? ProviderId,
    string? Model,
    string? AgentKind,
    int AgentDepth,
    bool Folded,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int FailedCalls = 0,
    int? ContextPercent = null);

/// <summary>Opens a turn's row: everything the loop knows before the model has said anything.</summary>
/// <param name="TurnSequence">The number the caller already owns, or null to have the store allocate and reserve the
/// session's next one in the same insert.</param>
public sealed record TurnLedgerBegin(
    string SessionId,
    long? TurnSequence,
    string TaskText,
    string? ProviderId,
    string? Model,
    string? AgentKind,
    int AgentDepth,
    long FromSeq,
    DateTimeOffset StartedAt);

/// <summary>
/// Settles a turn's row: the reply, the conclusion the entry will render, the evidence the harness collected, and where the
/// reply landed in the session.
/// <paramref name="TurnSequence"/> is the number the row was opened under, or null when the open never landed and the store
/// should file the settled row under the session's next number itself.
/// </summary>
/// <param name="Opened">
/// What opened the turn, carried through so a settle that has to create the row itself (no begin landed under any number)
/// still files its task text and owner - the metadata only the begin ever knew.
/// </param>
public sealed record TurnLedgerCompletion(
    string SessionId,
    long? TurnSequence,
    TurnLedgerStatus Status,
    string ConclusionText,
    TurnEvidence Evidence,
    long AnswerSeq,
    DateTimeOffset EndedAt,
    TurnLedgerBegin? Opened = null,
    int? ContextPercent = null);

/// <summary>One hit of the ledger's full-text search: which turn, how well it matched, and the matching text.</summary>
public sealed record TurnLedgerHit(long TurnSequence, double Score, string Snippet)
{
    /// <summary>The first message seq of the turn's range, so a hit also names what <c>read_session</c>'s messages scope reads back.</summary>
    public long FromSeq { get; init; }

    /// <summary>The last message seq of the turn's range.</summary>
    public long ToSeq { get; init; }
}

/// <summary>
/// One turn's number and the seq range it covers - the three columns a reader needs to name the turns a history range falls
/// in, without reading a byte of their text.
/// </summary>
public sealed record TurnRange(long TurnSequence, long FromSeq, long ToSeq);

/// <summary>
/// One page of one session's rows, read backwards from the newest: the rows themselves oldest first, whether older turns
/// remain above the page, and how many turns the session holds in all (the window's footer, which a paged read cannot
/// otherwise state).
/// </summary>
public sealed record TurnLedgerPage(IReadOnlyList<TurnLedgerEntry> Rows, bool HasOlder, long Total);

/// <summary>
/// The per-turn state facts: one row per task turn, appended at the turn's start and settled at its end. Reads serve the
/// session timeline window and the model's own context timeline (see the managed-context projection).
/// </summary>
public interface ITurnLedgerStore
{
    /// <summary>
    /// Opens the turn's row and answers the number it was filed under: the caller's own, or - when it has none - the
    /// session's next number, allocated and reserved by the same insert, so two writers can never be handed the same one.
    /// A row already present for that turn is kept as it is: one turn keeps one row.
    /// </summary>
    Task<long> BeginAsync(TurnLedgerBegin begin, CancellationToken ct);

    /// <summary>
    /// Settles the row this turn opened. A completion whose <see cref="TurnLedgerCompletion.TurnSequence"/> is null files a
    /// fresh settled row under the session's next number instead - a settle must never fail on a row the begin lost.
    /// </summary>
    Task CompleteAsync(TurnLedgerCompletion completion, CancellationToken ct);

    /// <summary>
    /// Every row of one session, oldest turn first, in the form the managed view needs: a folded row comes back with its
    /// numbers (turn, seq range, status) but none of its text, because the fold block names a range and renders no content.
    /// The text of folded turns is one <see cref="ListRangeAsync"/> away.
    /// </summary>
    Task<IReadOnlyList<TurnLedgerEntry>> ListLiveAsync(string sessionId, CancellationToken ct);

    /// <summary>
    /// The rows of turns <paramref name="fromTurn"/> through <paramref name="toTurn"/> (open-ended when null), whole and oldest
    /// first, at most <paramref name="maxTurns"/> of them: what <c>read_session</c>'s turns scope reads back, folded turns included.
    /// </summary>
    Task<IReadOnlyList<TurnLedgerEntry>> ListRangeAsync(string sessionId, long fromTurn, long? toTurn, int maxTurns, CancellationToken ct);

    /// <summary>
    /// One page of a session's rows, for a window that opens on the newest turns and reads older ones as the reader scrolls:
    /// the rows with a turn below <paramref name="beforeTurnSequence"/> (<c>long.MaxValue</c> for the newest page), at most
    /// <paramref name="maxTurns"/> of them, oldest first, with whether older turns remain and the session's total.
    /// </summary>
    Task<TurnLedgerPage> ListPageAsync(string sessionId, long beforeTurnSequence, int maxTurns, CancellationToken ct);

    /// <summary>One turn's row, or null when the session has no such turn.</summary>
    Task<TurnLedgerEntry?> GetAsync(string sessionId, long turnSequence, CancellationToken ct);

    /// <summary>Full-text search over the normalized fields of one session's rows, best match first.</summary>
    Task<IReadOnlyList<TurnLedgerHit>> SearchAsync(string sessionId, string query, int limit, CancellationToken ct);

    /// <summary>
    /// The number and seq range of every row of one session whose range overlaps <paramref name="fromSeq"/>..
    /// <paramref name="toSeq"/> (the caller keeps <paramref name="toSeq"/> at or above <paramref name="fromSeq"/>), oldest
    /// turn first. Three columns a row and none of the text: what <c>read_session</c> needs to echo the turn numbers the
    /// messages it returns belong to.
    /// </summary>
    Task<IReadOnlyList<TurnRange>> ListRangesAsync(string sessionId, long fromSeq, long toSeq, CancellationToken ct);

    /// <summary>
    /// Absorbs every row up to and including <paramref name="throughTurn"/> into the session's folded block. Monotonic: a
    /// call that would fold less than what is already folded does nothing, so the fold range can only grow and a resumed
    /// session renders the same shape the live one had.
    /// </summary>
    Task MarkFoldedAsync(string sessionId, long throughTurn, CancellationToken ct);
}

/// <summary>The entry's one fixed word: what an empty task or reply renders as, so no request carries an empty message.</summary>
public static class TurnReportTemplate
{
    /// <summary>What an empty value reads as.</summary>
    public const string EmptyValue = "—";
}
