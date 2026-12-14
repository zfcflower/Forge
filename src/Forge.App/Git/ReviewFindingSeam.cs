using Forge.Abstractions;
using Forge.App.Review;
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
/// (<see cref="IReviewFindings"/>) and the review pipeline hands it the reviewer's structured findings to store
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
    /// Stores one review's findings as review comments of the session (authored by the reviewer, already sent). A finding
    /// whose position can be confirmed in the worktree (a real file, a line inside it) is a line comment with a text anchor;
    /// one without a path, without a line, or whose path/line does not exist there is stored as a review-level comment with
    /// the same body and severity, so it still shows in the panel and still gates the step.
    /// </summary>
    public async Task RecordAsync(string sessionId, string stepId, IReadOnlyList<CoreFinding> findings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(findings);
        if (findings.Count == 0)
        {
            return;
        }

        var workspace = await WorkspaceOfAsync(sessionId, ct).ConfigureAwait(false);
        var stored = new List<StoredFinding>(findings.Count);
        foreach (var finding in findings)
        {
            stored.Add(await ToStoredAsync(workspace, stepId, finding, ct).ConfigureAwait(false));
        }

        await reviews.AddFindingsAsync(workspace, sessionId, stepId, stored, ct).ConfigureAwait(false);
    }

    private const long MaxFindingFileBytes = 2 * 1024 * 1024;

    private static async Task<StoredFinding> ToStoredAsync(string workspace, string stepId, CoreFinding finding, CancellationToken ct)
    {
        var severity = SeverityToStore(finding.Severity);
        // Normalized the way every other path in the review store is: a model that writes `src\A.cs` or `./src/a.cs` would
        // otherwise file a finding the panel groups under one spelling and the diff's file under another.
        var path = NormalizePath(finding.Path ?? string.Empty);
        if (path.Length > 0 && finding.StartLine is { } startLine)
        {
            var located = await LocateAsync(workspace, path, startLine, finding.EndLine, ct).ConfigureAwait(false);
            if (located is { } location)
            {
                return new StoredFinding
                {
                    FilePath = path,
                    NewLineStart = location.Start,
                    NewLineEnd = location.End,
                    Body = finding.Body,
                    Severity = severity,
                    StepId = stepId,
                    Anchor = location.Anchor,
                    Kind = ReviewCommentKind.Line,
                };
            }
        }

        return new StoredFinding
        {
            FilePath = string.Empty,
            NewLineStart = 0,
            NewLineEnd = 0,
            Body = finding.Body,
            Severity = severity,
            StepId = stepId,
            Kind = ReviewCommentKind.Review,
        };
    }

    private sealed record LocatedFinding(int Start, int End, DiffAnchor Anchor);

    /// <summary>
    /// Confirms a finding's position in the worktree and builds its text anchor: null when the file cannot be read or the line
    /// is past its end, which makes the caller store a review-level comment instead. Never throws for a missing or unreadable
    /// path - that is an ordinary answer, not a failure.
    /// </summary>
    private static async Task<LocatedFinding?> LocateAsync(string workspace, string path, int startLine, int? endLine, CancellationToken ct)
    {
        try
        {
            var root = Path.GetFullPath(workspace);
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(prefix, comparison))
            {
                return null;
            }

            var info = new FileInfo(full);
            if (!info.Exists || info.Length > MaxFindingFileBytes)
            {
                return null;
            }

            var text = await File.ReadAllTextAsync(full, ct).ConfigureAwait(false);
            var lines = SplitLines(text);
            if (startLine > lines.Length)
            {
                return null;
            }

            var end = Math.Clamp(endLine ?? startLine, startLine, lines.Length);
            var anchor = ReviewTextAnchors.Create(path, lines[(startLine - 1)..end], startLine);
            return new LocatedFinding(startLine, end, anchor);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            // The path cannot be read as a text file: the caller records the finding as review-level instead of failing the review.
            _ = exception;
            return null;
        }
    }

    private static string[] SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var ch = text[index];
            if (ch != '\r' && ch != '\n')
            {
                continue;
            }

            lines.Add(text[start..index]);
            if (ch == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
            {
                index++;
            }

            start = index + 1;
        }

        lines.Add(text[start..]);
        return [.. lines];
    }

    /// <summary>
    /// Stores one review's guide (summary and suggested reading order) under the workspace the review read, so the panel and
    /// the changes view can show it when somebody reopens the review. The step it belongs to is Core's <c>stepId</c>, and a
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
    /// reported as a failure - the review pipeline turns it into the one sentence saying the findings were not recorded,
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
