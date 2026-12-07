using Forge.Abstractions;
using Forge.Core.Tools;
using Forge.Workspace;
using CoreBlockingFinding = Forge.Core.Tools.BlockingReviewFinding;
using CoreFinding = Forge.Core.Tools.NewReviewFinding;
using CoreGuide = Forge.Core.Tools.ReviewGuide;
using CoreSeverity = Forge.Core.Tools.ReviewFindingSeverity;
using StoredFinding = Forge.Workspace.NewReviewFinding;
using StoredSeverity = Forge.Workspace.ReviewSeverity;

namespace Forge.App.Git;

/// <summary>
/// The product side of Core's two review-finding seams: the step completion gate asks this what a step still has open
/// (<see cref="IReviewFindings"/>) and <c>request_review</c> hands it the reviewer's structured findings to store
/// (<see cref="IReviewFindingWriter"/>). Both answer over the same <see cref="ReviewStore"/> the review panel and the two
/// review overlays read, so a finding the reviewer reported is the very comment a person resolves in the panel, and the
/// gate stops naming it the moment that row is closed - one row, one answer, no second copy to keep in step.
/// <para>Core has no database and no session store, so the workspace a finding is filed under is read from the session row.
/// That is the directory the session's review comments are filed under everywhere else (the panel's query, the overlays'
/// <see cref="NewReviewComment.WorkspacePath"/> and the scope check <c>review_comment_resolve</c> performs against the
/// calling session's working directory), which is why it is taken from there rather than guessed.</para>
/// </summary>
internal sealed class ReviewFindingSeam(ReviewStore reviews, ISessionStore sessions) : IReviewFindings, IReviewFindingWriter, IReviewGuideWriter
{
    /// <summary>
    /// The step's open blocking and major findings, mapped onto Core's record. <see cref="ReviewComment.IsBlocking"/> is
    /// the store's own definition (open and heavy enough), so the gate's "is it still open?" question and the panel's
    /// answer for the same row cannot disagree.
    /// </summary>
    public async Task<IReadOnlyList<CoreBlockingFinding>> OpenBlockingAsync(string sessionId, string stepId, CancellationToken ct)
    {
        var open = await reviews.OpenBlockingAsync(sessionId, stepId, ct).ConfigureAwait(false);
        var findings = new List<CoreBlockingFinding>(open.Count);
        foreach (var finding in open)
        {
            findings.Add(new CoreBlockingFinding(finding.Id, finding.FilePath, finding.StartLine, finding.EndLine));
        }

        return findings;
    }

    /// <summary>
    /// Stores one review's findings as review comments of the session (authored by the reviewer, already sent), leaving
    /// out the ones that name no file.
    /// </summary>
    public async Task RecordAsync(string sessionId, string stepId, IReadOnlyList<CoreFinding> findings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(findings);
        if (findings.Count == 0)
        {
            return;
        }

        var stored = new List<StoredFinding>(findings.Count);
        foreach (var finding in findings)
        {
            // A finding that names no file is dropped here. A review comment is a file and a line (review_comments has no
            // row without one), and inventing a file would put a row in front of a person that opens nothing. The reviewer's
            // own text still carries such a finding - the review package and the tool result a turn reads are unchanged -
            // so the trade taken is: it is reported, it is just not a row of its own and therefore does not gate the step.
            if (string.IsNullOrWhiteSpace(finding.Path))
            {
                continue;
            }

            stored.Add(new StoredFinding
            {
                // Normalized the way every other path in the review store is: a model that writes `src\A.cs` or `./src/a.cs`
                // would otherwise file a finding the panel groups under one spelling and the diff's file under another, and the
                // file-level "done" check (an Ordinal match) would miss it.
                FilePath = NormalizePath(finding.Path),

                // A finding that names a file but no line is filed on its first line: the row needs a positive line, and
                // dropping it would silently unblock a step over a defect the reviewer did report.
                NewLineStart = finding.StartLine ?? 1,
                NewLineEnd = finding.EndLine,
                Body = finding.Body,
                Severity = SeverityToStore(finding.Severity),
                StepId = stepId,
            });
        }

        if (stored.Count == 0)
        {
            return;
        }

        var workspace = await WorkspaceOfAsync(sessionId, ct).ConfigureAwait(false);
        await reviews.AddFindingsAsync(workspace, sessionId, stepId, stored, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores one review's guide (summary and suggested reading order) under the workspace the review read, so the panel and
    /// the changes view can show it when somebody reopens the review. The step it belongs to is Core's <c>step_id</c>, and a
    /// branch review passes none - the store keys both the same way.
    /// </summary>
    public Task RecordAsync(string sessionId, string? stepId, string workedDirectory, CoreGuide guide, string? headCommit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentException.ThrowIfNullOrWhiteSpace(workedDirectory);
        var stored = new ReviewGuideContent(
            guide.Summary,
            guide.ReadingOrder.Select(static step => new Forge.Workspace.ReviewReadingStep(step.Path, step.Why)).ToArray());
        return reviews.SaveGuideAsync(workedDirectory, sessionId, stepId, stored, headCommit, ct);
    }

    /// <summary>
    /// The directory the session's review comments are filed under, from its stored row: the same value the review panel
    /// queries with (<c>SessionWorkspaceViewModel.WorkDir</c>). A session with no row has no scope to file under, and that is
    /// reported as a failure - <c>request_review</c> turns it into the one sentence saying the findings were not recorded,
    /// which is truer than writing them where the panel would never look for them.
    /// </summary>
    private async Task<string> WorkspaceOfAsync(string sessionId, CancellationToken ct)
    {
        var session = await sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        if (session is null || string.IsNullOrWhiteSpace(session.WorkspacePath))
        {
            throw new InvalidOperationException(
                $"Session '{sessionId}' has no stored row, so the findings it just reported have no workspace to belong to.");
        }

        return session.WorkspacePath;
    }

    /// <summary>Repo-relative, forward slashes, no leading <c>./</c>: the spelling the diff and the review marks use.</summary>
    private static string NormalizePath(string path)
    {
        var normalized = path.Trim().Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    /// <summary>
    /// One case per value, never a cast: the two enums are numbered alike today, and a silent cast would keep compiling if
    /// one side ever gained a severity in the middle.
    /// </summary>
    private static StoredSeverity SeverityToStore(CoreSeverity severity) => severity switch
    {
        CoreSeverity.Blocking => StoredSeverity.Blocking,
        CoreSeverity.Major => StoredSeverity.Major,
        CoreSeverity.Minor => StoredSeverity.Minor,
        _ => StoredSeverity.Note,
    };
}
