using Forge.App.Review;

namespace Forge.App.ViewModels;

internal sealed partial class FileDocumentViewModel
{
    private FileReviewController? reviewController;

    /// <summary>The review store and session last resolved for this document, kept so a preview attached later can be wired.</summary>
    private ReviewServices? reviewServices;

    /// <summary>
    /// The owner the opener pinned to this document (a stored diagnostic, a definition target); null when the document follows
    /// the tab on screen. Kept here so a tab switch can re-resolve the owner without losing the pin.
    /// </summary>
    private ReviewOwner? pinnedReviewOwner;

    internal FileReviewController ReviewController => reviewController ??= new FileReviewController(this);
    internal ReviewOwner? ReviewOwner => reviewController?.Owner;
    internal int ReviewVersion => document?.Version ?? -1;

    /// <summary>The owner the opener pinned; null means the preview's comments follow the active tab.</summary>
    internal ReviewOwner? PinnedReviewOwner => pinnedReviewOwner;

    internal void PinReviewOwner(ReviewOwner? owner) => pinnedReviewOwner = owner;

    internal void ConfigureReview(ReviewServices? services, ReviewOwner? owner)
    {
        // The shell re-resolves a preview's owner on every tab switch; a switch that moves neither the services nor the owner
        // must keep the tab's drafts instead of dropping and reloading them.
        if (reviewController?.IsConfiguredFor(services, owner) != true)
        {
            ReviewController.Configure(services, owner);
        }

        // A rich preview's region comments follow the same owner and the same store: one review, in one place, whatever part of a
        // file a person points at. The hash is the file's own bytes, taken when the preview was read.
        reviewServices = services;
        preview?.ConfigureRegionReview(services, owner);
    }

    internal void DisposeReview()
    {
        reviewController?.Dispose();
        reviewController = null;
    }

    internal async Task<bool> ReviewSaveAsync()
    {
        var doc = document;
        if (doc is null || IsEditorFaulted)
        {
            return false;
        }

        if (!IsDirty)
        {
            return true;
        }

        if (isSaving)
        {
            return false;
        }

        await SaveCoreAsync(CancellationToken.None).ConfigureAwait(true);
        return ReferenceEquals(document, doc) && !IsDirty && !HasSaveError && !IsEditorFaulted;
    }
}
