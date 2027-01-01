using System.Globalization;
using System.Text;

namespace Forge.Workspace;

/// <summary>The message text produced for a send, plus the comments it covers.</summary>
public sealed record ReviewDispatch(string Text, IReadOnlyList<long> CommentIds);

/// <summary>
/// Turns review comments into the Markdown message an agent receives. Comments are quoted from the diff with a
/// few context lines, rendered in a stable order, and marked sent once the text has been produced.
/// </summary>
public sealed class ReviewDispatcher
{
    private readonly ReviewStore store;

    public ReviewDispatcher(ReviewStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
    }

    public async Task<ReviewDispatch?> BuildSingleAsync(
        long commentId,
        IReadOnlyList<FileDiff>? diff = null,
        int contextLines = 2,
        Func<ReviewComment, string?>? liveQuote = null,
        CancellationToken ct = default)
    {
        var comment = await store.GetAsync(commentId, ct).ConfigureAwait(false);
        if (comment is null)
        {
            return null;
        }

        return new ReviewDispatch(Render([comment], diff, contextLines, numbered: false, heading: "Review comment", liveQuote), [comment.Id]);
    }

    public async Task<ReviewDispatch?> SendSingleAsync(
        long commentId,
        IReadOnlyList<FileDiff>? diff = null,
        int contextLines = 2,
        CancellationToken ct = default)
    {
        var dispatch = await BuildSingleAsync(commentId, diff, contextLines, ct: ct).ConfigureAwait(false);
        if (dispatch is null)
        {
            return null;
        }

        await store.MarkSentAsync(dispatch.CommentIds, ct).ConfigureAwait(false);
        return dispatch;
    }

    public Task<ReviewDispatch?> BuildAllAsync(
        string workspacePath,
        string sessionId,
        IReadOnlyList<FileDiff>? diff = null,
        int contextLines = 2,
        CancellationToken ct = default) =>
        BuildManyAsync(workspacePath, sessionId, null, diff, contextLines, null, ct);

    /// <summary>One message with only the drafts of <paramref name="filePath"/>; marks nothing sent.</summary>
    /// <param name="workspacePath">The workspace the drafts belong to.</param>
    /// <param name="sessionId">The session the drafts belong to.</param>
    /// <param name="filePath">
    /// One file's path, or an empty string for the comments that are about the revision and no file at all (a
    /// <see cref="ReviewCommentKind.Review"/> row is stored with an empty path, so it is its own group).
    /// </param>
    /// <param name="liveQuote">The surface's own quote of the commented code, when it has one.</param>
    /// <param name="ct">Cancels the read.</param>
    public Task<ReviewDispatch?> BuildFileAsync(
        string workspacePath,
        string sessionId,
        string filePath,
        Func<ReviewComment, string?>? liveQuote = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        return BuildManyAsync(workspacePath, sessionId, filePath, null, 2, liveQuote, ct);
    }

    public async Task<ReviewDispatch?> SendAllAsync(
        string workspacePath,
        string sessionId,
        IReadOnlyList<FileDiff>? diff = null,
        int contextLines = 2,
        CancellationToken ct = default)
    {
        var dispatch = await BuildManyAsync(workspacePath, sessionId, null, diff, contextLines, null, ct).ConfigureAwait(false);
        if (dispatch is null)
        {
            return null;
        }

        await store.MarkSentAsync(dispatch.CommentIds, ct).ConfigureAwait(false);
        return dispatch;
    }

    /// <summary>
    /// One message from exactly these drafts, in the order <see cref="BuildFileAsync"/> would use. The panel's multi-select sends
    /// what the user ticked: building a file's whole draft set would quote (and deliver) drafts nobody chose, and then either
    /// mark them sent without a decision or leave them as drafts that get delivered twice.
    /// </summary>
    public async Task<ReviewDispatch?> BuildSelectedAsync(
        IReadOnlyList<long> ids,
        IReadOnlyList<FileDiff>? diff = null,
        int contextLines = 2,
        Func<ReviewComment, string?>? liveQuote = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return null;
        }

        var comments = new List<ReviewComment>(ids.Count);
        foreach (var id in ids)
        {
            if (await store.GetAsync(id, ct).ConfigureAwait(false) is { } comment)
            {
                comments.Add(comment);
            }
        }

        if (comments.Count == 0)
        {
            return null;
        }

        var ordered = comments
            .OrderBy(static comment => comment.FilePath, StringComparer.Ordinal)
            .ThenBy(static comment => comment.NewLineStart)
            .ThenBy(static comment => comment.Id)
            .ToArray();
        var selected = ordered.Select(static comment => comment.Id).ToArray();
        var heading = $"Review comments ({ordered.Length.ToString(CultureInfo.InvariantCulture)})";
        return new ReviewDispatch(Render(ordered, diff, contextLines, numbered: true, heading, liveQuote), selected);
    }

    private async Task<ReviewDispatch?> BuildManyAsync(
        string workspacePath,
        string sessionId,
        string? filePath,
        IReadOnlyList<FileDiff>? diff,
        int contextLines,
        Func<ReviewComment, string?>? liveQuote,
        CancellationToken ct)
    {
        var drafts = filePath is null || filePath.Length == 0
            ? await store.GetDraftsAsync(workspacePath, sessionId, ct).ConfigureAwait(false)
            : await store.GetDraftsAsync(workspacePath, sessionId, filePath, ct).ConfigureAwait(false);
        if (filePath is { Length: 0 })
        {
            // The empty path is the group of the comments about no file: the store keeps those rows apart by their empty path,
            // and the scope-wide read above has just brought them in with the line comments.
            drafts = [.. drafts.Where(static draft => draft.FilePath.Length == 0)];
        }

        if (drafts.Count == 0)
        {
            return null;
        }

        var ordered = drafts
            .OrderBy(static comment => comment.FilePath, StringComparer.Ordinal)
            .ThenBy(static comment => comment.NewLineStart)
            .ThenBy(static comment => comment.Id)
            .ToArray();
        var ids = ordered.Select(static comment => comment.Id).ToArray();
        var heading = $"Review comments ({ordered.Length.ToString(CultureInfo.InvariantCulture)})";
        return new ReviewDispatch(Render(ordered, diff, contextLines, numbered: true, heading, liveQuote), ids);
    }

    private static string Render(
        IReadOnlyList<ReviewComment> comments,
        IReadOnlyList<FileDiff>? diff,
        int contextLines,
        bool numbered,
        string heading,
        Func<ReviewComment, string?>? liveQuote = null)
    {
        var builder = new StringBuilder();
        builder.Append("## ").Append(heading).Append('\n');
        for (var index = 0; index < comments.Count; index++)
        {
            var comment = comments[index];
            builder.Append('\n');
            builder.Append("### ");
            if (numbered)
            {
                builder.Append((index + 1).ToString(CultureInfo.InvariantCulture)).Append(". ");
            }

            builder.Append(LineRange(comment))
                .Append(" [rc/")
                .Append(comment.Id.ToString(CultureInfo.InvariantCulture))
                .Append("]\n");
            if (!string.IsNullOrWhiteSpace(comment.BaseCommit))
            {
                builder.Append("base: `").Append(comment.BaseCommit).Append("`\n");
            }

            var live = liveQuote?.Invoke(comment);
            var file = FindFile(diff, comment.FilePath);
            var quote = live is not null || file is null ? null : comment.Anchor?.Quote(file, contextLines);
            if (live is not null)
            {
                var liveFence = FenceFor(live);
                builder.Append('\n')
                    .Append(liveFence).Append("text\n")
                    .Append(live).Append('\n')
                    .Append(liveFence).Append('\n');
            }
            else if (quote is not null)
            {
                var fence = FenceFor(quote.Text);
                builder.Append('\n')
                    .Append(fence).Append("diff\n")
                    .Append(quote.Text).Append('\n')
                    .Append(fence).Append('\n');
                if (quote.State != DiffAnchorState.Exact)
                {
                    builder.Append("\n> Lines may have shifted since this comment was written.\n");
                }
            }

            builder.Append('\n').Append(comment.Body.TrimEnd()).Append('\n');
        }

        builder.Append("\nJudge each comment against the code first, then resolve each one with `review_comment_resolve` (`apply` after fixing; `push_back` with the concrete evidence in a plain-words reason; `clarify` with a question).");
        return builder.ToString().TrimEnd() + "\n";
    }

    private static string LineRange(ReviewComment comment)
    {
        // A region comment names the part of the file it is about instead of a line range: an image has no lines, a table has cells
        // and a notebook has cells, so the position is geometry the agent can open the file and look at.
        if (comment.Region is { } region)
        {
            return $"`{comment.FilePath}` ({region.Describe()})";
        }

        // A comment about the review as a whole hangs on no file and no line (it is stored with an empty path and lines 0), and
        // printing "`:0`" for it would name a position that does not exist.
        if (comment.FilePath.Length == 0 || comment.NewLineStart < 1)
        {
            return "**whole change set**";
        }

        var range = comment.NewLineStart == comment.NewLineEnd
            ? comment.NewLineStart.ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{comment.NewLineStart}-{comment.NewLineEnd}");
        // A base-side comment counts the old side's lines, so the range alone would read as the new file's. Unanchored on
        // purpose (see the review surface): the side is the one thing about it the reader cannot infer.
        var label = $"`{comment.FilePath}:{range}`";
        return comment.Side == ReviewCommentSide.Base ? label + " (old side)" : label;
    }

    private static FileDiff? FindFile(IReadOnlyList<FileDiff>? diff, string path)
    {
        if (diff is null)
        {
            return null;
        }

        foreach (var file in diff)
        {
            if (string.Equals(file.Path, path, StringComparison.Ordinal))
            {
                return file;
            }
        }

        return null;
    }

    private static string FenceFor(string text)
    {
        var fence = "```";
        while (text.Contains(fence, StringComparison.Ordinal))
        {
            fence += "`";
        }

        return fence;
    }
}
