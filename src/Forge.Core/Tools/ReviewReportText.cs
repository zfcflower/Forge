using System.Globalization;
using System.Text;
using Forge.Abstractions;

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
    /// <param name="openFindings">The step's open reviewer findings when an approving report arrived; non-empty means the
    /// step is NOT settled: the verdict is approval, but it was not recorded until the findings are closed and the step is
    /// reviewed again.</param>
    /// <param name="blockedRounds">How many approving reports of this step were blocked by open findings so far.</param>
    /// <param name="openFindingsError">Why the open findings of the approving report could not be read, when that read failed.</param>
    /// <param name="stepReview">True for a step review, false for a branch review.</param>
    /// <param name="adoptedCommit">True when the reviewed step is a synthetic adopted commit (<c>commit:&lt;sha&gt;</c>) outside the plan.</param>
    public static string NextStep(
        ReviewVerdict verdict,
        ReviewFixPolicy policy,
        int round,
        IReadOnlyList<BlockingReviewFinding> openFindings,
        int blockedRounds,
        string? openFindingsError,
        bool stepReview,
        bool adoptedCommit)
    {
        if (verdict == ReviewVerdict.Approve)
        {
            var limit = Math.Max(1, policy.MaxRounds);
            if (blockedRounds > limit)
            {
                var readFailure = string.IsNullOrWhiteSpace(openFindingsError)
                    ? string.Empty
                    : " Its open review findings could not be read (" + openFindingsError.Trim() + "): repair the review store (reviews.db).";
                return $"Review verdict: approve, but the {(stepReview ? "step" : "branch")} could not be settled: this approval has been blocked {blockedRounds} times, beyond the limit of {limit}.{readFailure} Stop requesting reviews: summarize the findings that still stand and ask the user with ask_user_question how to proceed."
                    + (stepReview && !adoptedCommit ? " Do not report the step as approved while any reviewer finding on it is open." : string.Empty);
            }

            if (!string.IsNullOrWhiteSpace(openFindingsError))
            {
                return "Review verdict: approve, but the " + (stepReview ? "step" : "branch")
                    + " is NOT settled: its open review findings could not be read (" + openFindingsError.Trim()
                    + "). Repair the review store (reviews.db), then request this " + (stepReview ? "step" : "branch")
                    + "'s review again with spawn_agent (kind \"Reviewer\" and the same review request)."
                    + (stepReview ? " Do not report the step as approved while its open findings are unknown." : string.Empty);
            }

            if (openFindings.Count > 0)
            {
                var count = openFindings.Count.ToString(CultureInfo.InvariantCulture);
                var head = "Review verdict: approve, but the step is NOT settled: " + count
                    + (openFindings.Count == 1 ? " earlier finding on this step is" : " earlier findings on this step are")
                    + " still open in the review panel.";
                var awaiting = 0;
                var ordinary = 0;
                var awaitingIds = new StringBuilder();
                for (var index = 0; index < openFindings.Count; index++)
                {
                    var finding = openFindings[index];
                    if (finding.AwaitsUser)
                    {
                        awaiting++;
                        if (awaitingIds.Length > 0)
                        {
                            awaitingIds.Append(", ");
                        }

                        awaitingIds.Append("[#").Append(finding.Id.ToString(CultureInfo.InvariantCulture)).Append(']');
                    }
                    else
                    {
                        ordinary++;
                    }
                }

                if (awaiting == 0)
                {
                    return head + " Resolve each one you actually addressed with review_comment_resolve (commentId is the number in [#N] from the findings list or from review_comments; batch via run_code when resolving many), then request this step's review again with spawn_agent (kind \"Reviewer\" and the same review request). Do not report the step as approved while any reviewer finding on it is open.";
                }

                var ask = " " + awaiting.ToString(CultureInfo.InvariantCulture)
                    + (awaiting == 1 ? " of them is" : " of them are")
                    + " waiting for the user's decision (" + awaitingIds + "): ask the user with ask_user_question — name each id and your reason — and wait; the user decides, then continue from their answer. Do not retry review_comment_resolve on those findings.";
                var rest = ordinary > 0
                    ? " Resolve the " + ordinary.ToString(CultureInfo.InvariantCulture)
                        + (ordinary == 1 ? " other finding you actually addressed" : " other findings you actually addressed")
                        + " with review_comment_resolve (commentId is the number in [#N] from the findings list or from review_comments; batch via run_code when resolving many). After the user decides, request this step's review again with spawn_agent (kind \"Reviewer\" and the same review request)."
                    : " After the user decides, request this step's review again with spawn_agent (kind \"Reviewer\" and the same review request).";
                return head + ask + rest + " Do not report the step as approved while any reviewer finding on it is open.";
            }

            if (stepReview && !adoptedCommit)
            {
                return "Nothing blocking was found. The step is approved: do not request another review for it until the step changes again, and state in your reply (or the step's verification) what was reviewed and that the review approved.";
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
                    + (stepReview && !adoptedCommit ? " The step is not settled until the findings are resolved or dismissed and it is reviewed again." : string.Empty);
            }

            if (!stepReview)
            {
                return "Address the findings in the working tree, resolve addressed findings via review_comment_resolve (commentId is the number in [#N] from the findings list or from review_comments; batch via run_code when resolving many), then request the same scope review again with spawn_agent (kind Reviewer and the same review request). Scope-review findings do not gate a step; they are the reviewer's findings the user sees in the review panel.";
            }

            var limit = Math.Max(1, policy.MaxRounds);
            if (round < 0)
            {
                return "The automatic fix rounds for this step are over (terminal): stop fixing and do not start another review. Summarize the findings that still stand and ask the user with ask_user_question how to proceed."
                    + (adoptedCommit ? string.Empty : " The step is not settled (changes requested).");
            }

            if (round > limit)
            {
                return $"This was review round {round}, beyond the limit of {limit} automatic fix rounds. Stop fixing and do not start another review: summarize the findings that still stand and ask the user with ask_user_question how to proceed."
                    + (adoptedCommit ? string.Empty : " The step is not settled (changes requested).");
            }

            if (adoptedCommit)
            {
                return "Address the findings in the working tree and resolve addressed findings via review_comment_resolve (commentId is the number in [#N] from the findings list or from review_comments; batch via run_code when resolving many). This commit belongs to no plan step, so there is nothing to reopen; make the fix and commit it, then review the follow-up commit when it appears as a new adopted entry.";
            }

            return "Set this same step back to in_progress with todo_update (that opens a fresh work window for the fix), fix all reviewer findings of this review together, and resolve fixed findings via review_comment_resolve (commentId is the number in [#N] from the findings list or from review_comments; batch via run_code when resolving many). Then mark the step done with todo_update using a fresh summary, verification and commitSubject (the host commits only this step's new delta); the host automatically reviews the step again when you mark it done"
                + (round > 0 ? $" (round {round} of {limit} used)" : string.Empty)
                + ". Do not report the step as approved while any reviewer finding on it remains open.";
        }

        return "The reviewer returned no valid report block, so this review has no verdict and is not an approval: ask for another review of the same change set before relying on it.";
    }

    /// <summary>
    /// The fix package handed to the worker alongside a changes-requested verdict: the step it belongs to, what the worker
    /// claimed, the reviewed change set, and the reviewer's note. The findings themselves follow in the report's findings
    /// list; this block is what tells the worker which step revision the fixes attach to.
    /// </summary>
    public static string FixPackage(TodoItem step, ReviewChangeSet changeSet, string? reviewerNote)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(changeSet);
        var builder = new StringBuilder(320);
        builder.Append("Fix package: step #").Append(step.Id).Append(" \"").Append(step.Title).Append('"');
        if (!string.IsNullOrWhiteSpace(step.Note))
        {
            builder.Append("\nStep note: ").Append(step.Note.Trim());
        }

        if (!string.IsNullOrWhiteSpace(step.Summary))
        {
            builder.Append("\nYour completion summary: ").Append(step.Summary.Trim());
        }

        if (!string.IsNullOrWhiteSpace(step.Verification))
        {
            builder.Append("\nYour verification claim: ").Append(step.Verification.Trim());
        }

        builder.Append("\nChange set under review: ");
        if (changeSet.Commits.Count > 0)
        {
            builder.Append(changeSet.Commits.Count == 1 ? "commit " : "commits ")
                .Append(string.Join(", ", changeSet.Commits.Select(static commit => ReviewPackageText.ShortSha(commit.Sha))));
        }
        else
        {
            builder.Append("working tree");
        }

        if (changeSet.Files.Count > 0)
        {
            builder.Append("; changed paths: ").Append(string.Join(", ", changeSet.Files));
        }

        if (!string.IsNullOrWhiteSpace(reviewerNote))
        {
            builder.Append("\nReviewer note: ").Append(reviewerNote.Trim());
        }

        return builder.ToString();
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
            + Location(finding.Path, finding.StartLine, finding.EndLine)
            + (finding.AwaitsUser ? " (awaiting user decision)" : string.Empty);
    }

    /// <summary>
    /// The open findings an approving report still has to see closed, capped and honest about the rest. Findings waiting for
    /// the user's decision are marked and listed first, so the cap never hides the ones only the user can close.
    /// </summary>
    public static string OpenFindingsBlock(IReadOnlyList<BlockingReviewFinding> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        var awaiting = 0;
        for (var index = 0; index < open.Count; index++)
        {
            if (open[index].AwaitsUser)
            {
                awaiting++;
            }
        }

        var builder = new StringBuilder(96 + Math.Min(open.Count, MaxListedOpenFindings) * 40);
        builder.Append(open.Count > 0 && awaiting == open.Count
            ? "Open findings waiting for the user's decision:"
            : "Open findings still to resolve:");
        var listed = 0;
        for (var index = 0; index < open.Count && listed < MaxListedOpenFindings; index++)
        {
            if (open[index].AwaitsUser)
            {
                builder.Append('\n').Append(OpenFindingLine(open[index]));
                listed++;
            }
        }

        for (var index = 0; index < open.Count && listed < MaxListedOpenFindings; index++)
        {
            if (!open[index].AwaitsUser)
            {
                builder.Append('\n').Append(OpenFindingLine(open[index]));
                listed++;
            }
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
