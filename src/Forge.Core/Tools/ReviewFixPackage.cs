using System.Text;
using Forge.Abstractions;

namespace Forge.Core.Tools;

/// <summary>One structured fix request handed to the worker session after a user-triggered step review asked for changes.</summary>
public sealed record ReviewFixPackage(
    string SessionId,
    string ParentAgentId,
    string StepId,
    string Text);

internal static class ReviewFixPackageText
{
    public static string Build(
        TodoItem step,
        ReviewChangeSet changeSet,
        ReviewReport report,
        IReadOnlyList<RecordedReviewFinding>? recorded)
    {
        var builder = new StringBuilder(512);
        builder.Append(ReviewReportText.VerdictLine(ReviewVerdict.RequestChanges)).Append('\n');
        if (AdoptedCommitItem.TryParseId(step.Id, out var adoptedSha))
        {
            builder.Append("Review of commit ").Append(AdoptedCommitItem.ShortSha(adoptedSha)).Append(" \"").Append(step.Title)
                .Append("\" requested changes. Fix every finding below in this worktree and resolve each one you addressed with ")
                .Append("review_comment_resolve (inside run_code as `new ReviewCommentResolveRequest(commentId, \"apply\", note)` when run_code is active). This commit belongs to no plan step, so there is nothing to ")
                .Append("reopen; make the fix and commit it, and leave unrelated commits untouched.");
        }
        else
        {
            builder.Append("Review of step #").Append(step.Id).Append(" \"").Append(step.Title)
                .Append("\" requested changes. Fix every finding below in this worktree, resolve each one you addressed with ")
                .Append("review_comment_resolve (inside run_code as `new ReviewCommentResolveRequest(commentId, \"apply\", note)` when run_code is active), then set the step back to in_progress with todo_update, make ")
                .Append("the fixes, and mark it done with a fresh summary, verification and commitSubject describing the fix. Do not ")
                .Append("create a new step for this; the host re-reviews the completed fix automatically.");
        }
        if (!string.IsNullOrWhiteSpace(report.Guide.Summary))
        {
            builder.Append("\n\nReviewer summary: ").Append(report.Guide.Summary.Trim());
        }

        builder.Append("\n\nChange set:");
        if (changeSet.Commits.Count > 0)
        {
            for (var index = 0; index < changeSet.Commits.Count; index++)
            {
                builder.Append(index == 0 ? " " : ", ").Append(ReviewPackageText.ShortSha(changeSet.Commits[index].Sha));
            }
        }
        else
        {
            builder.Append(" working tree");
        }

        if (report.Findings.Count > 0)
        {
            builder.Append("\n\nfindings:");
            if (recorded is { Count: > 0 })
            {
                for (var index = 0; index < recorded.Count; index++)
                {
                    var finding = recorded[index];
                    builder.Append('\n').Append(ReviewReportText.FindingLine(
                        finding.Id,
                        finding.Path,
                        finding.StartLine,
                        finding.EndLine,
                        finding.Severity,
                        finding.Body));
                }
            }
            else
            {
                for (var index = 0; index < report.Findings.Count; index++)
                {
                    var finding = report.Findings[index];
                    builder.Append('\n').Append(ReviewReportText.FindingLine(
                        null,
                        finding.Path,
                        finding.StartLine,
                        finding.EndLine,
                        finding.Severity,
                        finding.Body));
                }
            }
        }

        if (step.Note is { Length: > 0 } note)
        {
            builder.Append("\n\nStep note: ").Append(note);
        }

        if (step.Summary is { Length: > 0 } summary)
        {
            builder.Append("\nCompletion summary: ").Append(summary);
        }

        if (step.Verification is { Length: > 0 } verification)
        {
            builder.Append("\nVerification claim: ").Append(verification);
        }

        return builder.ToString();
    }
}
