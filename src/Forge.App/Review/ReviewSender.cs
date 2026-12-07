using Forge.App.Logging;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.Review;

/// <summary>Why one file's drafts did not reach the agent, as the panel's status line names it.</summary>
internal enum ReviewSendProblem
{
    /// <summary>The queue refused the message: the owning session takes no message right now (closed, or its queue is full).</summary>
    SessionGone = 0,

    /// <summary>The message was queued and then withdrawn before the runtime started on it; the drafts went back to draft.</summary>
    Withdrawn = 1,

    /// <summary>The message went out but the store did not mark the drafts as sent, so the rows still read as drafts.</summary>
    NotMarked = 2,

    /// <summary>The drafts could not be put back after a withdrawal, so they stay marked sent although nothing was delivered.</summary>
    RestoreFailed = 3,

    /// <summary>The file has no draft left, so there is no message to build.</summary>
    NoDrafts = 4,
}

/// <summary>One file that did not go out, and why. A file is the unit that goes out, so it is the unit that fails.</summary>
internal sealed record ReviewSendFailure(string FilePath, ReviewSendProblem Problem);

/// <summary>
/// What one batch send did, in the two numbers a status line shows and the reasons behind the second one:
/// <see cref="SentFiles"/> files were accepted by the agent's queue and marked sent, <see cref="FailedFiles"/> were not, each
/// with its own entry in <see cref="Failures"/> (a failing file contributes exactly one reason).
/// </summary>
internal sealed record ReviewSendResult(int SentFiles, int FailedFiles, IReadOnlyList<ReviewSendFailure> Failures)
{
    /// <summary>Nothing was asked for: no file sent, none failed.</summary>
    public static ReviewSendResult None { get; } = new(0, 0, []);
}

/// <summary>
/// Sends a batch of review drafts the way the review surfaces already do, in the one place the panel and the overlays can
/// share: the drafts are grouped by file (the comments that are about the review and no file form a group of their own), each
/// group becomes one message built by <see cref="ReviewDispatcher.BuildSelectedAsync"/> (never <c>SendFileAsync</c>, which marks
/// the rows sent before the queue has seen anything), and only a message the queue accepted is marked sent.
/// <para>Each file is atomic on its own: a file the queue refuses, or a message withdrawn from the queue, puts that file's
/// drafts back and is reported; the other files still go out. The queue hand-off and the store write are two systems, so a
/// mark that fails after the queue took the message cannot be undone - it is reported as
/// <see cref="ReviewSendProblem.NotMarked"/> and the drafts stay visible, which is the same non-atomic edge the surfaces
/// document.</para>
/// <para>One message covers exactly the drafts this call was given, grouped by file: a draft nobody ticked is neither quoted
/// nor delivered, so it stays a draft without a second delivery later. The status line counts files because a file is the
/// unit that goes out atomically, not because the selection is file-wide.</para>
/// </summary>
internal sealed class ReviewSender
{
    private readonly ReviewStore store;
    private readonly ReviewOwner owner;
    private readonly Func<string, string, Action, bool> send;
    private readonly ReviewServices? services;

    /// <param name="store">Where the drafts and the sent marks live.</param>
    /// <param name="owner">The workspace and session the comments belong to.</param>
    /// <param name="services">The review services, whose file-session resolver says which chat a file's message goes to; null sends to the owner session.</param>
    public ReviewSender(ReviewStore store, ReviewOwner owner, ReviewServices services)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(services);
        this.store = store;
        this.owner = owner;
        this.services = services;
        send = services.Send;
    }

    /// <summary>The bare form: no file sessions, every message goes to the owner session.</summary>
    public ReviewSender(ReviewStore store, ReviewOwner owner, Func<string, string, Action, bool> send)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(send);
        this.store = store;
        this.owner = owner;
        this.send = send;
    }

    /// <summary>
    /// Sends the drafts <paramref name="ids"/> names, one message per file, in the file order the dispatcher uses. An id that
    /// is no longer a draft (deleted, or already sent by another surface meanwhile) is not this call's to send and is left
    /// alone. A failing file does not stop the ones after it.
    /// </summary>
    public async Task<ReviewSendResult> SendAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return ReviewSendResult.None;
        }

        var wanted = new HashSet<long>(ids);
        // One read of the scope's drafts: the file groups come from the rows themselves, so a file whose lines all went away
        // between the panel's read and this one simply has no group.
        var drafts = await store.GetDraftsAsync(owner.WorkspacePath, owner.SessionId, ct).ConfigureAwait(true);
        // A draft the overlay sent but could not mark (a store failure there) lives in the surface's unmarked ledger: the agent
        // already has that message, so sending it again from the panel would deliver the same comment twice.
        var unmarked = ReviewSurfaceCore.UnmarkedOf(store);
        var groups = drafts
            .Where(draft => wanted.Contains(draft.Id) && !unmarked.Contains(draft.Id))
            // Two sides of one file are two messages: a base-side comment quotes base lines, and mixing it into the new side's
            // package would hand the agent one path with two coordinate systems.
            .GroupBy(static draft => (draft.FilePath, draft.Side))
            .OrderBy(static group => group.Key.FilePath, StringComparer.Ordinal)
            .ThenBy(static group => group.Key.Side)
            .ToArray();

        var sentFiles = 0;
        var failures = new List<ReviewSendFailure>(groups.Length);
        foreach (var group in groups)
        {
            var fileIds = group.Select(static draft => draft.Id).ToArray();
            if (await SendFileAsync(group.Key.FilePath, fileIds, ct).ConfigureAwait(true) is { } failure)
            {
                failures.Add(failure);
            }
            else
            {
                sentFiles++;
            }
        }

        return new ReviewSendResult(sentFiles, failures.Count, failures);
    }

    /// <summary>
    /// One file: build its message, offer it to the queue, mark its drafts sent. Returns the reason it did not go out, or
    /// null when it did - including the withdrawn case, where "did not go out" is the answer even though the queue had
    /// accepted it for a moment. <paramref name="filePath"/> is empty for the group of comments that are about the review as a
    /// whole: they are no file, but they are still a group of their own and go out as one message like any other.
    /// </summary>
    private async Task<ReviewSendFailure?> SendFileAsync(string filePath, long[] ids, CancellationToken ct)
    {
        var dispatcher = new ReviewDispatcher(store);
        var fileLines = ReadWorktreeLines(owner.WorkspacePath, filePath);
        string? Quote(ReviewComment comment) => QuoteLines(fileLines, comment);
        // Built from this file's ticked drafts only: the message the agent reads is exactly what the panel says it sent.
        var dispatch = await dispatcher.BuildSelectedAsync(ids, liveQuote: fileLines is null ? null : Quote, ct: ct).ConfigureAwait(true);
        if (dispatch is null)
        {
            return new ReviewSendFailure(filePath, ReviewSendProblem.NoDrafts);
        }

        var withdrawn = 0;
        void OnWithdrawn()
        {
            Volatile.Write(ref withdrawn, 1);
            // The queue can withdraw the message while this send still runs or long after it returned. Restoring is
            // idempotent (only a sent row goes back to draft), so both paths may run it: whichever comes second writes
            // nothing, and the one that runs alone still leaves the drafts as drafts.
            _ = RestoreQuietlyAsync(filePath, ids);
        }

        var delivered = services is not null
            ? await services.DeliverAsync(owner.SessionId, dispatch.CommentIds, dispatch.Text, OnWithdrawn, ct).ConfigureAwait(true)
            : send(owner.SessionId, dispatch.Text, OnWithdrawn);
        if (!delivered)
        {
            return new ReviewSendFailure(filePath, ReviewSendProblem.SessionGone);
        }

        IReadOnlyList<ReviewComment> marked;
        try
        {
            // No cancellation token: the message is already in the queue, so the marking has to finish - a cancelled mark
            // would leave rows the agent has seen (and may answer) looking like drafts.
            marked = await store.MarkSentAsync(dispatch.CommentIds, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (ReviewSurfaceCore.IsStoreFailure(exception))
        {
            AppLogs.Review.ZLogWarning($"review send: marking the drafts of {filePath} sent failed: {exception.Message}");
            return new ReviewSendFailure(filePath, ReviewSendProblem.NotMarked);
        }

        if (Volatile.Read(ref withdrawn) != 0)
        {
            return await RestoreAsync(filePath, ids).ConfigureAwait(true);
        }

        // A draft deleted between the read above and the mark is simply not in the batch any more; the message quoted it as
        // it was, and every id that is still a draft went back to sent.
        return marked.Count == dispatch.CommentIds.Count ? null : new ReviewSendFailure(filePath, ReviewSendProblem.NotMarked);
    }

    private const long MaxQuoteFileBytes = 2 * 1024 * 1024;
    private const int QuoteContextLines = 2;

    private static string[]? ReadWorktreeLines(string workspacePath, string filePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        try
        {
            var fullPath = Path.Combine(workspacePath, filePath);
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length > MaxQuoteFileBytes)
            {
                return null;
            }

            return File.ReadAllLines(fullPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string? QuoteLines(string[]? lines, ReviewComment comment)
    {
        if (lines is null || lines.Length == 0 || comment.Region is not null || comment.Side != ReviewCommentSide.Worktree
            || comment.NewLineStart < 1)
        {
            return null;
        }

        var start = Math.Clamp(comment.NewLineStart - QuoteContextLines, 1, lines.Length);
        var end = Math.Clamp(Math.Max(comment.NewLineStart, comment.NewLineEnd) + QuoteContextLines, start, lines.Length);
        return string.Join('\n', lines[(start - 1)..end]);
    }

    /// <summary>Puts a withdrawn file's drafts back and names what happened, so the caller can put it in its status line.</summary>
    private async Task<ReviewSendFailure?> RestoreAsync(string filePath, IReadOnlyList<long> ids)
    {
        try
        {
            await store.RestoreDraftsAsync(ids, CancellationToken.None).ConfigureAwait(false);
            return new ReviewSendFailure(filePath, ReviewSendProblem.Withdrawn);
        }
        catch (Exception exception) when (ReviewSurfaceCore.IsStoreFailure(exception))
        {
            AppLogs.Review.ZLogWarning($"review send: restoring the drafts of {filePath} failed: {exception.Message}");
            return new ReviewSendFailure(filePath, ReviewSendProblem.RestoreFailed);
        }
    }

    /// <summary>The withdrawal that arrives after this send reported: nobody is waiting for a result, so a failure is logged.</summary>
    private async Task RestoreQuietlyAsync(string filePath, IReadOnlyList<long> ids)
    {
        try
        {
            await RestoreAsync(filePath, ids).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Nothing is left to report to: the send this belongs to has already returned its result.
            AppLogs.Review.ZLogWarning($"review send: restoring the drafts of {filePath} failed: {exception.Message}");
        }
    }
}
