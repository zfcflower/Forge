namespace Forge.Core.Tools;

/// <summary>
/// What range of git history a review reads. A closed set: the package text and the <c>git_diff</c> reproducer can state
/// every case, and a request names exactly one of them.
/// </summary>
public abstract record ReviewScope
{
    private ReviewScope()
    {
    }

    /// <summary>The merge-base of <see cref="Base"/> (null = the repository's default branch) and HEAD, then the worktree and untracked files.</summary>
    public sealed record Branch(string? Base = null) : ReviewScope;

    /// <summary>HEAD (or the empty tree in an unborn repository) to the working tree, untracked files included.</summary>
    public sealed record Uncommitted : ReviewScope;

    /// <summary>One commit against its first parent (a root commit against the empty tree). No working tree.</summary>
    public sealed record Commit(string Revision) : ReviewScope;

    /// <summary>
    /// The commits after <see cref="From"/> up to <see cref="To"/>, compared from their merge-base to <see cref="To"/>;
    /// <see cref="To"/> need not be HEAD. No working tree.
    /// </summary>
    public sealed record CommitRange(string From, string To) : ReviewScope;

    /// <summary>A step's own commits (or the commits of the steps a scope review names), reviewed as one change set. No working tree.</summary>
    public sealed record CommitSet(IReadOnlyList<string> Revisions) : ReviewScope;

    /// <summary>
    /// The changes of a set of checklist steps named by id, resolved by the review runner against the session's plan: their
    /// commits (one <see cref="CommitSet"/>) or, for a step with no commit, its changed paths in the working tree. Read-only
    /// scope review: no step ledger, no completion gate.
    /// </summary>
    public sealed record StepSet(IReadOnlyList<string> StepIds) : ReviewScope;
}

/// <summary>
/// What a review change set compares: <see cref="Scope"/> says which range (the branch plus the working tree against a
/// base by default), narrowed to <see cref="Paths"/> when given.
/// </summary>
public sealed record ReviewChangeSetRequest
{
    /// <summary>The session's worktree; the change set is read there and nowhere else.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>
    /// The session asking for the review. Only read when <see cref="NarrowToSession"/> is set; for every other request it is
    /// only a label.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>The range to read. <see cref="ReviewScope.Branch"/> with no base is the branch against the repository's default branch.</summary>
    public ReviewScope Scope { get; init; } = new ReviewScope.Branch();

    /// <summary>
    /// True only for a commitless checklist step review: its change set is narrowed to the paths the session itself wrote,
    /// and a session that wrote nothing has nothing to review. Every other request reads exactly the range it named.
    /// </summary>
    public bool NarrowToSession { get; init; }

    /// <summary>Compare only these paths; empty means the whole change set.</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];
}

/// <summary>One file of a change set. <see cref="Status"/> is <c>added</c>, <c>modified</c>, <c>deleted</c>, <c>renamed</c> or <c>copied</c>.</summary>
public sealed record ReviewChangedFile(string Path, string Status, bool IsBinary);

/// <summary>One commit of a change set: the full sha and its subject line.</summary>
public sealed record ReviewCommit(string Sha, string Subject);

/// <summary>
/// The git side of a review, already rendered: the package text (see <c>ReviewPackageText</c>) decides how to lay it out,
/// this type only carries what git answered. <see cref="DiffText"/> is git's own unified diff, so the reviewer sees the
/// same bytes the agent would get from <c>git_diff</c>.
/// </summary>
public sealed record ReviewChangeSet
{
    /// <summary>The worktree the change set was read in.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>The checked-out branch, or null when HEAD is detached.</summary>
    public string? Branch { get; init; }

    /// <summary>The range's end commit: the reviewed commit, the range's <c>to</c>, or HEAD for a branch/uncommitted review.</summary>
    public string? HeadCommit { get; init; }

    /// <summary>
    /// The commit the diff runs from: the merge-base of the requested base and HEAD (so a base that moved ahead does not
    /// turn upstream commits into deletions), the reviewed commit's parent (null for a root commit, which diffs against the
    /// empty tree), or HEAD when only uncommitted work is under review.
    /// </summary>
    public string? Base { get; init; }

    /// <summary>The range that was asked for.</summary>
    public ReviewScope Scope { get; init; } = new ReviewScope.Branch();

    /// <summary>
    /// Current worktree HEAD when the change set was read; differs from <see cref="HeadCommit"/> when the reviewed range ends
    /// before HEAD, which is when <c>read</c>/<c>grep</c> see a different revision than the reviewed one.
    /// </summary>
    public string? WorktreeHead { get; init; }

    /// <summary>Whether the diff includes the working tree and untracked files (the branch and uncommitted scopes).</summary>
    public bool IncludesWorktree { get; init; }

    /// <summary>
    /// False when a step's commits do not form one parent chain and were read per commit; the package then lists each commit
    /// separately because one <c>git_diff</c> range cannot reproduce the union.
    /// </summary>
    public bool SingleSpan { get; init; } = true;

    /// <summary>
    /// The paths the change set was narrowed to; empty means the whole change set. The package restates them, because a
    /// reviewer cannot tell "nothing else changed" from "only these paths were read" and would report missing call sites
    /// that were simply filtered out.
    /// </summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary>The files the change set touches, in git's order.</summary>
    public IReadOnlyList<ReviewChangedFile> Files { get; init; } = [];

    /// <summary>The commits the change set contains, newest first; empty when only the working tree changed.</summary>
    public IReadOnlyList<ReviewCommit> Commits { get; init; } = [];

    /// <summary>
    /// The source stopped listing commits at its own cap, so <see cref="Commits"/> is a prefix rather than the whole range
    /// and a count taken from it would be a lie.
    /// </summary>
    public bool CommitsTruncated { get; init; }

    /// <summary>The unified diff itself; empty when nothing changed.</summary>
    public string DiffText { get; init; } = string.Empty;

    /// <summary>
    /// The diff is incomplete: git's capture limit or the source's own cap cut it. The package tells the reviewer which
    /// paths to read with <c>git_diff</c>.
    /// </summary>
    public bool DiffTruncated { get; init; }
}

/// <summary>
/// Either a change set or the reason there is none. Failures are text the model can act on, never exceptions; only
/// cancellation throws.
/// </summary>
public sealed record ReviewChangeSetResult(ReviewChangeSet? ChangeSet, string? Error)
{
    /// <summary>True when <see cref="ChangeSet"/> is null and <see cref="Error"/> says why.</summary>
    public bool IsError => ChangeSet is null;

    /// <summary>
    /// Whether a delta build failure should fall back to the full step change set. True when a previous tree or commit base
    /// could not be resolved; false when the delta itself failed for an unrelated reason such as hitting git's capture limit.
    /// </summary>
    public bool CanFallbackToFull { get; init; } = true;

    public static ReviewChangeSetResult Ok(ReviewChangeSet changeSet)
    {
        ArgumentNullException.ThrowIfNull(changeSet);
        return new ReviewChangeSetResult(changeSet, null);
    }

    public static ReviewChangeSetResult Failed(string error, bool canFallbackToFull = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        return new ReviewChangeSetResult(null, error) { CanFallbackToFull = canFallbackToFull };
    }
}

/// <summary>
/// The only git capability Core holds for reviews. <c>Forge.Core</c> does not reference git: the app implements this over
/// its own git layer and hands it to <c>AgentHostOptions.Reviews</c>, which is what offers the review entry. A host
/// without an implementation has no review tool, exactly as it has no <c>todo</c> tool without a store.
/// </summary>
public interface IReviewChangeSetSource
{
    /// <summary>
    /// Builds the change set of <paramref name="request"/>. Expected failures (not a repository, unknown revision, a diff
    /// over git's capture limit) come back as <see cref="ReviewChangeSetResult.Error"/>; the reviewer must never receive a
    /// silently empty change set in their place.
    /// </summary>
    Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct);
}
