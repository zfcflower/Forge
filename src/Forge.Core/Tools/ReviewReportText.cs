using System.Globalization;
using System.Text;

namespace Forge.Core.Tools;

/// <summary>What a review ended with. <see cref="Unstructured"/> is never an approval: the reviewer's report block was missing or invalid.</summary>
public enum ReviewVerdict
{
    // The numbers are stored (the step review ledger in reviews.db): never renumber, only append.
    Unstructured = 0,
    Approve = 1,
    RequestChanges = 2,
}

/// <summary>
/// The text half of a review report: the verdict head line, the next-step instruction the caller must follow, concrete
/// finding lines carrying the review-comment ids the caller resolves, and the clamp of the reviewer's raw text. The verdict
/// itself comes from <see cref="ReviewReportParser"/>.
/// </summary>
public static class ReviewReportText
{
    /// <summary>Cap on the reviewer's text in an unstructured report; past this it did not follow its format.</summary>
    public const int MaxReviewChars = 8_000;

    /// <summary>How many open findings an approval-blocked report lists before counting the rest.</summary>
    private const int MaxListedOpenFindings = 5;

    /// <summary>First line of the tool result: "verdict: approve" / "verdict: request changes" / "verdict: unstructured".</summary>
    public static string VerdictLine(ReviewVerdict verdict) => verdict switch
    {
        ReviewVerdict.Approve => "verdict: approve",
        ReviewVerdict.RequestChanges => "verdict: request changes",
        _ => "verdict: unstructured",
    };

    /// <summary>What the caller must do next, per verdict (2 sentences max).</summary>
    /// <param name="verdict">What the reviewer's report block said.</param>
    /// <param name="policy">The auto-fix settings, read on every result.</param>
    /// <param name="round">How many non-approving review rounds the step already has.</param>
    /// <param name="blockedByOpenFindings">
    /// How many open reviewer findings of the same step still stood when an approving report arrived. Non-zero means the
    /// step is NOT settled: the verdict is approval, but the verdict was not recorded until the findings are closed and the
    /// step is reviewed again.
    /// </param>
    /// <param name="openFindingsError">Why the open findings of the approving report could not be read, when that read failed.</param>
    /// <param name="stepReview">True for a step review, false for a branch review.</param>
    /// <param name="adoptedCommit">True when the reviewed step is a synthetic adopted commit (<c>commit:&lt;sha&gt;</c>) outside the plan.</param>
    public static string NextStep(
        ReviewVerdict verdict,
        ReviewFixPolicy policy,
        int round,
        int blockedByOpenFindings,
        string? openFindingsError,
        bool stepReview,
        bool adoptedCommit)
    {
        if (verdict == ReviewVerdict.Approve)
        {
            if (!string.IsNullOrWhiteSpace(openFindingsError))
            {
                return "Review verdict: approve, but the " + (stepReview ? "step" : "branch")
                    + " is NOT settled: its open review findings could not be read (" + openFindingsError.Trim()
                    + "). Repair the review store (reviews.db), then request this " + (stepReview ? "step" : "branch")
                    + "'s review again with spawn_agent (kind \"Reviewer\" and the same review request)."
                    + (stepReview ? " Do not mark the step done while its open findings are unknown." : string.Empty);
            }

            if (blockedByOpenFindings > 0)
            {
                var count = blockedByOpenFindings.ToString(CultureInfo.InvariantCulture);
                return "Review verdict: approve, but the step is NOT settled: " + count
                    + (blockedByOpenFindings == 1 ? " earlier finding on this step is" : " earlier findings on this step are")
                    + " still open in the review panel. Resolve each one you actually addressed with review_comment_resolve (inside run_code as `new ReviewCommentResolveRequest(commentId, \"apply\", note)` when run_code is active; commentId is the number in [#N] from the findings list, or call review_comments / `new ReviewCommentsRequest()`), then request this step's review again with spawn_agent (kind \"Reviewer\" and the same review request). Do not mark the step done while any reviewer finding on it is open.";
            }

            return stepReview
                ? "Nothing blocking was found. State in the step's verification (or in your reply) what was reviewed and that the review approved."
                : "Nothing blocking was found. State in your reply what was reviewed and that the review approved.";
        }

        if (verdict == ReviewVerdict.RequestChanges)
        {
            if (!policy.AutoFix)
            {
                return "Do not fix these findings on your own. Report them to the user, with the verdict, and wait for their decision; do not start another review until they ask for it."
                    + (stepReview && !adoptedCommit ? " Do not report the step as done." : string.Empty);
            }

            if (!stepReview)
            {
                return "Address the findings in the working tree, resolve addressed findings via review_comment_resolve (inside run_code as `new ReviewCommentResolveRequest(commentId, \"apply\", note)` when run_code is active; commentId is the number in [#N] from the findings list, or call review_comments / `new ReviewCommentsRequest()`), then review the change set again with spawn_agent (kind Reviewer and the same review request). Branch-review findings are recorded as notes and do not gate a step.";
            }

            if (adoptedCommit)
            {
                return "Address the findings in the working tree and resolve addressed findings via review_comment_resolve (inside run_code as `new ReviewCommentResolveRequest(commentId, \"apply\", note)` when run_code is active; commentId is the number in [#N] from the findings list, or call review_comments / `new ReviewCommentsRequest()`). This commit belongs to no plan step, so there is nothing to reopen; make the fix and commit it, then review the follow-up commit when it appears as a new adopted entry.";
            }

            if (round < 0)
            {
                return "The automatic fix rounds for this step are over (terminal): stop fixing and do not start another review. Summarize the findings that still stand and ask the user with ask_user_question how to proceed. Do not report the step as done.";
            }

            if (round > Math.Max(1, policy.MaxRounds))
            {
                return $"This was review round {round}, beyond the limit of {Math.Max(1, policy.MaxRounds)} automatic fix rounds. Stop fixing and do not start another review: summarize the findings that still stand and ask the user with ask_user_question how to proceed. Do not report the step as done.";
            }

            return "Fix all reviewer findings of this review together in the working tree (do not commit manually — marking the step done commits it), resolve fixed findings via review_comment_resolve (inside run_code as `new ReviewCommentResolveRequest(commentId, \"apply\", note)` when run_code is active; commentId is the number in [#N] from the findings list, or call review_comments / `new ReviewCommentsRequest()`), then review the change set again with spawn_agent (kind Reviewer and the same review request)"
                + (round > 0 ? $" (round {round} of {Math.Max(1, policy.MaxRounds)} used)" : string.Empty)
                + ". Do not report the step as done while any reviewer finding on it remains open.";
        }

        return "The reviewer returned no valid report block, so this review has no verdict and is not an approval: ask for another review of the same change set before relying on it.";
    }

    /// <summary>One finding line for the caller's report, carrying the review-comment id when the store kept one.</summary>
    public static string FindingLine(
        long? commentId,
        string? path,
        int? startLine,
        int? endLine,
        ReviewFindingSeverity severity,
        string body)
    {
        var id = commentId is { } value
            ? "[#" + value.ToString(CultureInfo.InvariantCulture) + "] "
            : "(not recorded) ";
        var weight = severity switch
        {
            ReviewFindingSeverity.Blocking => "blocking",
            ReviewFindingSeverity.Major => "major",
            ReviewFindingSeverity.Minor => "minor",
            _ => "note",
        };
        return "- " + id + weight + " " + Location(path, startLine, endLine) + " — " + body.ReplaceLineEndings(" ");
    }

    /// <summary>One line naming an open finding that still holds the step back: review comment id and location.</summary>
    public static string OpenFindingLine(BlockingReviewFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        return "- [#" + finding.Id.ToString(CultureInfo.InvariantCulture) + "] "
            + Location(finding.Path, finding.StartLine, finding.EndLine);
    }

    /// <summary>The open findings an approving report still has to see closed, capped and honest about the rest.</summary>
    public static string OpenFindingsBlock(IReadOnlyList<BlockingReviewFinding> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        var builder = new StringBuilder(96 + Math.Min(open.Count, MaxListedOpenFindings) * 40);
        builder.Append("Open findings still to resolve:");
        var listed = Math.Min(open.Count, MaxListedOpenFindings);
        for (var index = 0; index < listed; index++)
        {
            builder.Append('\n').Append(OpenFindingLine(open[index]));
        }

        if (open.Count > listed)
        {
            builder.Append("\n... and ")
                .Append((open.Count - listed).ToString(CultureInfo.InvariantCulture))
                .Append(" more in review_comments");
        }

        return builder.ToString();
    }

    private static string Location(string? path, int? startLine, int? endLine)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "review-level";
        }

        var text = path.Trim();
        if (startLine is { } start)
        {
            text += ":" + start.ToString(CultureInfo.InvariantCulture);
            if (endLine is { } end && end != start)
            {
                text += "-" + end.ToString(CultureInfo.InvariantCulture);
            }
        }

        return text;
    }

    /// <summary>The reviewer's text, capped at <see cref="MaxReviewChars"/> on a line boundary, with a note when it was cut.</summary>
    public static string Clamp(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (text.Length <= MaxReviewChars)
        {
            return text;
        }

        var cut = text.LastIndexOf('\n', MaxReviewChars - 1, MaxReviewChars);
        var shown = cut <= 0 ? MaxReviewChars : cut;
        if (shown > 0 && char.IsHighSurrogate(text[shown - 1]))
        {
            shown--;
        }

        return new StringBuilder(shown + 160)
            .Append(text, 0, shown)
            .Append("\n[the review was cut: it is ")
            .Append(text.Length.ToString(CultureInfo.InvariantCulture))
            .Append(" characters long and only the first ")
            .Append(shown.ToString(CultureInfo.InvariantCulture))
            .Append(" fit in this result]")
            .ToString();
    }
}
