using Forge.Workspace;

namespace Forge.App.Review;

/// <summary>
/// The review panel's request to the changes diff: reveal one file's old-side or new-side line (and the stored comment on it when
/// the target carries one). The path is workspace-relative as the review store spells it; a base-side request asks for the left
/// editor of a split diff, whose rows are the old side's.
/// </summary>
internal sealed record DiffReviewReveal(string Path, ReviewCommentSide Side, int StartLine, int EndLine, long? CommentId);
