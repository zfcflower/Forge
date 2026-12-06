using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>
/// Lists the local review comments of this session's review panel, so the agent can work through them: the ones the user
/// wrote and the findings a reviewer recorded are one object, each with an author, a severity and a state. A comment belongs
/// to the session that wrote it, never to the worktree: the root session and its agent sessions share one worktree and each
/// sees only its own comments, keyed like the review panel by workspace path plus session id.
/// </summary>
internal sealed class ReviewCommentsTool(GitCli git, ReviewStore reviews) : GitToolBase(
    git,
    ReviewCommentsTool.Name,
    "List the local review comments of this session: the ones the user wrote in the review panel and the findings a reviewer " +
    "recorded for a step, as one kind of object with id, file:lines, author (user or reviewer), severity (note, minor, " +
    "major, blocking) and state (open, disputed, awaiting an answer, resolved, dismissed), whether it was already sent (a " +
    "draft is not yet addressed to you: do not act on drafts unless asked), the base commit it was written against and the " +
    "text. A major or blocking comment that is still open blocks its step: the step cannot be completed until it is " +
    "resolved (apply) or dismissed by the user, and pushing back keeps it open and blocking. Only a comment bound to a " +
    "step can be blocking: one about the branch as a whole is always a note and holds nothing back. A comment belongs to the " +
    "session that wrote it: another session in the same worktree – the root session and its agent sessions share one – " +
    "keeps its own comments, which are neither listed here nor answerable from this session. " +
    "Open comments only by default; all=true includes resolved and dismissed ones. Judge every comment first (apply, " +
    "push_back or clarify), then change code, then close each one with review_comment_resolve. A comment can also point at " +
    "a region of a file that has no lines - an image rectangle, a table block, a notebook cell - which is printed instead " +
    "of a line range. Read-only.",
    """
    {"type":"object","properties":{"all":{"type":"boolean","description":"Also list resolved and dismissed comments; default false (open comments only)."}},"additionalProperties":false}
    """,
    ToolSideEffect.ReadOnly)
{
    /// <summary>The tool's name: the read half of the local review-comment flow.</summary>
    public const string Name = "review_comments";

    private const int QueryLimit = 1000;

    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        GitToolJson.EnsureObject(arguments, "all");
        var all = GitToolJson.Boolean(arguments, "all", false);
        if (string.IsNullOrWhiteSpace(context.SessionId))
        {
            // Without a session the query would lose its scope and list every session's comments in this worktree.
            return new ToolResult(
                $"{Definition.Name} needs a session: a local review comment belongs to the session that wrote it.",
                IsError: true);
        }

        var comments = await reviews.QueryAsync(
            new ReviewQuery
            {
                WorkspacePath = context.WorkingDirectory,
                SessionId = context.SessionId,
                Limit = QueryLimit,
            },
            ct).ConfigureAwait(false);

        var open = 0;
        var blocking = 0;
        var dismissed = 0;
        foreach (var comment in comments)
        {
            if (comment.State == ReviewCommentState.Dismissed)
            {
                dismissed++;
            }

            if (!comment.IsOpen)
            {
                continue;
            }

            open++;
            if (comment.IsBlocking)
            {
                blocking++;
            }
        }

        var shown = comments
            .Where(comment => all || comment.IsOpen)
            .OrderBy(static comment => comment.FilePath, StringComparer.Ordinal)
            .ThenBy(static comment => comment.NewLineStart)
            .ThenBy(static comment => comment.Id)
            .ToArray();

        var text = new StringBuilder(512);
        text.Append("Local review comments: ")
            .Append(open.ToString(CultureInfo.InvariantCulture)).Append(" open")
            .Append(blocking > 0 ? " (" + blocking.ToString(CultureInfo.InvariantCulture) + " blocking)" : string.Empty)
            .Append(", ").Append((comments.Count - open - dismissed).ToString(CultureInfo.InvariantCulture)).Append(" resolved, ")
            .Append(dismissed.ToString(CultureInfo.InvariantCulture)).Append(" dismissed. ")
            .Append(all ? "Showing all comments.\n" : "Showing open comments; pass all=true to include resolved and dismissed ones.\n")
            .Append("A comment with severity major or blocking blocks its step while it is open: only resolving it (apply) or the user dismissing it lifts that, and pushing back keeps it open.\n");
        if (comments.Count >= QueryLimit)
        {
            text.Append("Only the newest ").Append(QueryLimit.ToString(CultureInfo.InvariantCulture))
                .Append(" comments are read; older ones are not listed.\n");
        }

        if (shown.Length == 0)
        {
            text.Append(comments.Count == 0 ? "\nThere are no local review comments.\n" : "\nThere are no open local review comments.\n");
            return new ToolResult(text.ToString());
        }

        foreach (var comment in shown)
        {
            text.Append("\nComment ").Append(comment.Id.ToString(CultureInfo.InvariantCulture)).Append(" [")
                .Append(StateText(comment)).Append(", ")
                .Append(comment.Status == ReviewCommentStatus.Sent ? "sent" : "draft").Append(", ")
                .Append(comment.Author == ReviewAuthor.Reviewer ? "reviewer" : "user").Append(", ")
                .Append(SeverityText(comment.Severity)).Append("] ")
                .Append(comment.FilePath).Append(':').Append(Lines(comment))
                .Append(" · ").Append(Timestamp(comment.CreatedAt));
            if (!string.IsNullOrWhiteSpace(comment.BaseCommit))
            {
                text.Append(" · base ").Append(Short(comment.BaseCommit));
            }

            text.Append('\n');
            foreach (var line in comment.Body.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'))
            {
                text.Append("     ").Append(line).Append('\n');
            }

            if (!string.IsNullOrWhiteSpace(comment.ReplyVerdict))
            {
                text.Append("     your earlier answer (").Append(comment.ReplyVerdict).Append("): ")
                    .Append((comment.ReplyText ?? string.Empty).ReplaceLineEndings(" ")).Append('\n');
            }
        }

        text.Append("\nNext: judge each comment first (apply, push_back, or clarify when you cannot judge it), then change code, then review_comment_resolve with your verdict. apply resolves, push_back disputes it until the user decides, clarify asks the user and keeps it open. The reviewer reads the verdict and note in the review panel.\n");
        return new ToolResult(text.ToString());
    }

    /// <summary>A local comment's time as the model reads it; a comment without one says so instead of showing a zero.</summary>
    private static string Timestamp(DateTimeOffset? value) =>
        value is { } at ? at.UtcDateTime.ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture) : "unknown time";

    /// <summary>The seven-character form of a commit sha, or <c>?</c> when there is none.</summary>
    private static string Short(string? sha) =>
        string.IsNullOrEmpty(sha) ? "?" : sha.Length <= 7 ? sha : sha[..7];

    /// <summary>The state as the agent reads it: open, disputed, awaiting an answer, resolved or dismissed.</summary>
    private static string StateText(ReviewComment comment) => comment.State switch
    {
        ReviewCommentState.Dismissed => "dismissed",
        ReviewCommentState.Disputed => "disputed",
        ReviewCommentState.Awaiting => "awaiting an answer",
        _ => comment.IsResolved ? "resolved" : "open",
    };

    private static string SeverityText(ReviewSeverity severity) => severity switch
    {
        ReviewSeverity.Blocking => "blocking",
        ReviewSeverity.Major => "major",
        ReviewSeverity.Minor => "minor",
        _ => "note",
    };

    /// <summary>
    /// Where the comment points: a line range, the region of a rich file, or the review as a whole. A region comment stores no
    /// line numbers, so printing "0" for it would name a line that does not exist.
    /// </summary>
    private static string Lines(ReviewComment comment) => comment.IsRegion
        ? comment.Region!.Describe()
        : comment.NewLineEnd == comment.NewLineStart
            ? comment.NewLineStart.ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{comment.NewLineStart}-{comment.NewLineEnd}");
}
