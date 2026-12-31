using Forge.Abstractions;

namespace Forge.App.Backend;

internal sealed partial class ForgeBackendService
{
    private const int ReviewTargetLineageDepth = 8;

    /// <summary>
    /// Resolves the live session that receives review comments owned by <paramref name="ownerSessionId"/>:
    /// an active root session receives its own comments, comments of a child session go to the nearest root
    /// ancestor, and comments of an archived/removed session fall back to the active root session of the same
    /// workspace. Returns null when no writable active session is available.
    /// </summary>
    public async Task<SessionInfo?> ResolveReviewTargetSessionAsync(string ownerSessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerSessionId))
        {
            return null;
        }

        var owner = await _sessions.GetSessionAsync(ownerSessionId, ct).ConfigureAwait(false);
        if (owner is null)
        {
            return null;
        }

        var preferred = await ResolveReviewOwningRootAsync(owner, ct).ConfigureAwait(false);
        if (preferred is { Status: SessionStatus.Active, ParentSessionId: null })
        {
            return preferred;
        }

        var fallback = await FindActiveReviewRootAsync(preferred, ct).ConfigureAwait(false);
        return fallback is { Status: SessionStatus.Active } ? fallback : null;
    }

    public async Task<int> ReassignReviewSessionAsync(
        IReadOnlyList<long> ids,
        string targetSessionId,
        CancellationToken ct = default)
    {
        var workspaces = await ReviewWorkspaceOfIdsAsync(ids, ct).ConfigureAwait(false);
        return await RunReviewMutationAsync(
            workspaces,
            () => _reviews.ReassignSessionAsync(ids, targetSessionId, ct),
            ct).ConfigureAwait(false);
    }

    private async Task<SessionInfo> ResolveReviewOwningRootAsync(SessionInfo current, CancellationToken ct)
    {
        var cursor = current;
        for (var depth = 0; depth < ReviewTargetLineageDepth; depth++)
        {
            if (cursor.ParentSessionId is not { Length: > 0 } parentId)
            {
                return cursor;
            }

            var parent = await _sessions.GetSessionAsync(parentId, ct).ConfigureAwait(false);
            if (parent is null)
            {
                return cursor;
            }

            cursor = parent;
        }

        return cursor;
    }

    private async Task<SessionInfo?> FindActiveReviewRootAsync(SessionInfo start, CancellationToken ct)
    {
        var cursor = start;
        for (var depth = 0; depth < ReviewTargetLineageDepth && cursor.ParentSessionId is { Length: > 0 } parentId; depth++)
        {
            var parent = await _sessions.GetSessionAsync(parentId, ct).ConfigureAwait(false);
            if (parent is null)
            {
                break;
            }

            cursor = parent;
            if (cursor.ParentSessionId is null && cursor.Status == SessionStatus.Active)
            {
                return cursor;
            }
        }

        if (cursor.ParentSessionId is null && cursor.Status == SessionStatus.Active)
        {
            return cursor;
        }

        if (string.IsNullOrWhiteSpace(start.WorkspacePath))
        {
            return null;
        }

        try
        {
            var activeSessions = await _sessions
                .QueryAsync(
                    new SessionQuery
                    {
                        Status = SessionStatus.Active,
                        ParentSessionId = string.Empty,
                        WorkspacePath = start.WorkspacePath,
                    },
                    ct)
                .ConfigureAwait(false);
            for (var i = 0; i < activeSessions.Count; i++)
            {
                var candidate = activeSessions[i];
                if (candidate.ParentSessionId is null
                    && SameWorkspacePath(candidate.WorkspacePath, start.WorkspacePath))
                {
                    return candidate;
                }
            }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            Forge.Logging.ForgeLog.Warn("review", $"could not query the active root for review workspace '{start.WorkspacePath}': {ex.Message}");
        }

        return null;
    }

    private static bool SameWorkspacePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        var left = a.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var right = b.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(
            left,
            right,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
