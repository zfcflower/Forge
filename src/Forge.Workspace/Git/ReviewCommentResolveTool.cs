using System.Globalization;
using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;

namespace Forge.Workspace;

/// <summary>
/// Answers one local review comment of this session: apply resolves it, push_back disputes it (it stays open until the user
/// decides) and clarify asks the user and keeps it open as awaiting an answer.
/// </summary>
internal sealed class ReviewCommentResolveTool(GitCli git, ReviewStore reviews) : GitToolBase(
    git,
    ReviewCommentResolveTool.Name,
    "Answer one local review comment of this session, sent or a reviewer finding still in draft (`apply` resolves after fixing; `push_back` with `note` disputes it until the user decides; `clarify` with `note` asks the user and stays open). " +
    "A `push_back` `note` must explain in clear, concise plain words (no jargon) why the comment is wrong or out of scope: the user reads it and decides. " +
    "Refuses user-written drafts, other sessions' comments, and `disputed` comments; on resolved/dismissed, `apply` is a no-op and `push_back`/`clarify` fail. " +
    "Call directly for one comment, or batch multiple via `run_code` (`Tools.WhenAll`).",
    """
    {"type":"object","properties":{"commentId":{"type":"integer","description":"Comment id: the number in `[#N]` from the review report, or an id from `review_comments`."},"verdict":{"type":"string","enum":["apply","push_back","clarify"],"description":"Resolution verdict."},"note":{"type":"string","description":"Summary of the fix (`apply`) or your reason/question in clear, concise plain words (required for `push_back`/`clarify`; the user reads a `push_back` reason and decides)."}},"required":["commentId","verdict"],"additionalProperties":false}
    """,
    ToolSideEffect.Write)
{
    /// <summary>The tool's name: the write half of the local review-comment flow.</summary>
    public const string Name = "review_comment_resolve";

    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {

        var id = ReadId(arguments);
        var verdictText = GitToolJson.RequiredString(arguments, "verdict");
        if (!TryParseVerdict(verdictText, out var verdict))
        {
            return new ToolResult(
                ToolArgumentError.Refusal(
                    Definition.Name,
                    $"Unknown verdict '{verdictText}'; use apply, push_back or clarify."),
                IsError: true);
        }

        var note = GitToolJson.String(arguments, "note")?.Trim();
        if (verdict == ReviewVerdict.PushBack && string.IsNullOrEmpty(note))
        {
            return new ToolResult(
                ToolArgumentError.Refusal(
                    Definition.Name,
                    "push_back needs 'note': explain in clear, concise plain words why the comment is wrong or out of scope — the user reads it and decides."),
                IsError: true);
        }

        if (verdict == ReviewVerdict.Clarify && string.IsNullOrEmpty(note))
        {
            return new ToolResult(
                ToolArgumentError.Refusal(
                    Definition.Name,
                    "clarify needs 'note' with your question: the reviewer reads it in the review panel, and without it there is nothing to answer."),
                IsError: true);
        }

        // Observed, never assumed: the comment is read now. One written in another session of the same worktree (the root
        // session and its agent sessions share one) is answered exactly like a missing id, so its existence does not leak.
        var comment = await reviews.GetAsync(id, ct).ConfigureAwait(false);
        var idText = id.ToString(CultureInfo.InvariantCulture);
        if (comment is null || !string.Equals(comment.SessionId, context.SessionId, StringComparison.Ordinal))
        {
            return new ToolResult($"There is no local review comment {idText}. Use the number in [#N] from the review report or copy the id from review_comments.", IsError: true);
        }

        if (!WorkspacePaths.Equals(comment.WorkspacePath, context.WorkingDirectory))
        {
            return new ToolResult(
                $"Review comment {idText} belongs to another workspace and cannot be resolved from this session.",
                IsError: true);
        }

        if (comment.State == ReviewCommentState.Dismissed)
        {
            // Dismissed is the user's own decision, not an unresolved comment waiting for an answer: applying has nothing to
            // do, and a dispute or a question would put a comment the user already rejected back in the queue.
            return verdict == ReviewVerdict.Apply
                ? new ToolResult($"Review comment {idText} was dismissed by the user: there is nothing to do.")
                : new ToolResult($"Review comment {idText} was dismissed by the user; a dismissed comment takes no answer.", IsError: true);
        }

        if (comment.IsResolved)
        {
            return verdict == ReviewVerdict.Apply
                ? new ToolResult($"Review comment {idText} is already resolved. Nothing to do.")
                : new ToolResult(
                    $"Review comment {idText} is already resolved; a question on a resolved comment is not shown as open. Ask the user in your answer instead.",
                    IsError: true);
        }

        // A step review with auto-fix off stores its findings as drafts that still gate the step's approval, so a reviewer
        // draft is answerable; only a draft the user wrote in the panel is theirs to send or dismiss.
        if (comment.IsDraft && comment.Author == ReviewAuthor.User)
        {
            return new ToolResult(
                $"Review comment {idText} is still a draft: it was never sent to the reviewer, so there is no answer to give " +
                "and nothing to resolve.",
                IsError: true);
        }

        if (comment.State == ReviewCommentState.Disputed)
        {
            // The user has not decided yet whether the agent's push back stands. An agent that could apply on top of its own
            // dispute would decide for them, and the panel's two adjudication buttons would be the only place that decision
            // was ever made - so this one waits for the person.
            return new ToolResult(
                $"Review comment {idText} is waiting for the user's decision on your push back: only the user can close it.",
                IsError: true);
        }

        // One write per answer: the reply and the state it implies (apply resolves and clears a dispute, push_back disputes,
        // clarify awaits), so the panel never reads half an answer and one tool call raises one change event.
        var verdictName = VerdictName(verdict);
        var resolve = verdict == ReviewVerdict.Apply;
        if (!await reviews.SetReplyAsync(id, verdictName, note, resolve, ct).ConfigureAwait(false))
        {
            return new ToolResult($"Review comment {idText} disappeared before it could be answered.", IsError: true);
        }

        var place = $"({comment.FilePath}:{comment.NewLineStart.ToString(CultureInfo.InvariantCulture)})";
        var result = verdict switch
        {
            ReviewVerdict.Apply => $"Resolved review comment {idText} {place}, verdict {verdictName}.",
            ReviewVerdict.PushBack => $"Disputed review comment {idText} {place}; it stays open until the user decides whether the push back stands.",
            _ => $"Asked for clarification on review comment {idText} {place}; it stays open until the reviewer answers.",
        };
        return new ToolResult(string.IsNullOrEmpty(note) ? result : result + "\nNote: " + note);
    }

    /// <summary>What the agent concluded about one local review comment. Decided before any code is touched.</summary>
    private enum ReviewVerdict
    {
        /// <summary>The comment is right; the change was made.</summary>
        Apply,

        /// <summary>The comment is wrong or out of scope; the note says why and the comment stays open.</summary>
        PushBack,

        /// <summary>The comment cannot be judged yet; the note is the question and the comment stays open.</summary>
        Clarify,
    }

    /// <summary>Parses a wire name exactly (lower case); anything else is not a verdict.</summary>
    private static bool TryParseVerdict(ReadOnlySpan<char> text, out ReviewVerdict verdict)
    {
        if (text.SequenceEqual("apply"))
        {
            verdict = ReviewVerdict.Apply;
            return true;
        }

        if (text.SequenceEqual("push_back"))
        {
            verdict = ReviewVerdict.PushBack;
            return true;
        }

        if (text.SequenceEqual("clarify"))
        {
            verdict = ReviewVerdict.Clarify;
            return true;
        }

        verdict = ReviewVerdict.Clarify;
        return false;
    }

    /// <summary>The wire name of a verdict: <c>apply</c>, <c>push_back</c> or <c>clarify</c>.</summary>
    private static string VerdictName(ReviewVerdict verdict) => verdict switch
    {
        ReviewVerdict.Apply => "apply",
        ReviewVerdict.PushBack => "push_back",
        _ => "clarify",
    };

    private static long ReadId(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("commentId", out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var id)
            || id <= 0)
        {
            throw new ToolArgumentException("'commentId' must be a positive integer (the number in [#N] from the review report, or the id from review_comments).");
        }

        return id;
    }
}
