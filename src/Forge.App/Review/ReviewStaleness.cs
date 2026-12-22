using System.Security.Cryptography;
using System.Text;
using Forge.Abstractions;
using Forge.App.Logging;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.Review;

/// <summary>
/// Decides whether a reviewer finding is stale: its anchor no longer matches the worktree (moved is still anchored; lost or a
/// changed region is outdated) AND its origin reviewed sha was superseded by a newer commit of the step. A finding without
/// origin, or whose reviewed sha is still the newest step commit, is never stale.
/// </summary>
internal sealed class ReviewStaleChecker
{
    private const long MaxTextFileBytes = 2 * 1024 * 1024;

    private enum FileProbe { Present, Missing, Unreadable }

    private readonly Dictionary<string, (FileProbe State, string? Text)> textCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (FileProbe State, string? Hash)> hashCache = new(StringComparer.Ordinal);

    public async Task<bool> IsStaleAsync(ReviewComment comment, TodoItem? step, CancellationToken ct)
    {
        if (comment.Origin is not { } origin || string.IsNullOrWhiteSpace(origin.ReviewedSha) || step is null)
        {
            return false;
        }

        if (!string.Equals(origin.TodoId, step.Id, StringComparison.Ordinal))
        {
            return false;
        }

        // Provenance is scoped to the session that produced it: a finding copied or reassigned to another session is not
        // this step's stale evidence.
        if (!string.Equals(origin.SessionId, comment.SessionId, StringComparison.Ordinal)
            || !string.Equals(origin.SessionId, step.SessionId, StringComparison.Ordinal))
        {
            return false;
        }

        var shas = step.AllCommitIds();
        if (shas.Count == 0 || string.Equals(shas[^1], origin.ReviewedSha, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return await IsAnchorOutdatedAsync(comment, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReviewComment>> MarkStaleAsync(
        IReadOnlyList<ReviewComment> comments,
        IReadOnlyDictionary<string, TodoItem> stepsById,
        CancellationToken ct)
    {
        if (comments.Count == 0)
        {
            return comments;
        }

        var marked = new List<ReviewComment>(comments.Count);
        foreach (var comment in comments)
        {
            stepsById.TryGetValue(comment.StepId ?? comment.Origin?.TodoId ?? string.Empty, out var step);
            marked.Add(await IsStaleAsync(comment, step, ct).ConfigureAwait(false)
                ? comment with { Stale = true }
                : comment);
        }

        return marked;
    }

    private async Task<bool> IsAnchorOutdatedAsync(ReviewComment comment, CancellationToken ct)
    {
        if (comment.IsReviewLevel)
        {
            return false;
        }

        var full = ResolveWorktreePath(comment.WorkspacePath, comment.FilePath);
        if (full is null)
        {
            return comment.Anchor is not null || comment.Region is not null;
        }

        if (comment.Region is { } region)
        {
            var (state, hash) = await ProbeHashAsync(full, ct).ConfigureAwait(false);
            return state switch
            {
                FileProbe.Missing => true,
                FileProbe.Unreadable => false,
                _ => region.IsOutdatedAgainst(hash),
            };
        }

        if (comment.Anchor is not { } anchor)
        {
            return false;
        }

        var (textState, text) = await ProbeTextAsync(full, ct).ConfigureAwait(false);
        if (textState == FileProbe.Missing)
        {
            return true;
        }

        if (textState == FileProbe.Unreadable || text is null)
        {
            return false;
        }

        var lines = ReviewTextAnchors.SplitLines(text);
        if (anchor.NewLineCount != comment.NewLineEnd - comment.NewLineStart + 1)
        {
            return true;
        }

        var resolution = ReviewTextAnchors.Resolve(comment, lines);
        return resolution.State == ReviewAnchorState.Lost;
    }

    private static string? ResolveWorktreePath(string workspacePath, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        try
        {
            var root = Path.GetFullPath(workspacePath);
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return full.StartsWith(prefix, comparison) ? full : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private async Task<(FileProbe State, string? Text)> ProbeTextAsync(string fullPath, CancellationToken ct)
    {
        if (textCache.TryGetValue(fullPath, out var cached))
        {
            return cached;
        }

        (FileProbe State, string? Text) result;
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                result = (FileProbe.Missing, null);
            }
            else if (info.Length > MaxTextFileBytes)
            {
                AppLogs.Review.ZLogWarning($"cannot check stale anchor in '{fullPath}': file is larger than {MaxTextFileBytes} bytes");
                result = (FileProbe.Unreadable, null);
            }
            else
            {
                await using var stream = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    16 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                result = (FileProbe.Present, await reader.ReadToEndAsync(ct).ConfigureAwait(false));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.Review.ZLogWarning($"cannot read '{fullPath}' to check stale anchor: {exception.Message}");
            result = (FileProbe.Unreadable, null);
        }

        textCache[fullPath] = result;
        return result;
    }

    private async Task<(FileProbe State, string? Hash)> ProbeHashAsync(string fullPath, CancellationToken ct)
    {
        if (hashCache.TryGetValue(fullPath, out var cached))
        {
            return cached;
        }

        (FileProbe State, string? Hash) result;
        try
        {
            if (!File.Exists(fullPath))
            {
                result = (FileProbe.Missing, null);
            }
            else
            {
                await using var stream = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                result = (FileProbe.Present, Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.Review.ZLogWarning($"cannot hash '{fullPath}' to check stale region: {exception.Message}");
            result = (FileProbe.Unreadable, null);
        }

        hashCache[fullPath] = result;
        return result;
    }
}

internal static class ReviewStaleness
{
    public static Task<bool> IsStaleAsync(ReviewComment comment, TodoItem? step, CancellationToken ct) =>
        new ReviewStaleChecker().IsStaleAsync(comment, step, ct);

    public static Task<IReadOnlyList<ReviewComment>> MarkStaleAsync(
        IReadOnlyList<ReviewComment> comments,
        IReadOnlyDictionary<string, TodoItem> stepsById,
        CancellationToken ct) =>
        new ReviewStaleChecker().MarkStaleAsync(comments, stepsById, ct);

    /// <summary>Marks stale findings against the session's own plan read from <paramref name="todos"/>.</summary>
    public static async Task<IReadOnlyList<ReviewComment>> MarkStaleAsync(
        IReadOnlyList<ReviewComment> comments,
        ITodoStore? todos,
        string sessionId,
        CancellationToken ct)
    {
        if (todos is null || comments.Count == 0)
        {
            return comments;
        }

        var stepsById = new Dictionary<string, TodoItem>(StringComparer.Ordinal);
        try
        {
            foreach (var item in await todos.ListAsync(sessionId, ct).ConfigureAwait(false))
            {
                stepsById[item.Id] = item;
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // Without the plan no reviewed sha can be proven superseded; keep the comments readable instead of failing the caller.
            AppLogs.Review.ZLogWarning($"could not read the plan to mark stale findings of session '{sessionId}': {exception.Message}");
            return comments;
        }

        return await new ReviewStaleChecker().MarkStaleAsync(comments, stepsById, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// How many open reviewer findings each file of a workspace and session still has, excluding stale findings. Same
    /// judgement as the review gate and the review panel: draft or sent, any severity, reviewer-authored, not archived;
    /// user comments and stale findings count for nothing. Review-level comments are grouped under an empty path.
    /// </summary>
    public static async Task<IReadOnlyList<FileBlockingCount>> OpenBlockingByFileAsync(
        ReviewStore store,
        ITodoStore? todos,
        string workspacePath,
        string sessionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(workspacePath) || string.IsNullOrWhiteSpace(sessionId))
        {
            return [];
        }

        var comments = await store
            .QueryAsync(
                new ReviewQuery { WorkspacePath = workspacePath, SessionId = sessionId, Limit = int.MaxValue },
                ct)
            .ConfigureAwait(false);
        var stepsById = new Dictionary<string, TodoItem>(StringComparer.Ordinal);
        if (todos is not null)
        {
            foreach (var item in await todos.ListAsync(sessionId, ct).ConfigureAwait(false))
            {
                stepsById[item.Id] = item;
            }
        }

        var marked = await new ReviewStaleChecker().MarkStaleAsync(comments, stepsById, ct).ConfigureAwait(false);
        return marked
            .Where(static comment => comment.Author == ReviewAuthor.Reviewer && comment.IsOpen && !comment.Stale)
            .GroupBy(static comment => comment.FilePath, StringComparer.Ordinal)
            .Select(static group => new FileBlockingCount(group.Key, group.Count()))
            .OrderBy(static file => file.FilePath, StringComparer.Ordinal)
            .ToArray();
    }

    public static string? HashFile(string fullPath) => HashFile(fullPath, out _);

    public static string? HashFile(string fullPath, out string? error)
    {
        try
        {
            using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);
            error = null;
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = exception.Message;
            AppLogs.File.ZLogWarning($"could not hash '{fullPath}': {exception.Message}");
            return null;
        }
    }
}
