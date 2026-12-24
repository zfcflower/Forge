using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Tools;

/// <summary>One checklist step whose changes a scope review covers, so the reviewer knows what the range was meant to do.</summary>
public sealed record ReviewCoveredStep(string Id, string Title, string? Commits, string? Summary, string? Verification);

/// <summary>What the reviewer is told before it reads anything: the intent, the checklist step when there is one, the caller's focus.</summary>
public sealed record ReviewBrief(
    string Intent,
    string? StepTitle = null,
    string? StepNote = null,
    string? StepSummary = null,
    string? StepVerification = null,
    string? Focus = null,
    IReadOnlyList<ReviewCoveredStep>? CoveredSteps = null);

/// <summary>The rendered package, and whether the diff inside it is incomplete (cut here, or already truncated by the source).</summary>
public sealed record ReviewPackageBuild(string Text, bool DiffCut);

/// <summary>
/// Renders the task text of one review: why the change exists, the checklist step it belongs to, the change set git
/// answered with, the diff and what to concentrate on. Model-facing plain text in one pass, so a review costs one
/// string and no intermediate copies of the diff.
/// </summary>
public static class ReviewPackageText
{
    private const int ShortShaLength = 7;
    private const int LineEstimate = 72;

    private const string UntrackedNote =
        "The diff is git's output for tracked changes; a file listed as added with no diff section of its own is untracked - read it before you judge.";

    private const string ClosingLine = "Report findings as your instructions describe and end with the json report block.";

    /// <summary>Renders the package text the reviewer receives as its task within <paramref name="limits"/> (the package defaults when null), and whether the diff inside it is incomplete.</summary>
    public static ReviewPackageBuild Render(ReviewBrief brief, ReviewChangeSet changeSet, ReviewPackageLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(brief);
        ArgumentNullException.ThrowIfNull(changeSet);
        var cap = (limits ?? ReviewPackageLimits.Default).Sanitized();

        var diff = changeSet.DiffText;
        var cut = diff.Length > cap.DiffChars;
        var diffCut = cut || changeSet.DiffTruncated;
        var listedLines = Math.Min(changeSet.Commits.Count, cap.CommitLines) + Math.Min(changeSet.Files.Count, cap.FileLines);
        var builder = new StringBuilder(
            512
            + listedLines * LineEstimate
            + Math.Min(diff.Length, cap.DiffChars)
            + Math.Min(brief.Intent?.Length ?? 0, cap.FieldChars));

        builder.Append("This is a review request: read the change set and the diff below before you judge anything.\n\n");
        builder.Append("What this change is supposed to do:\n");
        if (string.IsNullOrWhiteSpace(brief.Intent))
        {
            builder.Append("(not stated)");
        }
        else
        {
            AppendClamped(builder, brief.Intent, cap.FieldChars);
        }

        builder.Append("\n\n");
        if (string.IsNullOrWhiteSpace(brief.StepTitle))
        {
            builder.Append("This review is not about one checklist step: ").Append(ScopeSentence(changeSet)).Append("\n\n");
        }
        else
        {
            builder.Append("Checklist step: ");
            AppendClamped(builder, brief.StepTitle, cap.FieldChars);
            builder.Append('\n');
            AppendField(builder, "Step note: ", brief.StepNote, cap.FieldChars);
            AppendField(builder, "What the step changed: ", brief.StepSummary, cap.FieldChars);
            if (!string.IsNullOrWhiteSpace(brief.StepVerification))
            {
                AppendField(builder, "Worker's verification claim (verify it, don't trust it): ", brief.StepVerification, cap.FieldChars);
            }
            else
            {
                builder.Append("Worker reported NO verification — weigh that in your review.\n");
            }

            builder.Append('\n');
        }

        if (brief.CoveredSteps is { Count: > 0 } covered)
        {
            builder.Append("Steps covered by this scope:\n");
            foreach (var coveredStep in covered)
            {
                builder.Append("- ").Append(coveredStep.Id).Append(": ");
                AppendClamped(builder, coveredStep.Title, cap.FieldChars);
                if (!string.IsNullOrWhiteSpace(coveredStep.Commits))
                {
                    builder.Append(" (commits ").Append(coveredStep.Commits).Append(')');
                }

                builder.Append('\n');
                AppendField(builder, "  summary: ", coveredStep.Summary, cap.FieldChars);
                AppendField(builder, "  verification: ", coveredStep.Verification, cap.FieldChars);
            }

            builder.Append('\n');
        }

        builder.Append("The change set:\nworktree ").Append(changeSet.WorkingDirectory).Append('\n');
        builder.Append(string.IsNullOrWhiteSpace(changeSet.Branch) ? "HEAD is detached" : "branch " + changeSet.Branch).Append('\n');
        // A split commit set (or an uncommitted change set, whose base is HEAD) is not one base..head range: name the
        // reviewed commit alone rather than printing a range that does not describe it.
        if (string.IsNullOrWhiteSpace(changeSet.Base)
            || !changeSet.SingleSpan
            || string.Equals(changeSet.Base, changeSet.HeadCommit, StringComparison.Ordinal))
        {
            builder.Append("head ").Append(ShortSha(changeSet.HeadCommit)).Append('\n');
        }
        else
        {
            builder.Append("base ").Append(ShortSha(changeSet.Base)).Append(" .. ").Append(ShortSha(changeSet.HeadCommit)).Append('\n');
        }

        if (!changeSet.IncludesWorktree
            && changeSet.HeadCommit is { Length: > 0 } target
            && changeSet.WorktreeHead is { Length: > 0 } worktreeHead
            && !string.Equals(target, worktreeHead, StringComparison.Ordinal))
        {
            builder.Append("note: the reviewed range ends at ").Append(ShortSha(target))
                .Append(", not at the current HEAD (").Append(ShortSha(worktreeHead))
                .Append("); `read` and `grep` see the current working tree - use the `git_diff` call below, or `git show ")
                .Append(ShortSha(target)).Append(":<path>` via shell, to inspect the reviewed revision.\n");
        }

        builder.Append(Count(changeSet.Files.Count, "file")).Append(" changed, ")
            .Append(changeSet.CommitsTruncated ? "at least " : string.Empty)
            .Append(Count(changeSet.Commits.Count, "commit")).Append('\n');

        if (changeSet.Paths.Count > 0)
        {
            // The caller chooses the list, so it is held to the same field cap as the other caller-written text: thousands
            // of paths must not push the diff out of the reviewer's context.
            builder.Append("narrowed to: ");
            AppendClamped(builder, string.Join(", ", changeSet.Paths), cap.FieldChars);
            builder.Append(" (only these paths were read; changes outside them are not part of this review)\n");
        }

        builder.Append('\n');
        AppendCommits(builder, changeSet.Commits, changeSet.CommitsTruncated, cap);
        AppendFiles(builder, changeSet, cap);

        builder.Append("\nDiff:\n");
        if (diff.Length == 0)
        {
            builder.Append("No tracked change is in the diff.\n");
        }
        else
        {
            var shown = cut ? DiffCutLength(diff, cap.DiffChars) : diff.Length;
            builder.Append(diff, 0, shown);
            if (diff[shown - 1] != '\n')
            {
                builder.Append('\n');
            }

            if (cut || changeSet.DiffTruncated)
            {
                var hint = new StringBuilder(160);
                AppendGitDiffHint(hint, changeSet, statOnly: false);
                builder.Append(HarnessMarkers.Fact(cut
                        ? $"diff cut at {shown} of {diff.Length} characters · the rest is not in this package · next: {hint.ToString()}"
                        : $"diff incomplete before this package was built · next: {hint.ToString()}"))
                    .Append('\n');
            }
        }

        if (changeSet.IncludesWorktree)
        {
            builder.Append('\n').Append(UntrackedNote);
        }

        builder.Append('\n');

        if (!string.IsNullOrWhiteSpace(brief.Focus))
        {
            builder.Append("\nWhat to concentrate on:\n");
            AppendClamped(builder, brief.Focus, cap.FieldChars);
            builder.Append('\n');
        }

        builder.Append('\n').Append(ClosingLine);
        return new ReviewPackageBuild(builder.ToString(), diffCut);
    }

    /// <summary>"1 file" / "3 files": the model reads this line, so it must not come out as "1 files".</summary>
    private static string Count(int count, string noun) =>
        count == 1 ? "1 " + noun : count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + noun + "s";

    /// <summary>The first seven characters of a commit sha, or <c>unknown</c> when there is none.</summary>
    public static string ShortSha(string? sha)
    {
        if (string.IsNullOrWhiteSpace(sha))
        {
            return "unknown";
        }

        var trimmed = sha.Trim();
        return trimmed.Length <= ShortShaLength ? trimmed : trimmed[..ShortShaLength];
    }

    /// <summary>One line per commit, newest first, within its own line budget, and honest about what was left out.</summary>
    private static void AppendCommits(StringBuilder builder, IReadOnlyList<ReviewCommit> commits, bool truncated, ReviewPackageLimits cap)
    {
        if (commits.Count == 0)
        {
            builder.Append("no commits in this change set\n");
            return;
        }

        var written = Math.Min(commits.Count, cap.CommitLines);
        for (var index = 0; index < written; index++)
        {
            var commit = commits[index];
            builder.Append(ShortSha(commit.Sha)).Append(' ');
            AppendClamped(builder, commit.Subject, cap.FieldChars);
            builder.Append('\n');
        }

        if (truncated)
        {
            builder.Append("... and more commits than these ")
                .Append(written.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append(" (the list stops at the source's cap)\n");
        }
        else if (written < commits.Count)
        {
            builder.Append("... and ").Append(commits.Count - written).Append(" more commits\n");
        }
    }

    /// <summary>One line per file, in git's order, within its own line budget.</summary>
    private static void AppendFiles(StringBuilder builder, ReviewChangeSet changeSet, ReviewPackageLimits cap)
    {
        var files = changeSet.Files;
        if (files.Count == 0)
        {
            builder.Append("\nFiles: none\n");
            return;
        }

        builder.Append("\nFiles:\n");
        var written = Math.Min(files.Count, cap.FileLines);
        for (var index = 0; index < written; index++)
        {
            var file = files[index];
            builder.Append(file.Status).Append(' ').Append(file.Path);
            if (file.IsBinary)
            {
                builder.Append(" (binary)");
            }

            builder.Append('\n');
        }

        if (written < files.Count)
        {
            var hint = new StringBuilder(96);
            AppendGitDiffHint(hint, changeSet, statOnly: true);
            builder.Append(HarnessMarkers.Fact($"truncated · {files.Count - written} more files not listed · next: {hint.ToString()}")).Append('\n');
        }
    }

    /// <summary>What the reviewed range is, in one sentence, for a review that is not about one checklist step.</summary>
    private static string ScopeSentence(ReviewChangeSet changeSet) => changeSet.Scope switch
    {
        ReviewScope.Uncommitted => "it covers the uncommitted working-tree changes against HEAD.",
        ReviewScope.Commit => $"it covers commit {ShortSha(changeSet.HeadCommit)} against its first parent"
            + (string.IsNullOrWhiteSpace(changeSet.Base) ? " (the empty tree: a root commit)." : $" ({ShortSha(changeSet.Base)})."),
        ReviewScope.CommitRange => $"it covers the commits after {ShortSha(changeSet.Base)} up to {ShortSha(changeSet.HeadCommit)}, with no working tree.",
        ReviewScope.CommitSet when changeSet.SingleSpan && string.IsNullOrWhiteSpace(changeSet.Base) =>
            $"it covers the step commits up to {ShortSha(changeSet.HeadCommit)} from the empty tree, with no working tree.",
        ReviewScope.CommitSet => changeSet.SingleSpan
            ? $"it covers the step commits after {ShortSha(changeSet.Base)} up to {ShortSha(changeSet.HeadCommit)}, with no working tree."
            : $"it covers {Count(changeSet.Commits.Count, "commit")} read one by one against their own parents, with no working tree.",
        _ => "it covers the branch and the uncommitted tree.",
    };

    /// <summary>
    /// How to read more of this change set with <c>git_diff</c>, with the arguments that reproduce it. A bare
    /// <c>git_diff</c> compares the repository's default branch, so after a review against another base, of one commit or of
    /// an explicit range it would show a different change set and the reviewer would judge changes it was never asked about.
    /// </summary>
    private static void AppendGitDiffHint(StringBuilder builder, ReviewChangeSet changeSet, bool statOnly)
    {
        var baseSha = string.IsNullOrWhiteSpace(changeSet.Base) ? null : changeSet.Base.Trim();
        var headSha = string.IsNullOrWhiteSpace(changeSet.HeadCommit) ? null : changeSet.HeadCommit.Trim();
        switch (changeSet.Scope)
        {
            case ReviewScope.Uncommitted:
                AppendGitDiffCall(builder, "\"uncommitted\": true", statOnly);
                builder.Append(statOnly ? string.Empty : ", adding paths to narrow it or \"statOnly\": true for the file list alone");
                return;

            case ReviewScope.Commit when headSha is not null:
                AppendGitDiffCall(builder, "\"commit\": \"" + JsonEncodedText.Encode(headSha).Value + "\"", statOnly);
                builder.Append(statOnly ? string.Empty : ", adding paths to narrow it or \"statOnly\": true for the file list alone");
                return;

            case ReviewScope.CommitRange when baseSha is not null && headSha is not null:
                AppendGitDiffCall(builder, BaseAndTo(baseSha, headSha), statOnly);
                builder.Append(statOnly ? string.Empty : ", adding paths to narrow it or \"statOnly\": true for the file list alone");
                return;

            case ReviewScope.CommitSet when changeSet.SingleSpan && baseSha is not null && headSha is not null:
                AppendGitDiffCall(builder, BaseAndTo(baseSha, headSha), statOnly);
                if (!statOnly)
                {
                    builder.Append(", adding paths to narrow it or \"statOnly\": true for the file list alone");
                }

                return;

            case ReviewScope.CommitSet when changeSet.SingleSpan && headSha is not null && changeSet.Commits.Count == 1:
                AppendGitDiffCall(builder, "\"commit\": \"" + JsonEncodedText.Encode(headSha).Value + "\"", statOnly);
                if (!statOnly)
                {
                    builder.Append(", adding paths to narrow it or \"statOnly\": true for the file list alone");
                }

                return;

            case ReviewScope.CommitSet:
                builder.Append(statOnly
                        ? "git_diff {\"commit\": \"<sha>\", \"statOnly\": true} for each commit listed above - "
                        : "git_diff {\"commit\": \"<sha>\"} for each commit listed above - ")
                    .Append(changeSet.SingleSpan
                        ? "the chain starts at a root commit, so no base revision can reproduce it"
                        : "these commits are not one span, so one range cannot reproduce them");
                return;

            default:
                // Branch scope: the merge-base reproduces the committed part; the working tree is read as uncommitted changes.
                AppendGitDiffCall(builder, baseSha is null ? string.Empty : "\"base\": \"" + JsonEncodedText.Encode(baseSha).Value + "\"", statOnly);
                if (!statOnly)
                {
                    builder.Append(", adding paths to narrow it or \"statOnly\": true for the file list alone");
                }

                if (baseSha is not null)
                {
                    builder.Append(" - that base reproduces exactly this change set; without it git_diff compares the default branch instead");
                }

                return;
        }
    }

    private static string BaseAndTo(string baseSha, string headSha) =>
        "\"base\": \"" + JsonEncodedText.Encode(baseSha).Value + "\", \"to\": \"" + JsonEncodedText.Encode(headSha).Value + "\"";

    private static void AppendGitDiffCall(StringBuilder builder, string fields, bool statOnly)
    {
        builder.Append("git_diff {").Append(fields);
        if (statOnly && fields.Length > 0)
        {
            builder.Append(", ");
        }

        if (statOnly)
        {
            builder.Append("\"statOnly\": true");
        }

        builder.Append('}');
    }

    private static void AppendField(StringBuilder builder, string label, string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        builder.Append(label);
        AppendClamped(builder, value, limit);
        builder.Append('\n');
    }

    /// <summary>
    /// Appends <paramref name="text"/> cut at <paramref name="limit"/> characters, on a line boundary when the field has
    /// one inside the limit, and marks the cut with an ellipsis.
    /// </summary>
    private static void AppendClamped(StringBuilder builder, string text, int limit)
    {
        if (text.Length <= limit)
        {
            builder.Append(text);
            return;
        }

        var cut = text.LastIndexOf('\n', limit - 1, limit);
        if (cut <= 0)
        {
            // A word boundary is only worth taking when it keeps most of the field: a 2500-character URL behind "Fix "
            // would otherwise reach the reviewer as "Fix…". A hard cut inside an unbroken token reads fine.
            var space = text.LastIndexOf(' ', limit - 1, limit);
            cut = space >= limit * 3 / 4 ? space : limit;
        }

        if (cut <= 0)
        {
            cut = limit;
        }

        var slice = text.AsSpan(0, cut).TrimEnd();
        if (slice.Length > 0 && char.IsHighSurrogate(slice[^1]))
        {
            slice = slice[..^1];
        }

        builder.Append(slice).Append('…');
    }

    /// <summary>
    /// Where the diff stops: the last line boundary at or before the cap, or the cap itself when there is none - moved back
    /// one character when that would split a surrogate pair, so the package never carries half a character.
    /// </summary>
    private static int DiffCutLength(string diff, int maxChars)
    {
        var cut = diff.LastIndexOf('\n', maxChars - 1, maxChars);
        if (cut > 0)
        {
            return cut;
        }

        return char.IsHighSurrogate(diff[maxChars - 1]) ? maxChars - 1 : maxChars;
    }
}
