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
internal sealed class ReviewCommentsTool(
    GitCli git,
    ReviewStore reviews,
    Func<string, IReadOnlyList<ReviewComment>, CancellationToken, Task<IReadOnlyList<ReviewComment>>>? markStale) : GitToolBase(
    git,
    ReviewCommentsTool.Name,
    "List this session's local review comments (user comments + step-reviewer findings; isolated per session). " +
    "Shows id, location, author, severity, state (with `sent`/`draft` while the comment is open), and `stale` (a reviewer finding counts sent or draft; a user draft is the user's to send or dismiss). " +
    "Open non-stale step-bound reviewer findings block step approval whether sent or draft until `apply` via `review_comment_resolve` or user dismissal (`push_back` stays open; stale/branch-wide findings do not gate). " +
    "Judge all open non-stale comments before editing, then resolve each with `review_comment_resolve`; a reviewer finding, draft or sent, is closed by answering it with `apply` (batch via `run_code` when resolving many). A `push_back` needs a clear, concise plain-words reason for the user to decide on.",
    """
    {"type":"object","properties":{"all":{"type":"boolean","description":"Include resolved and dismissed comments (default false: open only)."}},"additionalProperties":false}
    """,
    ToolSideEffect.ReadOnly)
{
    /// <summary>The tool's name: the read half of the local review-comment flow.</summary>
    public const string Name = "review_comments";

    private const int QueryLimit = 1000;

    private readonly Func<string, IReadOnlyList<ReviewComment>, CancellationToken, Task<IReadOnlyList<ReviewComment>>>? markStale = markStale;

    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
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
        if (markStale is not null)
        {
            comments = await markStale(context.SessionId, comments, ct).ConfigureAwait(false);
        }

        var open = 0;
        var blocking = 0;
        var stale = 0;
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

            if (comment.Stale && comment.Author == ReviewAuthor.Reviewer)
            {
                stale++;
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
            .Append(open.ToString(CultureInfo.InvariantCulture)).Append(" open");
        if (blocking > 0 || stale > 0)
        {
            text.Append(" (");
            if (blocking > 0)
            {
                text.Append(blocking.ToString(CultureInfo.InvariantCulture)).Append(" blocking");
            }

            if (blocking > 0 && stale > 0)
            {
                text.Append(", ");
            }

            if (stale > 0)
            {
                text.Append(stale.ToString(CultureInfo.InvariantCulture)).Append(" stale");
            }

            text.Append(')');
        }

        text.Append(", ").Append((comments.Count - open - dismissed).ToString(CultureInfo.InvariantCulture)).Append(" resolved, ")
            .Append(dismissed.ToString(CultureInfo.InvariantCulture)).Append(" dismissed. ")
            .Append(all ? "Showing all comments.\n" : "Showing open comments; pass all=true to include resolved and dismissed ones.\n")
            .Append("An open, non-stale reviewer finding bound to a step keeps its review from settling until resolving it (apply) or the user dismissing it lifts that; pushing back keeps it open, stale findings do not gate, and user-written comments do not gate the step.\n");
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
                .Append(StateText(comment));
            if (comment.IsOpen)
            {
                // The delivery word only says something while the comment still waits: a resolved or dismissed comment
                // never reads "draft", whether or not it was ever sent.
                text.Append(", ").Append(comment.IsDraft ? "draft" : "sent");
            }

            text.Append(", ")
                .Append(comment.Author == ReviewAuthor.Reviewer ? "reviewer" : "user").Append(", ")
                .Append(SeverityText(comment.Severity));
            if (comment.Stale)
            {
                text.Append(", stale");
            }

            text.Append("] ")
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

        text.Append("\nNext: judge each open non-stale comment first (apply, push_back, or clarify when you cannot judge it), then change code, then review_comment_resolve with your verdict. apply resolves, push_back disputes it until the user decides, clarify asks the user and keeps it open. The reviewer reads the verdict and note in the review panel. A push_back's note must explain in clear, concise plain words why the comment is wrong or out of scope — the user reads it and decides.\n");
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
