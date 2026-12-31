namespace Forge.Workspace;

public enum ReviewCommentStatus { Draft, Sent }

/// <summary>Who wrote a review comment; stored as text in <c>review_comments.author</c>.</summary>
public enum ReviewAuthor
{
    /// <summary>The user, writing in the review panel or the changed-file view.</summary>
    User = 0,

    /// <summary>The reviewer, recording a finding of its review.</summary>
    Reviewer = 1,
}

/// <summary>
/// How much a review comment matters, shown as its weight in the review panel. The numeric values are the stored values of
/// <c>review_comments.severity</c> and are fixed: renumbering would silently change what an already stored row means, and a
/// value is only ever appended at the end. The step-review approval settlement counts every open reviewer finding (draft or sent,
/// any severity); severity is presentation, not the gate.
/// </summary>
public enum ReviewSeverity
{
    /// <summary>An observation; nothing has to change for the step to complete.</summary>
    Note = 0,

    /// <summary>Worth fixing, but lighter than a major finding.</summary>
    Minor = 1,

    /// <summary>A real defect worth fixing before the work ships.</summary>
    Major = 2,

    /// <summary>The heaviest weight; handled with the same open-finding gate as every other severity.</summary>
    Blocking = 3,
}

/// <summary>
/// What the review panel and the review flow need to know beyond resolved/not. The numeric values are the stored values of
/// <c>review_comments.state</c> and are fixed like <see cref="ReviewSeverity"/>'s. Only <see cref="Disputed"/> and
/// <see cref="Awaiting"/> wait for the user; <see cref="Dismissed"/> is the user's own decision and is never produced by the
/// agent.
/// </summary>
public enum ReviewCommentState
{
    /// <summary>No extra state: open while unresolved, plain history once resolved.</summary>
    None = 0,

    /// <summary>The agent pushed back; it waits for the user to decide whether the push back stands.</summary>
    Disputed = 1,

    /// <summary>The agent asked a question; it waits for the user's answer.</summary>
    Awaiting = 2,

    /// <summary>The user rejected the comment; it stays unresolved on purpose and takes no further answer.</summary>
    Dismissed = 3,
}

/// <summary>
/// What a comment hangs on. The numeric values are the stored values of <c>review_comments.kind</c> and are fixed like
/// <see cref="ReviewSeverity"/>'s. A <see cref="Review"/> comment is about the review as a whole and not about a line: it
/// has no anchor, so it is stored with an empty <c>file_path</c> and lines 0, and the panel shows it without a position.
/// </summary>
public enum ReviewCommentKind
{
    /// <summary>A line or block range of one file, anchored by a <see cref="DiffAnchor"/> when one was known.</summary>
    Line = 0,

    /// <summary>The review itself, on no file and no line; it takes part in the gate exactly like a line comment.</summary>
    Review = 1,
}

/// <summary>
/// The side of the diff a comment is about. The numeric values are the stored values of <c>review_comments.side</c> and are
/// fixed like <see cref="ReviewSeverity"/>'s. A <see cref="Base"/> comment is about the code as it was before the change and
/// is meaningless without the commit it was written against, so <c>base_commit</c> is required for it.
/// </summary>
public enum ReviewCommentSide
{
    /// <summary>The new side: the working tree, the lines the change adds or keeps.</summary>
    Worktree = 0,

    /// <summary>The old side: the base commit, the lines the change removes or rewrites.</summary>
    Base = 1,
}

/// <summary>Provenance of a reviewer finding: the plan step, the worker session and the newest reviewed commit sha.</summary>
public sealed record ReviewFindingOrigin(string TodoId, string ReviewedSha, string SessionId);

/// <summary>
/// A review comment of a workspace: a line or block range of one file on one side of the diff, tied to the base commit it
/// was written against and, when known, a <see cref="DiffAnchor"/> that survives later diffs — or, when <see cref="Kind"/> is
/// <see cref="ReviewCommentKind.Review"/>, a remark about the review as a whole with no file, no lines and no anchor. The
/// user writes some (<see cref="Author"/> is <see cref="ReviewAuthor.User"/>), a reviewer records its findings as the very
/// same shape (<see cref="ReviewAuthor.Reviewer"/>), so the panel, the tools and the gate only ever read one kind of object.
/// </summary>
public sealed record ReviewComment(
    long Id,
    string WorkspacePath,
    string SessionId,
    string FilePath,
    int NewLineStart,
    int NewLineEnd,
    string Body,
    ReviewCommentStatus Status,
    bool IsResolved,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? SentAt,
    string? BaseCommit,
    DiffAnchor? Anchor,
    string? ReplyVerdict = null,
    string? ReplyText = null,
    ReviewAuthor Author = ReviewAuthor.User,
    ReviewSeverity Severity = ReviewSeverity.Note,
    string? StepId = null,
    ReviewCommentState State = ReviewCommentState.None,
    string? ResolvedBy = null,
    ReviewCommentKind Kind = ReviewCommentKind.Line,
    ReviewCommentSide Side = ReviewCommentSide.Worktree,
    DateTimeOffset? ArchivedAt = null,
    ReviewRegionAnchor? Region = null)
{
    /// <summary>
    /// Where a reviewer finding came from (step + session + reviewed sha), so a stale finding can be excluded once its code
    /// changed and its reviewed sha was superseded. Null for user-written comments.
    /// </summary>
    public ReviewFindingOrigin? Origin { get; init; }

    /// <summary>
    /// Server-derived: true when this finding's anchor is outdated in the worktree and its reviewed sha was superseded by a
    /// newer step commit. Never persisted on the row; set on the snapshot handed to a panel.
    /// </summary>
    public bool Stale { get; init; }

    /// <summary>
    /// Open means still to be dealt with: not resolved and not dismissed (a dismissed comment was rejected by the user and
    /// stays unresolved on purpose). This is the one definition — tools, queries and the gate read this property instead of
    /// deriving it again.
    /// </summary>
    public bool IsOpen => !IsResolved && State != ReviewCommentState.Dismissed;

    /// <summary>
    /// Still an unsent draft waiting to be sent or dismissed: never handed to the agent AND still open. An unsent comment
    /// the agent already resolved (or the user dismissed) is closed history, not a draft row, even though the stored status
    /// still records that it was never sent.
    /// </summary>
    public bool IsDraft => Status == ReviewCommentStatus.Draft && IsOpen;

    /// <summary>
    /// The user filed this comment away: it left the panel's open and resolved sections but is still a row, so the history
    /// of a review round stays readable. Archiving writes nothing else, and <see cref="ReviewQuery"/> skips an archived
    /// comment until a caller asks for it.
    /// </summary>
    public bool IsArchived => ArchivedAt is not null;

    /// <summary>True when this comment is about the review and not about a line: no file, no lines, no anchor.</summary>
    public bool IsReviewLevel => Kind == ReviewCommentKind.Review;

    /// <summary>
    /// True when this comment is about a part of a file that has no lines: a rectangle of an image, a block of a table, a cell of
    /// a notebook. It is stored with the file and no line numbers (its lines are 0), and its position is its <see cref="Region"/> —
    /// there is nothing to re-anchor, so changed bytes make it outdated instead.
    /// </summary>
    public bool IsRegion => Region is not null;

    /// <summary>
    /// Open, sent, and major or blocking: the weight the review tools summarize as a blocking comment. The step-review approval
    /// gate counts every open reviewer finding (draft or sent, any severity) through the store; this flag only describes the
    /// heavier, already-delivered comments.
    /// </summary>
    public bool IsBlocking =>
        IsOpen && Status == ReviewCommentStatus.Sent && Severity is ReviewSeverity.Major or ReviewSeverity.Blocking;
}

public sealed record NewReviewComment
{
    public required string WorkspacePath { get; init; }

    public required string SessionId { get; init; }

    /// <summary>The file the comment is on; a <see cref="ReviewCommentKind.Review"/> comment passes an empty one, since it is about no file.</summary>
    public required string FilePath { get; init; }

    public required int NewLineStart { get; init; }

    /// <summary>Last line of the commented block; defaults to <see cref="NewLineStart"/>.</summary>
    public int? NewLineEnd { get; init; }

    /// <summary>
    /// A part of a file that has no lines: an image's rectangle, a table's block, a notebook's cell. A region comment names the
    /// file and no line numbers, and cannot also carry a <see cref="Anchor"/> - a diff anchor is a position among lines.
    /// </summary>
    public ReviewRegionAnchor? Region { get; init; }

    public required string Body { get; init; }

    public string? BaseCommit { get; init; }

    public DiffAnchor? Anchor { get; init; }

    /// <summary>Who wrote the comment; a comment written in the panel is the user's.</summary>
    public ReviewAuthor Author { get; init; }

    /// <summary>How much the comment matters; <see cref="ReviewSeverity.Note"/> unless the writer says otherwise.</summary>
    public ReviewSeverity Severity { get; init; }

    /// <summary>The checklist step the comment belongs to, when the writer knows one.</summary>
    public string? StepId { get; init; }

    /// <summary>
    /// Whether the comment is about a line range or about the review as a whole. A review-level comment may pass an empty
    /// <see cref="FilePath"/> and lines 0 and must carry no <see cref="Anchor"/> — an anchor is a position and it has none;
    /// it is stored with an empty path and lines 0 whatever the caller passed, so a review-level row never lands in a file
    /// group of the panel.
    /// </summary>
    public ReviewCommentKind Kind { get; init; }

    /// <summary>
    /// The side of the diff the comment is about; <see cref="ReviewCommentSide.Base"/> requires a <see cref="BaseCommit"/>,
    /// because the old side only exists relative to the commit that was reviewed.
    /// </summary>
    public ReviewCommentSide Side { get; init; }

    /// <summary>Provenance stamped on a reviewer finding; null for user comments.</summary>
    public ReviewFindingOrigin? Origin { get; init; }
}

/// <summary>
/// One finding of a reviewer review, to be stored as a review comment of its own: the line shape of <see cref="NewReviewComment"/>
/// or, when its position could not be located in the worktree, a review-level comment (<see cref="Kind"/> is
/// <see cref="ReviewCommentKind.Review"/> with an empty path, lines 0 and no anchor). Always authored by the reviewer; it is
/// stored as sent when handed to the worker for a fix round and as a draft when auto-fix is off or the round budget is spent.
/// </summary>
public sealed record NewReviewFinding
{
    /// <summary>The file the finding points at; empty for a <see cref="ReviewCommentKind.Review"/> finding.</summary>
    public required string FilePath { get; init; }

    /// <summary>First line; 0 for a <see cref="ReviewCommentKind.Review"/> finding.</summary>
    public required int NewLineStart { get; init; }

    /// <summary>Last line of the finding; defaults to <see cref="NewLineStart"/>.</summary>
    public int? NewLineEnd { get; init; }

    public required string Body { get; init; }

    /// <summary>How much the finding matters; <see cref="ReviewSeverity.Note"/> unless the reviewer says otherwise.</summary>
    public ReviewSeverity Severity { get; init; }

    /// <summary>The step the finding belongs to; overrides the step named by the batch when set.</summary>
    public string? StepId { get; init; }

    public DiffAnchor? Anchor { get; init; }

    public string? BaseCommit { get; init; }

    /// <summary>
    /// Whether the finding points at a line range or at the review as a whole. A review-level finding must carry no anchor and
    /// is stored with an empty path and lines 0, the same shape a user's overall comment has.
    /// </summary>
    public ReviewCommentKind Kind { get; init; }

    /// <summary>Provenance stamped by the review that produced this finding.</summary>
    public ReviewFindingOrigin? Origin { get; init; }
}

/// <summary>
/// One open reviewer finding bound to a step, as the review approval settlement reads it (draft or sent, any severity).
/// <see cref="FilePath"/> is empty for a review-level comment, which is about no file; its lines are 0.
/// </summary>
public sealed record BlockingReviewFinding(long Id, string FilePath, int StartLine, int EndLine, ReviewSeverity Severity);

/// <summary>
/// How many open reviewer findings one file still has, as the "done with this file" refusal names it. <see cref="FilePath"/> is
/// empty for the review-level comments that belong to no file; that group is what a refusal names when the review itself is
/// still holding the step.
/// </summary>
public sealed record FileBlockingCount(string FilePath, int Count);

/// <summary>
/// Raised once after a write to the review comments or marks committed. <see cref="WorkspacePath"/> and
/// <see cref="SessionId"/> name the scope that changed, so a panel, an overlay or a plan row re-reads exactly that scope
/// instead of polling.
/// </summary>
public sealed class ReviewChangedEventArgs(string workspacePath, string sessionId) : EventArgs
{
    /// <summary>The workspace the changed comments or marks belong to.</summary>
    public string WorkspacePath { get; } = workspacePath;

    /// <summary>The session they belong to; the root session and its agent sessions each see only their own.</summary>
    public string SessionId { get; } = sessionId;
}

public sealed record ReviewQuery
{
    public string? WorkspacePath { get; init; }

    public string? SessionId { get; init; }

    public string? FilePath { get; init; }

    public ReviewCommentStatus? Status { get; init; }

    public bool? IsResolved { get; init; }

    /// <summary>
    /// Whether archived comments are part of the answer. False by default: an archived comment left the panel, and a caller
    /// that wants the history of a round asks for it by name.
    /// </summary>
    public bool IncludeArchived { get; init; }

    public int Limit { get; init; } = 500;

    public int Offset { get; init; }
}
