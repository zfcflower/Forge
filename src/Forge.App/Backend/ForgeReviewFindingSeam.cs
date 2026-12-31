using Forge.Abstractions;
using Forge.Core.Tools;
using Forge.Logging;
using Forge.Workspace;
using CoreBlockingFinding = Forge.Core.Tools.BlockingReviewFinding;
using CoreFinding = Forge.Core.Tools.NewReviewFinding;
using CoreGuide = Forge.Core.Tools.ReviewGuide;
using CoreRecordedFinding = Forge.Core.Tools.RecordedReviewFinding;
using CoreSeverity = Forge.Core.Tools.ReviewFindingSeverity;
using StoredFinding = Forge.Workspace.NewReviewFinding;
using StoredSeverity = Forge.Workspace.ReviewSeverity;

namespace Forge.App.Backend;

/// <summary>
/// The product side of Core's review-finding seams: the step approval gate asks this what a step still has open
/// (<see cref="IReviewFindings"/>) and the review pipeline hands it the reviewer's structured findings to store
/// (<see cref="IReviewFindingWriter"/>). Both answer over the same <see cref="ReviewStore"/> the review panel and the two
/// review overlays read, so a finding the reviewer reported is the very comment a person resolves in the panel, and the
/// gate stops naming it the moment that row is closed - one row, one answer, no second copy to keep in step.
/// <para>The workspace comes from the review itself (the worktree the reviewer read), the same directory the panel, the
/// overlays and the resolve tool compare against; it is never guessed from a stored session row, whose original workspace
/// is not the session's current working directory once the user switched directories.</para>
/// </summary>
internal sealed class ForgeReviewFindingSeam(ReviewStore reviews, ITodoStore todos, GitCli git) : IReviewFindings, IReviewFindingWriter, IReviewGuideWriter
{
    /// <summary>
    /// The step's open reviewer findings (draft or sent), mapped onto Core's record. Stale findings (anchor outdated after a
    /// newer step commit) are excluded, so a superseded finding never blocks the approval; user-written comments never gate a
    /// step.
    /// </summary>
    public async Task<IReadOnlyList<CoreBlockingFinding>> OpenBlockingAsync(string sessionId, string stepId, CancellationToken ct)
    {
        var open = await reviews.GetOpenReviewerFindingsAsync(sessionId, stepId, ct).ConfigureAwait(false);
        var step = await FindStepAsync(sessionId, stepId, ct).ConfigureAwait(false);
        var checker = new ForgeReviewStaleness();
        var findings = new List<CoreBlockingFinding>(open.Count);
        foreach (var finding in open)
        {
            if (await checker.IsStaleAsync(finding, step, ct).ConfigureAwait(false))
            {
                continue;
            }

            findings.Add(new CoreBlockingFinding(
                finding.Id,
                finding.FilePath,
                finding.NewLineStart,
                finding.NewLineEnd,
                finding.State is ReviewCommentState.Disputed or ReviewCommentState.Awaiting));
        }

        return findings;
    }

    private async Task<TodoItem?> FindStepAsync(string sessionId, string stepId, CancellationToken ct)
    {
        var items = await todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        foreach (var item in items)
        {
            if (string.Equals(item.Id, stepId, StringComparison.Ordinal))
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>
    /// Stores one review's findings as review comments of the session (authored by the reviewer) in the worktree the review
    /// read. A finding whose position can be confirmed there (a real file, a line inside it) is a line comment with a text
    /// anchor; one without a path, without a line, or whose path/line does not exist there is stored as a review-level
    /// comment with the same body. Step-bound findings stay draft unless the review will hand the step back to the worker for
    /// an automatic fix round; scope-review findings follow the auto-fix setting the same way and are stored without a step.
    /// A scope review whose end commit is not the worktree HEAD verifies positions against that commit's content, and a
    /// finding that no longer lines up with the worktree is stored review-level with its original location in the body.
    /// Returns each finding with the comment id and the location actually stored.
    /// </summary>
    public async Task<IReadOnlyList<CoreRecordedFinding>> RecordAsync(
        string sessionId,
        string? stepId,
        string workedDirectory,
        IReadOnlyList<CoreFinding> findings,
        string? reviewedSha,
        bool sent,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workedDirectory);
        ArgumentNullException.ThrowIfNull(findings);
        if (findings.Count == 0)
        {
            return [];
        }

        // A scope review can end before the worktree HEAD (a commit or a range behind it): anchoring must then check the
        // finding against that commit's content instead of whatever the working tree holds now. Step reviews keep their
        // worktree anchoring.
        string? historicalRevision = null;
        if (string.IsNullOrWhiteSpace(stepId) && !string.IsNullOrWhiteSpace(reviewedSha))
        {
            var head = await git.RevParseAsync(workedDirectory, "HEAD", ct).ConfigureAwait(false);
            // An unreadable HEAD (not a repository, or one that broke after the review) cannot confirm the worktree still
            // matches the reviewed commit, so verification falls back to that commit's content like any older revision.
            if (!string.Equals(head, reviewedSha, StringComparison.OrdinalIgnoreCase))
            {
                historicalRevision = reviewedSha;
            }
        }

        var origin = string.IsNullOrWhiteSpace(stepId)
            ? null
            : new ReviewFindingOrigin(stepId, reviewedSha ?? string.Empty, sessionId);
        var stored = new List<StoredFinding>(findings.Count);
        foreach (var finding in findings)
        {
            stored.Add(await ToStoredAsync(workedDirectory, stepId, origin, finding, historicalRevision, ct).ConfigureAwait(false));
        }

        var rows = await reviews.AddFindingsAsync(workedDirectory, sessionId, stepId, stored, sent, ct).ConfigureAwait(false);
        var recorded = new CoreRecordedFinding[rows.Count];
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            recorded[index] = row.IsReviewLevel
                ? new CoreRecordedFinding(row.Id, null, null, null, SeverityFromStore(row.Severity), row.Body)
                : new CoreRecordedFinding(row.Id, row.FilePath, row.NewLineStart, row.NewLineEnd, SeverityFromStore(row.Severity), row.Body);
        }

        return recorded;
    }

    public Task MarkSentAsync(IReadOnlyList<long> commentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commentIds);
        return commentIds.Count == 0
            ? Task.CompletedTask
            : reviews.MarkSentAsync(commentIds, ct);
    }

    private const long MaxFindingFileBytes = 2 * 1024 * 1024;

    private async Task<StoredFinding> ToStoredAsync(
        string workspace,
        string? stepId,
        ReviewFindingOrigin? origin,
        CoreFinding finding,
        string? historicalRevision,
        CancellationToken ct)
    {
        var severity = SeverityToStore(finding.Severity);
        // Normalized the way every other path in the review store is: a model that writes `src\A.cs`, `./src/a.cs` or the
        // workspace's absolute path would otherwise file a finding the panel groups under one spelling and the diff's file
        // under another.
        var path = NormalizePath(workspace, finding.Path ?? string.Empty);
        if (path.Length > 0 && finding.StartLine is { } startLine)
        {
            var located = await LocateAsync(workspace, path, startLine, finding.EndLine, historicalRevision, ct).ConfigureAwait(false);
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
                    Origin = origin,
                };
            }
        }

        return new StoredFinding
        {
            FilePath = string.Empty,
            NewLineStart = 0,
            NewLineEnd = 0,
            // A historical finding that cannot anchor in the worktree keeps its original location in the body, so the panel
            // still tells the reader where in the reviewed revision the reviewer saw it.
            Body = HistoricalMarker(path, finding, historicalRevision) + finding.Body,
            Severity = severity,
            StepId = stepId,
            Kind = ReviewCommentKind.Review,
            Origin = origin,
        };
    }

    private static string HistoricalMarker(string path, CoreFinding finding, string? historicalRevision)
    {
        if (historicalRevision is null || path.Length == 0)
        {
            return string.Empty;
        }

        var shortSha = historicalRevision.Length <= 7 ? historicalRevision : historicalRevision[..7];
        if (finding.StartLine is not { } start)
        {
            return $"[{path} @ {shortSha}] ";
        }

        var span = finding.EndLine is { } end && end != start ? $"{start}-{end}" : start.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"[{path}:{span} @ {shortSha}] ";
    }

    private sealed record LocatedFinding(int Start, int End, DiffAnchor Anchor);

    /// <summary>
    /// Confirms a finding's position and builds its text anchor: null when the file cannot be read or the line is past its end,
    /// which makes the caller store a review-level comment instead. With <paramref name="historicalRevision"/> the position is
    /// read from that commit's content, and the anchor is only produced when the worktree holds the same lines now - a text
    /// anchor that disagrees with the worktree would point the reader at unrelated code. Never throws for a missing or
    /// unreadable path - that is an ordinary answer, not a failure.
    /// </summary>
    private async Task<LocatedFinding?> LocateAsync(
        string workspace,
        string path,
        int startLine,
        int? endLine,
        string? historicalRevision,
        CancellationToken ct)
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
            var worktreeReadable = info.Exists && info.Length <= MaxFindingFileBytes;
            string? text;
            if (historicalRevision is null)
            {
                if (!worktreeReadable)
                {
                    return null;
                }

                text = await File.ReadAllTextAsync(full, ct).ConfigureAwait(false);
            }
            else
            {
                text = await git.GetFileAtRevisionAsync(workspace, historicalRevision, path, ct).ConfigureAwait(false);
            }

            if (text is null)
            {
                return null;
            }

            var lines = SplitLines(text);
            if (startLine > lines.Length)
            {
                return null;
            }

            var end = Math.Clamp(endLine ?? startLine, startLine, lines.Length);
            if (historicalRevision is not null)
            {
                if (!worktreeReadable)
                {
                    return null;
                }

                var current = SplitLines(await File.ReadAllTextAsync(full, ct).ConfigureAwait(false));
                var length = end - startLine + 1;
                if (current.Length < end
                    || !lines.AsSpan(startLine - 1, length).SequenceEqual(current.AsSpan(startLine - 1, length)))
                {
                    return null;
                }
            }

            var anchor = ForgeReviewTextAnchors.Create(path, lines[(startLine - 1)..end], startLine);
            return new LocatedFinding(startLine, end, anchor);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException or GitException)
        {
            // The path cannot be read as a text file: the caller records the finding as review-level instead of failing the review.
            ForgeLog.Warn("review", $"cannot anchor a finding at '{path}' in '{workspace}': {exception.Message}", exception);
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
            guide.ReadingOrder
                .Select(step => new Forge.Workspace.ReviewReadingStep(NormalizePath(workedDirectory, step.Path), step.Why))
                .ToArray());
        return reviews.SaveGuideAsync(workedDirectory, sessionId, stepId, stored, headCommit, ct);
    }

    /// <summary>
    /// Workspace-relative, forward slashes, no leading <c>./</c>: the spelling the diff and the review marks use. An absolute
    /// path inside the workspace becomes its relative path; a path outside it keeps its normalized spelling so the caller's
    /// location check records the finding as review-level instead of silently pointing into another tree.
    /// </summary>
    private static string NormalizePath(string workspace, string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            var root = Path.GetFullPath(workspace);
            var full = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(root, trimmed.Replace('/', Path.DirectorySeparatorChar)));
            var relative = Path.GetRelativePath(root, full);
            if (!relative.Equals("..", StringComparison.Ordinal)
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !Path.IsPathRooted(relative))
            {
                return relative.Replace(Path.DirectorySeparatorChar, '/');
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            ForgeLog.Warn("review", $"cannot normalize review path '{path}' against '{workspace}': {exception.Message}");
        }

        var normalized = trimmed.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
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

    private static CoreSeverity SeverityFromStore(StoredSeverity severity) => severity switch
    {
        StoredSeverity.Blocking => CoreSeverity.Blocking,
        StoredSeverity.Major => CoreSeverity.Major,
        StoredSeverity.Minor => CoreSeverity.Minor,
        _ => CoreSeverity.Note,
    };
}
