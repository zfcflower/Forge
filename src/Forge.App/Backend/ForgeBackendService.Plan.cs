using Forge.Abstractions;
using Forge.Core.Tools;
using Forge.Logging;
using Forge.Workspace;

namespace Forge.App.Backend;

internal sealed partial class ForgeBackendService
{
    private const int PlanStepFileCountCacheLimit = 256;

    private readonly Lock _planStepFileCountLock = new();
    private readonly Dictionary<(string WorkDir, string Sha), int> _planStepFileCounts = [];

    /// <summary>
    /// The step review verdicts of one session, read from the review ledger: a row with only blocked-approval rounds has no
    /// verdict and is left out, matching the desktop plan panel.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, StepReviewEntry>> LoadPlanStepVerdictsAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        try
        {
            var rows = await _reviews.GetStepVerdictsAsync(sessionId, ct).ConfigureAwait(false);
            var verdicts = new Dictionary<string, StepReviewEntry>(rows.Count, StringComparer.Ordinal);
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.Verdict == (int)ReviewVerdict.Unstructured)
                {
                    continue;
                }

                var record = new StepReviewRecord((ReviewVerdict)row.Verdict, row.CommitId, row.At, row.ReviewedShas);
                verdicts[row.StepId] = new StepReviewEntry(row.StepId, record, row.Rounds, row.BlockedRounds);
            }

            return verdicts;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("review", $"could not read the review verdicts of session '{sessionId}': {ex.Message}", ex);
            return new Dictionary<string, StepReviewEntry>(StringComparer.Ordinal);
        }
    }

    /// <summary>Step ids of this session that currently have a review in flight; empty when no host was built.</summary>
    public Task<IReadOnlySet<string>> LoadPlanReviewingStepIdsAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var hosts = HostsForSession(sessionId);
        for (var i = 0; i < hosts.Length; i++)
        {
            ids.UnionWith(hosts[i].ReviewingStepIds(sessionId));
        }

        return Task.FromResult<IReadOnlySet<string>>(ids);
    }

    /// <summary>
    /// How many open reviewer findings each step of this session still holds, by step id: stale findings (the anchor no
    /// longer resolves and a newer commit superseded the reviewed sha) are not counted, matching the desktop plan panel.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, int>> LoadPlanOpenFindingsAsync(
        string sessionId,
        IReadOnlyList<TodoItem> steps,
        CancellationToken ct = default)
    {
        try
        {
            var comments = await _reviews
                .QueryAsync(new ReviewQuery { SessionId = sessionId, Limit = int.MaxValue }, ct)
                .ConfigureAwait(false);
            if (comments.Count == 0)
            {
                return new Dictionary<string, int>(StringComparer.Ordinal);
            }

            var stepsById = new Dictionary<string, TodoItem>(steps.Count, StringComparer.Ordinal);
            for (var i = 0; i < steps.Count; i++)
            {
                stepsById[steps[i].Id] = steps[i];
            }

            var marked = await new ForgeReviewStaleness().MarkStaleAsync(comments, stepsById, ct).ConfigureAwait(false);
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < marked.Count; i++)
            {
                var comment = marked[i];
                if (comment.Author != ReviewAuthor.Reviewer
                    || !comment.IsOpen
                    || comment.Stale
                    || comment.StepId is not { Length: > 0 } stepId)
                {
                    continue;
                }

                counts[stepId] = counts.TryGetValue(stepId, out var count) ? count + 1 : 1;
            }

            return counts;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("review", $"could not read the open review findings of session '{sessionId}': {ex.Message}", ex);
            return new Dictionary<string, int>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// How many files a committed step changed, cached per (worktree, commit) so refreshing or reopening the plan costs one
    /// git read per commit; a failed read is not cached.
    /// </summary>
    public async Task<int?> LoadPlanStepCommitFileCountAsync(
        string workingDirectory,
        string commitId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || string.IsNullOrWhiteSpace(commitId))
        {
            return null;
        }

        var key = (workingDirectory, commitId);
        lock (_planStepFileCountLock)
        {
            if (_planStepFileCounts.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        int count;
        try
        {
            var changes = await _git.GetCommitChangesAsync(workingDirectory, commitId, ct).ConfigureAwait(false);
            count = changes.Count;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("review", $"could not read the files of step commit '{commitId}': {ex.Message}", ex);
            return null;
        }

        lock (_planStepFileCountLock)
        {
            if (_planStepFileCounts.Count >= PlanStepFileCountCacheLimit)
            {
                _planStepFileCounts.Clear();
            }

            _planStepFileCounts[key] = count;
        }

        return count;
    }

    /// <summary>
    /// The branch's unowned commits in the default branch's merge-base..HEAD range, newest first, excluding commits any
    /// step of the session claims. General sessions share one repository and list none. Absent git or branch data yields
    /// an empty list, never a failed plan.
    /// </summary>
    public async Task<IReadOnlyList<AdoptedCommit>> LoadPlanAdoptedCommitsAsync(
        string sessionId,
        string workingDirectory,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return [];
        }

        try
        {
            if (await IsGeneralWorkspaceAsync(workingDirectory, ct).ConfigureAwait(false))
            {
                return [];
            }

            return await _adoptedCommits.ListAsync(sessionId, workingDirectory, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("review", $"could not list adopted commits in '{workingDirectory}': {ex.Message}", ex);
            return [];
        }
    }

    private async Task<bool> IsGeneralWorkspaceAsync(string workingDirectory, CancellationToken ct)
    {
        var projects = await _projects.ListAsync(ct).ConfigureAwait(false);
        for (var i = 0; i < projects.Count; i++)
        {
            var project = projects[i];
            if (project.Kind == ProjectKind.General && IsPathWithin(project.RootPath, workingDirectory))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPathWithin(string rootPath, string path)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string fullRoot;
        string fullPath;
        try
        {
            fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(fullRoot, fullPath, comparison))
        {
            return true;
        }

        return fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison);
    }
}
