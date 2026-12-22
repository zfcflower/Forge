using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>
/// Registration entry point of the two local review-comment tools. They answer the comments the review panel holds for the
/// calling session (<see cref="ReviewCommentsTool"/> lists them, <see cref="ReviewCommentResolveTool"/> answers one), which
/// is a different thing from a pull request's review threads: those belong to the hosting platform and are read by the
/// <c>reviewing-a-pr</c> skill through <c>shell</c>. Both tools are built over the same <see cref="ReviewStore"/>, so a session
/// that has none (a general-area session) gets no tools at all.
/// </summary>
public static class ReviewCommentTools
{
    /// <summary>
    /// The two tools, in registration order; empty when the session has no review store. <paramref name="markStale"/> enriches
    /// the listed comments with the derived stale flag (the app joins findings to step commits); null leaves them as stored.
    /// </summary>
    public static IReadOnlyList<ITool> Create(
        GitCli git,
        ReviewStore? reviews,
        Func<string, IReadOnlyList<ReviewComment>, CancellationToken, Task<IReadOnlyList<ReviewComment>>>? markStale)
    {
        ArgumentNullException.ThrowIfNull(git);
        return reviews is null
            ? []
            : [new ReviewCommentsTool(git, reviews, markStale), new ReviewCommentResolveTool(git, reviews)];
    }
}
