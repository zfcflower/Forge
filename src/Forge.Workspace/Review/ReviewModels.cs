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
/// How much a review comment matters. The numeric values are the stored values of <c>review_comments.severity</c> and are
/// fixed: renumbering would silently change what an already stored row means, and a value is only ever appended at the end.
/// <see cref="Major"/> and <see cref="Blocking"/> are the two the step gate reads as blocking.
/// </summary>
public enum ReviewSeverity
{
    /// <summary>An observation; nothing has to change for the step to complete.</summary>
    Note = 0,

    /// <summary>Worth fixing, but not a reason to hold the step.</summary>
    Minor = 1,

    /// <summary>Wrong or missing in a way that must be fixed; blocks the step.</summary>
    Major = 2,

    /// <summary>Must be fixed before the step can complete at all; blocks the step.</summary>
    Blocking = 3,
}

/// <summary>
/// What the review panel and the step gate need to know beyond resolved/not. The numeric values are the stored values of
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
/// A review comment on one file of a workspace: a line or block range on the new side of the diff, tied to the base commit
/// it was written against and, when known, a <see cref="DiffAnchor"/> that survives later diffs. The user writes some
/// (<see cref="Author"/> is <see cref="ReviewAuthor.User"/>), a reviewer records its findings as the very same shape
/// (<see cref="ReviewAuthor.Reviewer"/>), so the panel, the tools and the gate only ever read one kind of object.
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
    string? ResolvedBy = null)
{
    /// <summary>
    /// Open means still to be dealt with: not resolved and not dismissed (a dismissed comment was rejected by the user and
    /// stays unresolved on purpose). This is the one definition — tools, queries and the gate read this property instead of
    /// deriving it again.
    /// </summary>
    public bool IsOpen => !IsResolved && State != ReviewCommentState.Dismissed;

    /// <summary>Blocking means an open comment whose severity is <see cref="ReviewSeverity.Major"/> or <see cref="ReviewSeverity.Blocking"/>: its step cannot complete.</summary>
    /// <summary>
    /// Open, sent, and heavy enough to hold a step back. The sent part is what keeps a draft from gating anything: a draft was
    /// never given to the agent (the review tools tell it to leave drafts alone), the user may still rewrite or delete it, and
    /// nothing on the agent's side could resolve it - so a draft that blocked would be a step locked by a row only the person
    /// who wrote it can unlock, which is not a review, it is a trap.
    /// </summary>
    public bool IsBlocking =>
        IsOpen && Status == ReviewCommentStatus.Sent && Severity is ReviewSeverity.Major or ReviewSeverity.Blocking;
}

public sealed record NewReviewComment
{
    public required string WorkspacePath { get; init; }

    public required string SessionId { get; init; }

    public required string FilePath { get; init; }

    public required int NewLineStart { get; init; }

    /// <summary>Last line of the commented block; defaults to <see cref="NewLineStart"/>.</summary>
    public int? NewLineEnd { get; init; }

    public required string Body { get; init; }

    public string? BaseCommit { get; init; }

    public DiffAnchor? Anchor { get; init; }

    /// <summary>Who wrote the comment; a comment written in the panel is the user's.</summary>
    public ReviewAuthor Author { get; init; }

    /// <summary>How much the comment matters; <see cref="ReviewSeverity.Note"/> unless the writer says otherwise.</summary>
    public ReviewSeverity Severity { get; init; }

    /// <summary>The checklist step the comment belongs to, when the writer knows one.</summary>
    public string? StepId { get; init; }
}

/// <summary>
/// One finding of a reviewer review, to be stored as a review comment of its own: the same line shape as
/// <see cref="NewReviewComment"/>, always authored by the reviewer and always sent (a reviewer has no drafts).
/// </summary>
public sealed record NewReviewFinding
{
    public required string FilePath { get; init; }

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
}

/// <summary>An open <see cref="ReviewSeverity.Major"/> or <see cref="ReviewSeverity.Blocking"/> review comment, as the step gate reads it.</summary>
public sealed record BlockingReviewFinding(long Id, string FilePath, int StartLine, int EndLine, ReviewSeverity Severity);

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

    public int Limit { get; init; } = 500;

    public int Offset { get; init; }
}
