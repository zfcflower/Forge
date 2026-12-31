namespace Forge.Core.Tools;

/// <summary>
/// How serious one reviewer finding is, shown as its weight in the review panel. The numbers are the stored form of the
/// <c>severity</c> column in <c>reviews.db</c> (the same object the review panel shows, with <c>author=reviewer</c>); the
/// step approval settlement counts every open reviewer finding regardless of severity. Never renumber, only append.
/// </summary>
public enum ReviewFindingSeverity
{
    /// <summary>A remark, nothing to fix.</summary>
    Note = 0,

    /// <summary>A small improvement or an uncertainty worth knowing.</summary>
    Minor = 1,

    /// <summary>A real defect worth fixing before the work ships.</summary>
    Major = 2,

    /// <summary>The heaviest weight; the same open-finding gate applies as to every other severity.</summary>
    Blocking = 3,
}

/// <summary>
/// One finding a reviewer reported in its report block: where it applies (<see cref="Path"/> and the
/// <see cref="StartLine"/>/<see cref="EndLine"/> range, either of which can be absent when the finding is not about a line)
/// and what is wrong (<see cref="Body"/>). A finding without a path, without a line, or whose path/line does not exist in the
/// worktree is still a finding: it is recorded as a review-level comment rather than dropped.
/// </summary>
public sealed record ReviewFinding(
    string? Path,
    int? StartLine,
    int? EndLine,
    ReviewFindingSeverity Severity,
    string Body);

/// <summary>One step of a review's suggested reading order: a changed file and the one line saying why a reader should start there.</summary>
public sealed record ReviewReadingStep(string Path, string Why);

/// <summary>
/// What a reviewer's report block holds beside its findings: the one-paragraph <see cref="Summary"/> of what the change does and
/// the order that makes it readable (<see cref="ReadingOrder"/>). Both are guidance for a person reopening the review, not
/// evidence, so nothing gates on them and a reviewer that leaves them out loses only the guidance.
/// </summary>
public sealed record ReviewGuide(string? Summary, IReadOnlyList<ReviewReadingStep> ReadingOrder)
{
    /// <summary>No summary and no reading order: what a reviewer that reports findings only leaves behind.</summary>
    public static ReviewGuide Empty { get; } = new(null, []);

    /// <summary>Whether this carries anything worth storing or showing.</summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(Summary) && ReadingOrder.Count == 0;
}

/// <summary>
/// One reviewer's machine-read report block: the verdict it reached, the findings it reported and the guide it wrote.
/// Produced from the reviewer's text by <see cref="ReviewReportParser.TryParse"/>.
/// </summary>
public sealed record ReviewReport(
    ReviewVerdict Verdict,
    IReadOnlyList<ReviewFinding> Findings,
    ReviewGuide Guide)
{
    /// <summary>A block with no readable verdict, no findings and no guidance: what an invalid or absent report reads back as.</summary>
    public static ReviewReport Empty { get; } = new(ReviewVerdict.Unstructured, [], ReviewGuide.Empty);
}

/// <summary>
/// One unresolved review finding that holds a step back, as the gate reads it: <see cref="Id"/> is the review comment id in
/// <c>review_comments</c>, and <see cref="Path"/> with the <see cref="StartLine"/>/<see cref="EndLine"/> range says where it
/// points, null when it points nowhere (a review-level finding has no file and no line). <see cref="AwaitsUser"/> is true when
/// only the user can close it: a disputed comment waiting for adjudication or one awaiting an answer.
/// </summary>
public sealed record BlockingReviewFinding(long Id, string? Path, int? StartLine, int? EndLine, bool AwaitsUser = false);

/// <summary>
/// The review pipeline's database read: the reviewer findings a step still has open, which keep an approving report from
/// being recorded (<c>AgentHostOptions.ReviewFindings</c>). Core has no database, so the app answers this over
/// <c>reviews.db</c>. Null means the condition does not exist, which is what a host without the store (a script, a test)
/// gets.
/// <para>The implementation may throw; callers treat a failure as "not settled" and say what broke rather than recording an
/// approval over findings nobody could read. Cancellation is the one exception it passes on.</para>
/// </summary>
public interface IReviewFindings
{
    /// <summary>
    /// The step's open reviewer findings (draft or sent, any severity), worst first. An empty list lets the step's approval
    /// settle; user-written comments never count.
    /// </summary>
    /// <param name="sessionId">The session whose checklist holds the step.</param>
    /// <param name="stepId">The checklist step the reviewer reported against.</param>
    /// <param name="ct">Cancels the read.</param>
    Task<IReadOnlyList<BlockingReviewFinding>> OpenBlockingAsync(string sessionId, string stepId, CancellationToken ct);
}

/// <summary>
/// One reviewer finding to store, shaped for the store rather than for the parser: what the review panel shows as a comment
/// written by the reviewer (<c>author=reviewer</c>) and what <see cref="IReviewFindings"/> reads back for the gate. The app
/// writer decides whether the finding has a valid location in the worktree (a line finding with an anchor) or becomes a
/// review-level comment (no path, no line). A step-bound finding can gate its step; a branch-level finding is stored as a
/// note for the panel and gates no step.
/// </summary>
public sealed record NewReviewFinding(
    string? Path,
    int? StartLine,
    int? EndLine,
    ReviewFindingSeverity Severity,
    string Body);

/// <summary>
/// One finding as the store kept it: the review comment id the caller answers with <c>review_comment_resolve</c>, and the
/// location and severity actually stored (a finding whose worktree location could not be confirmed comes back without a
/// path/line as a review-level comment).
/// </summary>
public sealed record RecordedReviewFinding(
    long Id,
    string? Path,
    int? StartLine,
    int? EndLine,
    ReviewFindingSeverity Severity,
    string Body);

/// <summary>
/// Where the review pipeline writes the reviewer's structured findings, so a finding exists as an ordinary review comment
/// of the session before the verdict that reports it is recorded (<c>AgentHostOptions.ReviewFindingWriter</c>). Null means
/// findings are not stored: the verdict is still recorded and the report says the findings were not.
/// <para>The implementation may throw: filing is all-or-nothing on every path, and a failure cancels the review before any
/// verdict, fix round or guide for it is recorded, so a request for changes never outlives the findings it names.</para>
/// </summary>
public interface IReviewFindingWriter
{
    /// <summary>
    /// Stores one review's findings under the step it was asked about (or without a step for a scope review) in
    /// <paramref name="workedDirectory"/>; an empty list stores nothing. Returns the stored findings in input order. The
    /// review pipeline files them as drafts (<paramref name="sent"/> false) and marks them sent with <see cref="MarkSentAsync"/>
    /// only after the report that hands them to the worker was accepted for delivery.
    /// </summary>
    /// <param name="sessionId">The session whose review reported them.</param>
    /// <param name="stepId">The checklist step the review covered, or null for a scope review.</param>
    /// <param name="workedDirectory">The worktree the review read, which is the workspace the findings belong to.</param>
    /// <param name="findings">The findings, in the order the reviewer wrote them.</param>
    /// <param name="reviewedSha">The newest commit sha of the reviewed step, or the reviewed scope's end commit for a scope review, for provenance and for anchoring against that commit; null/empty when unknown.</param>
    /// <param name="sent">Whether the caller already hands the findings to the worker; the review pipeline passes false.</param>
    /// <param name="ct">Cancels the write.</param>
    Task<IReadOnlyList<RecordedReviewFinding>> RecordAsync(
        string sessionId,
        string? stepId,
        string workedDirectory,
        IReadOnlyList<NewReviewFinding> findings,
        string? reviewedSha,
        bool sent,
        CancellationToken ct);

    /// <summary>Marks the stored finding drafts sent once the report that hands them to the worker was accepted for delivery.</summary>
    /// <param name="commentIds">The review-comment ids the report's fix package names.</param>
    /// <param name="ct">Cancels the write.</param>
    Task MarkSentAsync(IReadOnlyList<long> commentIds, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Where the review pipeline stores the reviewer's guide (its summary and suggested reading order) for a step, so the next
/// person who opens the review sees what the change does and where to start instead of a bare list of findings. Null means
/// no guide is kept - the review itself is unaffected.
/// <para>The implementation may throw: a failure is reported back into the tool result and never fails the review.</para>
/// </summary>
public interface IReviewGuideWriter
{
    /// <summary>
    /// Stores one accepted review's guide under the step it covers, replacing an earlier one for the same target; an empty
    /// guide replaces it with an empty guide rather than leaving the old one in place.
    /// </summary>
    /// <param name="sessionId">The session whose review wrote it.</param>
    /// <param name="stepId">The checklist step the review covered, or null for a review of the branch.</param>
    /// <param name="workedDirectory">The worktree the review read, which is the workspace the guide belongs to.</param>
    /// <param name="guide">What the reviewer said; an <see cref="ReviewGuide.IsEmpty"/> guide clears the target's earlier guide.</param>
    /// <param name="headCommit">The HEAD commit the review inspected, when known.</param>
    /// <param name="ct">Cancels the write.</param>
    Task RecordAsync(string sessionId, string? stepId, string workedDirectory, ReviewGuide guide, string? headCommit, CancellationToken ct);
}
