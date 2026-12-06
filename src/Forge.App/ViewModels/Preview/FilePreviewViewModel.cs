using System.ComponentModel;
using System.Diagnostics;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Review;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.ViewModels.Preview;

/// <summary>
/// One read-only preview of a file in the inspector. Every preview carries the path, display name and on-disk size of
/// the file, a localized caption, an "open with the system program" command and a localized notice line for failures
/// (decode, parse, open). Previews never create an editor document, so the document stays clean and unsavable.
/// </summary>
internal abstract class FilePreviewViewModel : ObservableObject
{
    private LocText notice;

    protected FilePreviewViewModel(string path, string name, long byteSize)
    {
        Path = path;
        Name = name;
        ByteSize = byteSize;
        OpenExternallyCommand = new RelayCommand(OpenExternally);
    }

    public string Path { get; }

    /// <summary>
    /// The review half of this preview: a comment on a part of the file that has no lines. It is wired by the owning document
    /// once the store and the session are known and the file's byte hash is taken; until then <see cref="PreviewRegionReview.CanComment"/>
    /// is false and no selection surface is offered.
    /// </summary>
    public PreviewRegionReview RegionReview { get; private set; } = null!;

    /// <summary>Sets up <see cref="RegionReview"/> for the region kind this preview draws; called once, by the document.</summary>
    protected void UseRegionReview(ReviewRegionKind kind, string? contentHash, ReviewServices? services, ReviewOwner? owner)
    {
        RegionReview = new PreviewRegionReview(Path, kind);
        RegionReview.Configure(services, owner, contentHash);
        OnPropertyChanged(nameof(RegionReview));
        OnPropertyChanged(nameof(CanCommentOnRegion));
    }

    /// <summary>Whether this preview offers region comments at all, which is what its view draws the surface from.</summary>
    public bool CanCommentOnRegion => RegionReview is { CanComment: true };

    /// <summary>
    /// Points the region surface at the review store and the session that owns the comments, and re-reads the file's hash: a
    /// comment written after an on-disk edit must be anchored to the bytes that are there now, not to the ones the preview was
    /// built from - the second would be born outdated.
    /// </summary>
    internal void ConfigureRegionReview(ReviewServices? services, ReviewOwner? owner)
    {
        if (RegionReview is { } region)
        {
            region.Configure(services, owner, ContentHashOf(Path) ?? region.ContentHash);
            OnPropertyChanged(nameof(CanCommentOnRegion));
        }
    }

    /// <summary>The file name, shown on the card; never translated.</summary>
    public string Name { get; }

    public long ByteSize { get; }

    /// <summary>The grouped byte size, for the cards.</summary>
    public string ByteSizeText => SizeText(ByteSize);

    /// <summary>The one-line description, re-read on every access so a language switch refreshes it.</summary>
    public abstract string Caption { get; }

    public RelayCommand OpenExternallyCommand { get; }

    /// <summary>The read/decode problem, in the language of the moment it is read; null when the preview is complete.</summary>
    public string? Notice => notice.IsEmpty ? null : notice.Resolve();

    public bool HasNotice => !notice.IsEmpty;

    /// <summary>
    /// Re-raises the texts resolved in the current language. The getters already re-read on every access; this is what
    /// tells the bindings to ask again after a language switch (the owning document calls it, a preview never subscribes).
    /// </summary>
    public virtual void RefreshText()
    {
        OnPropertyChanged(nameof(Caption));
        OnPropertyChanged(nameof(ByteSizeText));
        OnPropertyChanged(nameof(Notice));
    }

    /// <summary>How many times this preview was released; a preview is released exactly once when it leaves the screen.</summary>
    public int ReleaseCount { get; private set; }

    /// <summary>Disposes decoded images and is idempotent; the losing side of two competing loads releases itself too.</summary>
    public void Release()
    {
        ReleaseCount++;
        ReleaseCore();
    }

    /// <summary>Disposes what the preview holds; called once per <see cref="Release"/>, so an implementation must tolerate a repeat.</summary>
    protected virtual void ReleaseCore()
    {
    }

    /// <summary>
    /// The hash of a file's bytes, which is what a region comment is anchored to: a rectangle of a picture, a block of a table and
    /// a cell of a notebook cannot be found again in changed bytes the way a line of text can, so the file's own hash is the
    /// anchor and a change makes the comment outdated instead of guessing. Null when the file cannot be read; commenting is then
    /// off, because a comment nothing can ever match is worse than no comment.
    /// </summary>
    internal static string? ContentHashOf(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);
            return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.File.ZLogWarning($"could not hash '{path}' for region comments: {exception.Message}");
            return null;
        }
    }

    /// <summary>The file's size for captions and cards, grouped with the byte unit.</summary>
    protected static string SizeText(long bytes) => PreviewStrings.FilesPreviewSize(TextFormat.Number(bytes));

    protected void SetNotice(LocText value)
    {
        notice = value;
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(HasNotice));
    }

    private void OpenExternally()
    {
        if (PreviewOpener.TryOpen(Path) is { } failure)
        {
            SetNotice(failure);
        }
    }
}

/// <summary>Opens a file with the OS default program, the same call the main window's reveal uses.</summary>
internal static class PreviewOpener
{
    /// <summary>A localized notice when the shell refused, or null when the open request was accepted.</summary>
    public static LocText? TryOpen(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            return null;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return PreviewStrings.OpenFailed(System.IO.Path.GetFileName(path), exception.Message);
        }
    }
}
