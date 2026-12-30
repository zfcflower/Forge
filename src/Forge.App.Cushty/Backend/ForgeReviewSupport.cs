using System.Security.Cryptography;
using System.Text;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Workspace;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// Stale-finding and open-blocking queries matching the desktop review panel: a reviewer finding is stale when its anchor no
/// longer resolves in the worktree AND a newer commit of the step superseded the reviewed sha.
/// </summary>
internal sealed class ForgeReviewStaleness
{
    private const long MaxTextFileBytes = 2 * 1024 * 1024;

    private enum ProbeState
    {
        Present,
        Missing,
        Unreadable,
    }

    private readonly Dictionary<string, (ProbeState State, string? Text)> _textCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ProbeState State, string? Hash)> _hashCache = new(StringComparer.Ordinal);

    internal async Task<bool> IsStaleAsync(ReviewComment comment, TodoItem? step, CancellationToken ct)
    {
        if (comment.Origin is not { } origin || string.IsNullOrWhiteSpace(origin.ReviewedSha) || step is null)
        {
            return false;
        }

        if (!string.Equals(origin.TodoId, step.Id, StringComparison.Ordinal))
        {
            return false;
        }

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
        for (var i = 0; i < comments.Count; i++)
        {
            var comment = comments[i];
            stepsById.TryGetValue(comment.StepId ?? comment.Origin?.TodoId ?? string.Empty, out var step);
            marked.Add(await IsStaleAsync(comment, step, ct).ConfigureAwait(false)
                ? comment with { Stale = true }
                : comment);
            ct.ThrowIfCancellationRequested();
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
                ProbeState.Missing => true,
                ProbeState.Unreadable => false,
                _ => region.IsOutdatedAgainst(hash),
            };
        }

        if (comment.Anchor is not { } anchor)
        {
            return false;
        }

        var (textState, text) = await ProbeTextAsync(full, ct).ConfigureAwait(false);
        if (textState == ProbeState.Missing)
        {
            return true;
        }

        if (textState == ProbeState.Unreadable || text is null)
        {
            return false;
        }

        var lines = ForgeReviewTextAnchors.SplitLines(text);
        if (anchor.NewLineCount != comment.NewLineEnd - comment.NewLineStart + 1)
        {
            return true;
        }

        var resolution = ForgeReviewTextAnchors.Resolve(comment, lines);
        return resolution.State == ForgeReviewAnchorState.Lost;
    }

    internal static string? ResolveWorktreePath(string workspacePath, string relativePath)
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
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private async Task<(ProbeState State, string? Text)> ProbeTextAsync(string fullPath, CancellationToken ct)
    {
        if (_textCache.TryGetValue(fullPath, out var cached))
        {
            return cached;
        }

        (ProbeState State, string? Text) result;
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                result = (ProbeState.Missing, null);
            }
            else if (info.Length > MaxTextFileBytes)
            {
                ForgeLog.Warn("review", $"cannot check stale anchor in '{fullPath}': file is larger than {MaxTextFileBytes} bytes");
                result = (ProbeState.Unreadable, null);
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
                result = (ProbeState.Present, await reader.ReadToEndAsync(ct).ConfigureAwait(false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("review", $"cannot read '{fullPath}' to check stale anchor: {ex.Message}");
            result = (ProbeState.Unreadable, null);
        }

        _textCache[fullPath] = result;
        return result;
    }

    private async Task<(ProbeState State, string? Hash)> ProbeHashAsync(string fullPath, CancellationToken ct)
    {
        if (_hashCache.TryGetValue(fullPath, out var cached))
        {
            return cached;
        }

        (ProbeState State, string? Hash) result;
        try
        {
            if (!File.Exists(fullPath))
            {
                result = (ProbeState.Missing, null);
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
                result = (ProbeState.Present, Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("review", $"cannot hash '{fullPath}' to check stale region: {ex.Message}");
            result = (ProbeState.Unreadable, null);
        }

        _hashCache[fullPath] = result;
        return result;
    }
}

internal static class ForgeReviewSupport
{
    public static string? HashFile(string fullPath)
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
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("review", $"cannot hash '{fullPath}' for region comment: {ex.Message}");
            return null;
        }
    }

    public static async Task<IReadOnlyList<ReviewComment>> MarkStaleAsync(
        ReviewStore store,
        ITodoStore todos,
        string workspacePath,
        string sessionId,
        IReadOnlyList<ReviewComment> comments,
        CancellationToken ct)
    {
        if (comments.Count == 0)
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
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("review", $"could not read the plan to mark stale findings of session '{sessionId}': {ex.Message}");
            return comments;
        }

        return await new ForgeReviewStaleness().MarkStaleAsync(comments, stepsById, ct).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<long>> OutdatedRegionIdsAsync(
        string workspacePath,
        IReadOnlyList<ReviewComment> comments,
        CancellationToken ct)
    {
        var hasRegion = false;
        for (var i = 0; i < comments.Count; i++)
        {
            if (comments[i].Region is not null)
            {
                hasRegion = true;
                break;
            }
        }

        if (!hasRegion)
        {
            return [];
        }

        var hashes = new Dictionary<string, string?>(StringComparer.Ordinal);
        var result = new HashSet<long>();
        for (var i = 0; i < comments.Count; i++)
        {
            var comment = comments[i];
            if (comment.Region is not { } region)
            {
                continue;
            }

            if (!hashes.TryGetValue(comment.FilePath, out var hash))
            {
                hash = null;
                var full = ForgeReviewStaleness.ResolveWorktreePath(workspacePath, comment.FilePath);
                if (full is not null && File.Exists(full))
                {
                    try
                    {
                        await using var stream = new FileStream(
                            full,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete,
                            64 * 1024,
                            useAsync: true);
                        hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        ForgeLog.Warn("review", $"cannot hash '{full}' for its region comments: {ex.Message}");
                    }
                }

                hashes[comment.FilePath] = hash;
            }

            if (region.IsOutdatedAgainst(hash))
            {
                result.Add(comment.Id);
            }
        }

        return [.. result];
    }

    public static async Task<IReadOnlyList<FileBlockingCount>> OpenBlockingByFileAsync(
        ReviewStore store,
        ITodoStore todos,
        string workspacePath,
        string sessionId,
        CancellationToken ct)
    {
        var comments = await store
            .QueryAsync(
                new ReviewQuery { WorkspacePath = workspacePath, SessionId = sessionId, Limit = int.MaxValue },
                ct)
            .ConfigureAwait(false);
        var marked = await MarkStaleAsync(store, todos, workspacePath, sessionId, comments, ct).ConfigureAwait(false);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < marked.Count; i++)
        {
            var comment = marked[i];
            if (comment.Author != ReviewAuthor.Reviewer || !comment.IsOpen || comment.Stale)
            {
                continue;
            }

            counts[comment.FilePath] = counts.TryGetValue(comment.FilePath, out var count) ? count + 1 : 1;
        }

        var result = new List<FileBlockingCount>(counts.Count);
        foreach (var pair in counts.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            result.Add(new FileBlockingCount(pair.Key, pair.Value));
        }

        return result;
    }
}
