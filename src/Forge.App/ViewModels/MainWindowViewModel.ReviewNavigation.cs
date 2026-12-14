using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Review;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed partial class MainWindowViewModel
{
    /// <summary>
    /// Opens what a review row, file head or guide step points at: a worktree-side comment opens the code editor at its line
    /// range (falling back to the changes diff when the file cannot be opened), a base-side comment opens the changes diff on its
    /// old side, a region comment opens the file's rich preview, and a target without a line (a guide step) opens the file. The
    /// destination scrolls to the comment and opens its read-only card when the target carries a comment id.
    /// </summary>
    private void OpenReviewTarget(ReviewOpenTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.Path))
        {
            return;
        }

        _ = OpenReviewTargetAsync(target);
    }

    private async Task OpenReviewTargetAsync(ReviewOpenTarget target)
    {
        try
        {
            if (target.IsRegion)
            {
                await OpenFileAsync(target.Path, newTab: false, CancellationToken.None).ConfigureAwait(true);
                return;
            }

            if (target.Side == ReviewCommentSide.Worktree)
            {
                var resolved = ResolveFilePath(target.Path);
                if (resolved is not null)
                {
                    await OpenFileAsync(target.Path, newTab: false, CancellationToken.None).ConfigureAwait(true);
                    if (FindFileTab(resolved)?.Content is FileDocumentViewModel document)
                    {
                        if (document.HasDocument && !document.HasError && !document.IsEditorFaulted)
                        {
                            if (target.StartLine > 0)
                            {
                                var end = target.EndLine > 0 ? target.EndLine : target.StartLine;
                                document.RevealEditorLines(target.StartLine, end, target.CommentId);
                            }

                            return;
                        }

                        // A rich preview (image, table, notebook, PDF) has no text document to scroll: the file tab itself is
                        // the destination for a line-less target such as a guide step.
                        if (document.Preview is not null)
                        {
                            return;
                        }
                    }
                }
            }

            ShowChangesTab(activate: true);
            await Changes.RevealReviewAsync(target.Path, target.Side, target.StartLine, target.EndLine, target.CommentId).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Review.ZLogWarning($"could not open review target '{target.Path}': {exception.Message}");
            Status.SetWorkspaceProblem(LocText.Literal(exception.Message));
        }
    }
}
