using Forge.Workspace;

namespace Forge.App.Tests;

internal static class ReviewStoreTestExtensions
{
    /// <summary>Reads the open reviewer findings of a step without the app-level staleness filter (fixtures without step commits).</summary>
    public static async Task<IReadOnlyList<BlockingReviewFinding>> OpenBlockingAsync(
        this ReviewStore store,
        string sessionId,
        string stepId,
        CancellationToken ct)
    {
        var findings = await store.GetOpenReviewerFindingsAsync(sessionId, stepId, ct).ConfigureAwait(false);
        return findings
            .Select(static comment => new BlockingReviewFinding(
                comment.Id, comment.FilePath, comment.NewLineStart, comment.NewLineEnd, comment.Severity))
            .ToArray();
    }

    /// <summary>Reads open reviewer findings per file without the app-level staleness filter (fixtures without step commits).</summary>
    public static async Task<IReadOnlyList<FileBlockingCount>> OpenBlockingByFileAsync(
        this ReviewStore store,
        string workspacePath,
        string sessionId,
        CancellationToken ct)
    {
        var comments = await store
            .QueryAsync(
                new ReviewQuery { WorkspacePath = workspacePath, SessionId = sessionId, Limit = int.MaxValue },
                ct)
            .ConfigureAwait(false);
        return comments
            .Where(static comment => comment.Author == ReviewAuthor.Reviewer && comment.IsOpen)
            .GroupBy(static comment => comment.FilePath, StringComparer.Ordinal)
            .Select(static group => new FileBlockingCount(group.Key, group.Count()))
            .OrderBy(static file => file.FilePath, StringComparer.Ordinal)
            .ToArray();
    }
}
