using AvaloniaEdit.Document;
using Forge.App.Localization;
using Forge.Workspace;

namespace Forge.App.Review;

/// <summary>
/// One stored - not draft - review comment of a surface's scope, with the document lines it is drawn on. The comment keeps
/// the position it was stored with (the new-side lines the review panel prints, which are what the comment was written
/// about); <see cref="StartLine"/> and <see cref="EndLine"/> are the lines of the document the overlay hangs its marker on.
/// Only the surface can tell the two apart: the diff shows a file's new-side lines somewhere inside one shared document.
/// </summary>
internal sealed record StoredReview(ReviewComment Comment, int StartLine, int EndLine);

/// <summary>
/// What <see cref="ReviewOverlay"/> needs from the thing that owns the drafts of the text it is drawn over: the single-file
/// editor controller and the multi-file diff controller both implement it.
/// </summary>
internal interface IReviewSurface
{
    event EventHandler? Changed;

    event EventHandler? DocumentReset;

    /// <summary>The drafts of this surface's scope: the only comments it may edit, send or delete.</summary>
    IReadOnlyList<ReviewDraft> Drafts { get; }

    /// <summary>
    /// The comments of this surface's scope that are no longer drafts - sent, resolved, disputed, awaiting or dismissed.
    /// They are read-only here: the overlay draws a marker for each and opens their text, author, severity and state in a
    /// popup that can neither edit nor delete anything, because a stored comment belongs to the review record and not to
    /// the surface that happens to show its file. The one exception is a draft a send left unmarked: it is still a draft in
    /// the store and stays in <see cref="Drafts"/>.
    /// </summary>
    IReadOnlyList<StoredReview> Stored { get; }

    bool IsBusy { get; }

    TextDocument? Document { get; }

    bool CanCompose { get; }

    LocText Status { get; }

    /// <summary>
    /// Whether the document lines <paramref name="startLine"/>..<paramref name="endLine"/> may carry a comment. A file editor
    /// accepts any range; the diff view rejects ranges that cross files or hold no new-side line.
    /// </summary>
    bool CanCommentOn(int startLine, int endLine);

    ReviewDraft? BeginDraft(int startLine, int endLine);

    void Discard(ReviewDraft draft);

    bool IsLost(ReviewDraft draft);

    Task<bool> SaveAsync(ReviewDraft draft, string body);

    Task<bool> DeleteAsync(ReviewDraft draft);

    Task<bool> SendAsync(ReviewDraft draft, string body);

    Task<bool> SendFileAsync();
}

/// <summary>Marks a left margin of a text area that behaves like a line-number gutter for the review overlay (click = comment on that line).</summary>
internal interface IReviewGutterMargin;
