using System.Text;
using System.Text.Json;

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

/// <summary>
/// Renders the task text of one review: why the change exists, the checklist step it belongs to, the exact change set
/// range with a <c>git_diff</c> call that reproduces it, and what to concentrate on. The diff itself is not included - the
/// reviewer reads it with its own tools - so the text is a small function of the caller's words and the scope, with no
/// diff, file list, commit list or count in it.
/// </summary>
public static class ReviewPackageText
{
    private const int ShortShaLength = 7;

    private const string OpeningLine =
        "This is a review request. The change set is described below, not included: read it with your tools.";

    private const string ClosingLine = "Report findings as your instructions describe and end with the json report block.";

    /// <summary>Renders the task text the reviewer receives as its task.</summary>
    public static string Render(ReviewBrief brief, ReviewChangeSet changeSet)
    {
        ArgumentNullException.ThrowIfNull(brief);
        ArgumentNullException.ThrowIfNull(changeSet);

        var builder = new StringBuilder(512);
        builder.Append(OpeningLine).Append("\n\n");
        builder.Append("What this change is supposed to do:\n");
        builder.Append(string.IsNullOrWhiteSpace(brief.Intent) ? "(not stated)" : brief.Intent);

        builder.Append("\n\n");
        if (!string.IsNullOrWhiteSpace(brief.StepTitle))
        {
            builder.Append("Checklist step: ").Append(brief.StepTitle).Append('\n');
            AppendField(builder, "Step note: ", brief.StepNote);
            AppendField(builder, "What the step changed: ", brief.StepSummary);
            if (!string.IsNullOrWhiteSpace(brief.StepVerification))
            {
                AppendField(builder, "Worker's verification claim (verify it, don't trust it): ", brief.StepVerification);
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
                builder.Append("- ").Append(coveredStep.Id).Append(": ").Append(coveredStep.Title);
                if (!string.IsNullOrWhiteSpace(coveredStep.Commits))
                {
                    builder.Append(" (commits ").Append(coveredStep.Commits).Append(')');
                }

                builder.Append('\n');
                AppendField(builder, "  summary: ", coveredStep.Summary);
                AppendField(builder, "  verification: ", coveredStep.Verification);
            }

            builder.Append('\n');
        }

        AppendChangeSet(builder, changeSet);

        if (!string.IsNullOrWhiteSpace(brief.Focus))
        {
            builder.Append("\nWhat to concentrate on:\n").Append(brief.Focus).Append('\n');
        }

        builder.Append('\n').Append(ClosingLine);
        return builder.ToString();
    }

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

    private static void AppendChangeSet(StringBuilder builder, ReviewChangeSet changeSet)
    {
        builder.Append("The change set:\nworktree ").Append(changeSet.WorkingDirectory).Append('\n');
        builder.Append(string.IsNullOrWhiteSpace(changeSet.Branch) ? "HEAD is detached" : "branch " + changeSet.Branch).Append('\n');
        builder.Append(RangeLine(changeSet)).Append('\n');
        if (changeSet.Paths.Count > 0)
        {
            builder.Append("narrowed to: ").Append(string.Join(", ", changeSet.Paths))
                .Append(" (only these paths were reviewed; changes outside them are not part of this review)\n");
        }

        if (!changeSet.IncludesWorktree)
        {
            builder.Append(WorktreeNote(changeSet)).Append('\n');
        }

        builder.Append("Read it with: ").Append(Reproducer(changeSet)).Append('\n');
    }

    /// <summary>
    /// The revision range in one line: <c>base .. head</c> for a single span, the commit list when no one range can reproduce
    /// the set (split commits, or a chain from a root commit), <c>commit X against its first parent</c> for one commit, and
    /// whether the working tree is included.
    /// </summary>
    private static string RangeLine(ReviewChangeSet changeSet)
    {
        var head = ShortSha(changeSet.HeadCommit);
        var baseSha = string.IsNullOrWhiteSpace(changeSet.Base) ? null : changeSet.Base.Trim();
        var tree = !changeSet.IncludesWorktree
            ? ", no working tree"
            : changeSet.WorktreePaths.Count > 0
                ? ", plus the working tree changes in " + string.Join(", ", changeSet.WorktreePaths)
                : ", plus the working tree (uncommitted and untracked files)";
        if (ListsCommits(changeSet))
        {
            return "commits " + string.Join(", ", changeSet.Commits.Select(static commit => commit.Sha))
                + " (each against its own first parent)" + tree;
        }

        if (changeSet.Scope is ReviewScope.Commit or ReviewScope.CommitSet && baseSha is null)
        {
            return "commit " + head + " against the empty tree (a root commit)" + tree;
        }

        if (changeSet.Scope is ReviewScope.Commit)
        {
            return "commit " + head + " against its first parent " + ShortSha(baseSha) + tree;
        }

        if (baseSha is not null && !string.Equals(baseSha, changeSet.HeadCommit, StringComparison.Ordinal))
        {
            return "base " + ShortSha(baseSha) + " .. head " + head + tree;
        }

        return "head " + head + tree;
    }

    /// <summary>Whether the scope is a set of commits that no single revision range reproduces, so every sha must be named.</summary>
    private static bool ListsCommits(ReviewChangeSet changeSet) =>
        changeSet.Scope is ReviewScope.CommitSet or ReviewScope.StepSet
        && (!changeSet.SingleSpan || (string.IsNullOrWhiteSpace(changeSet.Base) && changeSet.Commits.Count > 1));

    /// <summary>
    /// The warning every scope without the working tree needs: <c>read</c> and <c>grep</c> always see the live working tree,
    /// which is neither an earlier reviewed range nor a dirty tree's uncommitted state.
    /// </summary>
    private static string WorktreeNote(ReviewChangeSet changeSet)
    {
        var target = ShortSha(changeSet.HeadCommit);
        var ends = changeSet.HeadCommit is { Length: > 0 } head
            && changeSet.WorktreeHead is { Length: > 0 } worktreeHead
            && !string.Equals(head, worktreeHead, StringComparison.Ordinal)
            ? "the reviewed range ends at " + target + ", not at the current HEAD (" + ShortSha(worktreeHead) + "); "
            : string.Empty;
        return "note: " + ends + "the working tree is not part of this review - `read` and `grep` see the current working tree, "
            + "so use the git_diff call below, or `git show " + target + ":<path>` via shell, to inspect the reviewed revision.";
    }

    /// <summary>
    /// The <c>git_diff</c> call that reads exactly this change set. A bare <c>git_diff</c> compares the repository's default
    /// branch, so a review against another base, one commit or an explicit range would otherwise read a different change
    /// set; a narrowed review names its paths here too, or the call would read past the paths the review covers.
    /// </summary>
    private static string Reproducer(ReviewChangeSet changeSet)
    {
        if (changeSet.WorktreePaths.Count == 0)
        {
            return ReproducerForScope(changeSet, includeSuffix: true);
        }

        var committed = ReproducerForScope(changeSet, includeSuffix: false);
        var worktree = GitDiffCall("\"uncommitted\": true", changeSet.WorktreePaths);
        return ListsCommits(changeSet)
            ? committed + ", and " + worktree + " for the uncommitted working-tree changes in those paths"
            : committed + " for the committed change set, and " + worktree
                + " for the uncommitted working-tree changes in those paths";
    }

    private static string ReproducerForScope(ReviewChangeSet changeSet, bool includeSuffix)
    {
        var suffix = includeSuffix
            && changeSet.Paths.Count == 0
            ? "; add \"paths\" to narrow it or \"statOnly\": true for file line counts"
            : string.Empty;
        if (ListsCommits(changeSet))
        {
            return GitDiffCall(changeSet, "\"commit\": \"<sha>\"")
                + " for each commit listed above - "
                + (changeSet.SingleSpan
                    ? "the chain starts at a root commit, so no base revision can reproduce it"
                    : "these commits are not one span, so one range cannot reproduce them")
                + suffix;
        }

        var baseSha = Trimmed(changeSet.Base);
        var headSha = Trimmed(changeSet.HeadCommit);
        switch (changeSet.Scope)
        {
            case ReviewScope.Uncommitted:
                return GitDiffCall(changeSet, "\"uncommitted\": true") + suffix;

            case ReviewScope.Commit when headSha is not null:
                return GitDiffCall(changeSet, "\"commit\": \"" + JsonEncodedText.Encode(headSha).Value + "\"") + suffix;

            case ReviewScope.CommitRange when baseSha is not null && headSha is not null:
                return GitDiffCall(changeSet, BaseAndTo(baseSha, headSha)) + suffix;

            case ReviewScope.CommitSet when changeSet.SingleSpan && baseSha is not null && headSha is not null:
                return GitDiffCall(changeSet, BaseAndTo(baseSha, headSha)) + suffix;

            case ReviewScope.CommitSet when changeSet.SingleSpan && headSha is not null && changeSet.Commits.Count == 1:
                return GitDiffCall(changeSet, "\"commit\": \"" + JsonEncodedText.Encode(headSha).Value + "\"") + suffix;

            default:
                // Branch scope: the merge-base reproduces the committed part; the working tree is read as uncommitted changes.
                var call = GitDiffCall(
                    changeSet,
                    baseSha is null ? string.Empty : "\"base\": \"" + JsonEncodedText.Encode(baseSha).Value + "\"");
                return call + suffix + (baseSha is null
                    ? string.Empty
                    : " - that base reproduces exactly this change set; without it git_diff compares the default branch instead");
        }
    }

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string BaseAndTo(string baseSha, string headSha) =>
        "\"base\": \"" + JsonEncodedText.Encode(baseSha).Value + "\", \"to\": \"" + JsonEncodedText.Encode(headSha).Value + "\"";

    private static string GitDiffCall(ReviewChangeSet changeSet, string fields) =>
        GitDiffCall(fields, changeSet.Paths);

    private static string GitDiffCall(string fields, IReadOnlyList<string> paths)
    {
        var builder = new StringBuilder("git_diff {");
        builder.Append(fields);
        if (paths.Count > 0)
        {
            if (fields.Length > 0)
            {
                builder.Append(", ");
            }

            builder.Append("\"paths\": [");
            for (var index = 0; index < paths.Count; index++)
            {
                if (index > 0)
                {
                    builder.Append(", ");
                }

                builder.Append('"').Append(JsonEncodedText.Encode(paths[index]).Value).Append('"');
            }

            builder.Append(']');
        }

        return builder.Append('}').ToString();
    }

    private static void AppendField(StringBuilder builder, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        builder.Append(label).Append(value).Append('\n');
    }
}
