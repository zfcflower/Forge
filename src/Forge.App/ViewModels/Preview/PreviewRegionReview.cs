using Avalonia;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Review;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.ViewModels.Preview;

/// <summary>
/// The review half of a rich preview: a comment on a part of a file that has no lines - a rectangle of an image, a block of a
/// table, a cell of a notebook. It owns what a person drags out (the pending selection), the composer's text and the one write,
/// so the three previews share one state machine instead of three that drift.
/// <para>Anchoring is the hash of the file's bytes, never a pixel: a region cannot be re-found the way a line of text can, so a
/// file whose bytes changed makes every comment on it <see cref="IsOutdated"/> instead of guessing where the rectangle moved.
/// The geometry that is stored is the normalized rectangle or the zero-based cell range that was actually selected.</para>
/// </summary>
internal sealed class PreviewRegionReview : ObservableObject
{
    private readonly string path;
    private readonly ReviewRegionKind kind;
    private ReviewServices? services;
    private ReviewOwner? owner;
    private ReviewRegionAnchor? pending;
    private string body = string.Empty;
    private LocText? receipt;
    private bool receiptIsFailure;

    public PreviewRegionReview(string path, ReviewRegionKind kind)
    {
        this.path = path;
        this.kind = kind;
    }

    /// <summary>
    /// The file as the review store keys it: workspace-relative with '/' separators, the same spelling every other review path
    /// uses. An absolute path would form a group of its own in the panel, never match the changes view's fingerprint and never
    /// join the file's own review chat.
    /// </summary>
    public string Path => relative.Length > 0 ? relative : path;

    /// <summary>What the drag means on this preview; the surface the view draws is chosen from it.</summary>
    public ReviewRegionKind Kind => kind;

    /// <summary>Whether a person can comment here at all: a store, a session and a resolved content hash must all exist.</summary>
    public bool CanComment => services is not null && owner is not null && ContentHash is not null;

    /// <summary>The hash the region is anchored to, or null while the file cannot be read.</summary>
    public string? ContentHash { get; private set; }

    /// <summary>The path the comment is stored under: workspace-relative, '/' separated, or the absolute one while no owner.</summary>
    private string relative = string.Empty;

    /// <summary>The workspace-relative spelling of <paramref name="fullPath"/>, which is what the review store expects.</summary>
    private static string Relative(string fullPath, string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return fullPath;
        }

        var relative = System.IO.Path.GetRelativePath(workspace, fullPath).Replace(System.IO.Path.DirectorySeparatorChar, '/');
        return relative.StartsWith("..", StringComparison.Ordinal) ? fullPath : relative;
    }

    /// <summary>The selection being composed, or null when nothing is selected.</summary>
    public ReviewRegionAnchor? Pending => pending;

    /// <summary>Whether the composer is open (a selection exists).</summary>
    public bool IsComposing => pending is not null;

    /// <summary>What the composer says about the pending selection, in the language of the moment it is read.</summary>
    public string PendingLabel => pending?.Describe() ?? string.Empty;

    /// <summary>The composer's text; a write needs something that is not only whitespace.</summary>
    public string Body
    {
        get => body;
        set
        {
            if (!Set(ref body, value ?? string.Empty))
            {
                return;
            }

            OnPropertyChanged(nameof(CanWrite));
        }
    }

    /// <summary>Whether the two write buttons are enabled.</summary>
    public bool CanWrite => pending is not null && body.Trim().Length > 0;

    /// <summary>The last write's answer, or the reason nothing was written.</summary>
    public string? Receipt => receipt?.Resolve();

    public bool HasReceipt => receipt is not null;

    /// <summary>Whether the current receipt is a refusal, which the view paints differently from a success.</summary>
    public bool ReceiptIsFailure => receiptIsFailure;

    /// <summary>
    /// Wires the store, the session that owns the comments and the hash of the file's current bytes. Called by the owning
    /// document whenever the preview is (re)loaded; a null hash leaves commenting off rather than writing a comment no file can
    /// ever match.
    /// </summary>
    public void Configure(ReviewServices? reviewServices, ReviewOwner? reviewOwner, string? contentHash)
    {
        services = reviewServices;
        owner = reviewOwner;
        relative = Relative(path, reviewOwner?.WorkspacePath);
        ContentHash = string.IsNullOrWhiteSpace(contentHash) ? null : contentHash;
        OnPropertyChanged(nameof(CanComment));
        if (!CanComment)
        {
            Discard();
        }
    }

    /// <summary>Selects a rectangle of an image, replacing whatever was selected; the extents are fractions of the drawn picture.</summary>
    public void SelectImageRegion(double left, double top, double width, double height)
    {
        if (services is null || ContentHash is null)
        {
            return;
        }

        SetPending(ReviewRegionAnchor.Image(Clamp(left), Clamp(top), Clamp(width), Clamp(height), ContentHash));
    }

    /// <summary>Selects a block of a table, replacing whatever was selected; the indexes are zero-based and inclusive.</summary>
    public void SelectTableBlock(int firstRow, int lastRow, int firstColumn, int lastColumn)
    {
        if (services is null || ContentHash is null)
        {
            return;
        }

        SetPending(ReviewRegionAnchor.Table(
            Math.Min(firstRow, lastRow),
            Math.Max(firstRow, lastRow),
            Math.Min(firstColumn, lastColumn),
            Math.Max(firstColumn, lastColumn),
            ContentHash));
    }

    /// <summary>Selects one cell of a notebook, by its zero-based index.</summary>
    public void SelectNotebookCell(int cell)
    {
        if (services is null || ContentHash is null)
        {
            return;
        }

        SetPending(ReviewRegionAnchor.Notebook(Math.Max(0, cell), ContentHash));
    }

    /// <summary>Closes the composer and forgets the selection; the body is kept so a mis-click does not lose the text.</summary>
    public void Discard()
    {
        pending = null;
        OnPropertyChanged(nameof(Pending));
        OnPropertyChanged(nameof(IsComposing));
        OnPropertyChanged(nameof(PendingLabel));
        OnPropertyChanged(nameof(CanWrite));
    }

    /// <summary>
    /// Saves the selection as a draft, or sends it to the file's review chat. Both write through the same store the line comments
    /// use, so a region comment is an ordinary review comment with a region instead of a line range: the panel, the gate and the
    /// agent's tools read it the same way.
    /// </summary>
    /// <returns>True when something was written.</returns>
    public async Task<bool> WriteAsync(bool send, CancellationToken ct)
    {
        if (services is not { } reviewServices || owner is not { } reviewOwner)
        {
            SetReceipt(PreviewStrings.RegionNoSessionText(), failure: true);
            return false;
        }

        if (pending is not { } region)
        {
            SetReceipt(PreviewStrings.RegionNothingSelectedText(), failure: true);
            return false;
        }

        if (body.Trim().Length == 0)
        {
            SetReceipt(PreviewStrings.RegionBodyNeededText(), failure: true);
            return false;
        }

        string? stepId = null;
        if (reviewServices.CurrentStepId is { } readStep)
        {
            try
            {
                stepId = await readStep(reviewOwner.SessionId, ct).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                AppLogs.Review.ZLogWarning($"reading current step for region comment on '{path}' failed: {exception.Message}");
            }
        }

        ReviewComment added;
        try
        {
            added = await reviewServices.Store
                .AddAsync(
                    new NewReviewComment
                    {
                        WorkspacePath = reviewOwner.WorkspacePath,
                        SessionId = reviewOwner.SessionId,
                        FilePath = relative.Length > 0 ? relative : path,
                        NewLineStart = 0,
                        Body = body.Trim(),
                        Region = region,
                        StepId = stepId,
                    },
                    ct)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Review.ZLogWarning($"region comment on '{path}' was not stored: {exception.Message}");
            SetReceipt(LocText.Literal(exception.Message), failure: true);
            return false;
        }

        if (send)
        {
            // The draft is in the store before the message is built, so a send that fails leaves a draft the panel shows rather
            // than losing what was typed. The sender groups by file, exactly as it does for line comments.
            var sender = new ReviewSender(reviewServices.Store, reviewOwner, reviewServices);
            var result = await sender.SendAsync([added.Id], ct).ConfigureAwait(true);
            if (result.SentFiles == 0)
            {
                SetReceipt(
                    result.Failures.Count == 0
                        ? PreviewStrings.RegionSendFailedText()
                        : PreviewStrings.RegionSendProblem(Path, result.Failures[0].Problem.ToString()),
                    failure: true);
                Discard();
                return true;
            }

            SetReceipt(PreviewStrings.RegionSent(Path), failure: false);
        }
        else
        {
            SetReceipt(PreviewStrings.RegionSavedText(), failure: false);
        }

        Body = string.Empty;
        Discard();
        return true;
    }

    private void SetPending(ReviewRegionAnchor region)
    {
        // The hash is re-read here, at the moment the selection is made: a file edited while its preview stayed open would
        // otherwise produce a comment anchored to bytes that are already gone - born outdated.
        if (FilePreviewViewModel.ContentHashOf(path) is { } current)
        {
            ContentHash = current;
            region = region with { ContentHash = current };
        }

        pending = region;
        OnPropertyChanged(nameof(Pending));
        OnPropertyChanged(nameof(IsComposing));
        OnPropertyChanged(nameof(PendingLabel));
        OnPropertyChanged(nameof(CanWrite));
    }

    private void SetReceipt(LocText value, bool failure)
    {
        receipt = value;
        receiptIsFailure = failure;
        OnPropertyChanged(nameof(Receipt));
        OnPropertyChanged(nameof(HasReceipt));
        OnPropertyChanged(nameof(ReceiptIsFailure));
    }

    /// <summary>The selection geometry is clamped into the picture, so a drag that ends past the edge still stores a region.</summary>
    private static double Clamp(double value) => value < 0 ? 0 : value > 1 ? 1 : value;
}
