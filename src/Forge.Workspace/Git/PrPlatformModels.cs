namespace Forge.Workspace;

// Platform-neutral models for pull request hosting (Workspace SPEC "PR 托管平台契约"). Nothing here names a hosting
// platform or carries one of its raw values: an adapter maps what its platform reports onto these shapes, and tools and UI
// depend on them and on IPrPlatform only. Every enum an adapter maps from a platform value has an Unknown member (or, for
// PrReviewDecision, a None/Unknown pair) because platforms add states over time; an unrecognised value is mapped there and
// never treated as good.

/// <summary>Lifecycle state of a pull request.</summary>
public enum PrState { Unknown, Open, Closed, Merged }

/// <summary>How a pull request is merged, chosen by the user for one merge.</summary>
public enum PrMergeMethod
{
    /// <summary>One commit on the base branch.</summary>
    Squash,

    /// <summary>A merge commit: the branch's commits plus one node that records where they came from.</summary>
    Merge,

    /// <summary>The branch's commits replayed on the base branch.</summary>
    Rebase,
}

/// <summary>
/// Whether the platform would merge the pull request right now. It describes only the platform's <em>required</em> gates:
/// the result of a non-required check is in the check list, never here. A draft is never <see cref="Ready"/> (it is
/// <see cref="Blocked"/>, or <see cref="Conflicting"/> when the platform also reports a conflict); whether it is a draft is
/// <see cref="PullRequestInfo.IsDraft"/>. <see cref="Unknown"/> covers both "not computed yet" and a value the adapter does
/// not recognise; callers keep waiting or report it, never treat it as good. A <see cref="Ready"/> pull request can still
/// be refused when it is merged (server-side rules run then), on every platform.
/// </summary>
public enum PrMergeReadiness { Unknown, Ready, Behind, Conflicting, Blocked }

/// <summary>Review gate on the pull request. <see cref="None"/> means no review is required or none was given.</summary>
public enum PrReviewDecision { None, Approved, ChangesRequested, ReviewRequired, Unknown }

/// <summary>Coarse outcome of one check.</summary>
public enum PrCheckBucket { Unknown, Pass, Fail, Pending, Skipping, Cancel }

/// <summary>Which side of the diff a review thread is anchored on.</summary>
public enum PrDiffSide { New, Old }

/// <summary>Whether the platform's command line tool can be used at all. Local git is unaffected by any value.</summary>
public enum PrPlatformState { NotInstalled, NotAuthenticated, Ready }

/// <summary>
/// Extra signal on a failed <see cref="PrResult{T}"/> that <see cref="GitRemoteFailureKind"/> cannot express. Expected
/// conditions such as "no pull request for this branch" are results, not exceptions.
/// </summary>
public enum PrFailureReason
{
    None,

    /// <summary>The platform answered, and the pull request (or the one for the current branch) does not exist.</summary>
    PullRequestNotFound,

    /// <summary>A pull request for the same head and base already exists; the message carries its address.</summary>
    PullRequestAlreadyExists,

    /// <summary>The platform's command line tool could not be started (not installed, not on PATH, not executable).</summary>
    PlatformNotInstalled,

    /// <summary>The platform cannot do this at all. A real answer, not an error to retry.</summary>
    NotSupported,
}

/// <summary>
/// Whether the platform's command line tool is installed and logged in for the repository's host. <see cref="Detail"/> is
/// written by the adapter and is the one user-visible text that names the platform and its tool (what to install, how to
/// log in); Forge's own wording never does. <see cref="Failure"/> is <see cref="GitRemoteFailureKind.None"/> except when the
/// login could not be verified because of connectivity (<see cref="GitRemoteFailureKind.Network"/> or
/// <see cref="GitRemoteFailureKind.TimedOut"/>): <see cref="State"/> is then <see cref="PrPlatformState.NotAuthenticated"/>
/// (Ready is only ever reported for a verified login) and the caller can tell "log in" from "check the connection".
/// </summary>
public sealed record PrPlatformAvailability(
    PrPlatformState State,
    string Detail,
    string? Host = null,
    GitRemoteFailureKind Failure = GitRemoteFailureKind.None)
{
    public bool IsReady => State == PrPlatformState.Ready;

    /// <summary>The page that explains how to install the tool; set when <see cref="State"/> is <see cref="PrPlatformState.NotInstalled"/>.</summary>
    public string? SetupUrl { get; init; }

    /// <summary>
    /// The program and its arguments that log in interactively, started directly in a terminal (no shell parses them);
    /// set when <see cref="State"/> is <see cref="PrPlatformState.NotAuthenticated"/> and logging in is the fix.
    /// </summary>
    public IReadOnlyList<string>? LoginCommand { get; init; }
}

/// <summary>Where a pull request lives.</summary>
public sealed record PrReference(int Number, string Url);

/// <summary>One pull request as read just now.</summary>
public sealed record PullRequestInfo(
    int Number,
    string Url,
    PrState State,
    string Title,
    string Body,
    string HeadRefName,
    string BaseRefName,
    string HeadRefOid,
    bool IsDraft,
    PrMergeReadiness Readiness,
    PrReviewDecision ReviewDecision)
{
    /// <summary>The head branch lives in another repository (a fork): pushing to <c>origin</c> does not reach it.</summary>
    public bool IsCrossRepository { get; init; }
}

/// <summary>Merge readiness read in one call, so the values belong together.</summary>
public sealed record PrMergeState(
    PrState State,
    bool IsDraft,
    PrMergeReadiness Readiness,
    PrReviewDecision ReviewDecision);

/// <summary>
/// One check on a pull request. <see cref="State"/> is the platform's own state word, shown as observed;
/// <see cref="Bucket"/> is the coarse outcome. <see cref="LogRef"/> is an opaque handle the same adapter turns back into
/// the check's log (<see cref="IPrPlatform.GetCheckLogAsync"/>); null when the check has no log that can be read.
/// </summary>
public sealed record PrCheck(
    string Name,
    string Workflow,
    string State,
    PrCheckBucket Bucket,
    string Description,
    string? Link,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string? LogRef);

/// <summary>
/// The checks reported for a pull request right now. An empty list is a successful read that means "no checks reported
/// (yet)" – a fresh head may not have registered its CI – and is deliberately distinct from a failed read.
/// </summary>
public sealed record PrChecksSnapshot(IReadOnlyList<PrCheck> Checks)
{
    public bool NoneReported => Checks.Count == 0;

    public int Count(PrCheckBucket bucket)
    {
        var count = 0;
        foreach (var check in Checks)
        {
            if (check.Bucket == bucket)
            {
                count++;
            }
        }

        return count;
    }
}

/// <summary>
/// Large text (a job log, a diff) returned whole up to a cap. When <see cref="Truncated"/> is set the text was cut at the
/// cap (a job log keeps its tail, a diff its head) and says so in a marker line; callers spill the text to an artifact.
/// </summary>
public sealed record PrText(string Text, bool Truncated);

/// <summary>One comment inside a review thread.</summary>
public sealed record PrReviewComment(
    string Id,
    string? Author,
    string Body,
    DateTimeOffset? CreatedAt,
    string? Url);

/// <summary>
/// A review thread: the anchoring location plus every comment, oldest first. <see cref="Line"/> is the line in the
/// current diff and is null once the thread is outdated; <see cref="OriginalLine"/> is where it was first placed.
/// <see cref="CanResolve"/> is whether the account the tools act as may resolve it (false once it is resolved, and on a
/// platform or for a thread that cannot be resolved at all).
/// </summary>
public sealed record PrReviewThread(
    string Id,
    bool IsResolved,
    bool IsOutdated,
    string? Path,
    int? Line,
    int? StartLine,
    int? OriginalLine,
    PrDiffSide DiffSide,
    string? ResolvedBy,
    IReadOnlyList<PrReviewComment> Comments,
    bool CanResolve);

/// <summary>State of a thread after a resolve call.</summary>
public sealed record PrThreadResolution(string ThreadId, bool IsResolved);

/// <summary>
/// Outcome of a platform call. Expected failures (not authenticated, repository or pull request missing, network,
/// timeout, not supported) come back in <see cref="Status"/> with the raw stderr attached; only cancellation throws. A
/// branch without a pull request is a failure with <see cref="PrFailureReason.PullRequestNotFound"/>, and a pull request
/// without any checks is not a failure at all (an empty <see cref="PrChecksSnapshot"/>). <see cref="Value"/> is set exactly
/// when <see cref="Success"/> is true.
/// </summary>
public sealed record PrResult<T>(GitRemoteResult Status, T? Value = default, PrFailureReason Reason = PrFailureReason.None)
{
    public bool Success => Status.Success;

    public bool PullRequestNotFound => Reason == PrFailureReason.PullRequestNotFound;
}

/// <summary>The constructors of <see cref="PrResult{T}"/>: a non-generic type carries them so a caller does not have to
/// name the result's type argument just to call a factory on it.</summary>
public static class PrResult
{
    public static PrResult<T> Ok<T>(T value, string message = "") =>
        new(GitRemoteResult.Ok(message), value);

    public static PrResult<T> Fail<T>(
        GitRemoteFailureKind kind,
        string message,
        string standardError = "",
        PrFailureReason reason = PrFailureReason.None) =>
        new(new GitRemoteResult(kind, message, standardError), default, reason);

    /// <summary>The platform cannot do <paramref name="what"/> at all; the wording is Forge's, the same on every platform.</summary>
    public static PrResult<T> NotSupported<T>(string what) =>
        Fail<T>(GitRemoteFailureKind.Other, $"The hosting platform of this project cannot {what}.", reason: PrFailureReason.NotSupported);
}
