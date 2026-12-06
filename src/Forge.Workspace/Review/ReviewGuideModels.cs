namespace Forge.Workspace;

/// <summary>
/// One step of a review's suggested reading order, as the reviewer wrote it: a workspace-relative file and the one line
/// saying why a reader should start there. Kept beside the review it belongs to and shown when somebody reopens it.
/// </summary>
public sealed record ReviewReadingStep(string Path, string Why);

/// <summary>
/// The reviewer's guide for one review: what the change does (one paragraph) and the order that makes it readable. It is
/// guidance, never evidence - nothing gates on it - so a review without one is a complete review and an empty guide is not
/// stored at all.
/// </summary>
public sealed record ReviewGuideContent(string? Summary, IReadOnlyList<ReviewReadingStep> ReadingOrder)
{
    /// <summary>A guide with neither part: what a reviewer that only reports findings leaves behind.</summary>
    public static ReviewGuideContent Empty { get; } = new(null, []);

    /// <summary>Whether this carries anything worth storing or showing.</summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(Summary) && ReadingOrder.Count == 0;
}

/// <summary>One stored guide, as the panel reads it back: which review it belongs to and what it said.</summary>
public sealed record StoredReviewGuide(
    string WorkspacePath,
    string SessionId,
    string? StepId,
    ReviewGuideContent Guide,
    string? HeadCommit,
    DateTimeOffset At);
