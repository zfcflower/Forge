using Forge.Abstractions;
using Forge.App.Logging;
using Forge.Core.Storage;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// Pure routing policy for where a review comment batch is delivered:
/// <list type="bullet">
///   <item>An Active main session (<c>parent_session_id == null</c>) -&gt; itself.</item>
///   <item>An Active model-spawned sub-agent (<c>parent_session_id != null</c>) -&gt; its nearest main ancestor session.</item>
///   <item>Archived, deleted, missing or unopenable target -&gt; an active main session of the same workspace.</item>
/// </list>
/// </summary>
internal static class ReviewTargetRouter
{
    private const int MaxLineageDepth = 8;

    public static async Task<string?> ResolveAsync(
        string ownerSessionId,
        Func<string, CancellationToken, Task<SessionInfo?>> getSession,
        Func<string, CancellationToken, Task<SessionInfo?>> findActiveRootByWorkspace,
        Func<SessionInfo, CancellationToken, Task<bool>> ensureOpenWritableTab,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ownerSessionId))
        {
            return null;
        }

        var owner = await getSession(ownerSessionId, ct).ConfigureAwait(true);
        if (owner is null)
        {
            return null;
        }

        var preferred = await ResolveOwningAgentSessionAsync(owner, getSession, ct).ConfigureAwait(true);
        if (preferred is { Status: SessionStatus.Active }
            && await ensureOpenWritableTab(preferred, ct).ConfigureAwait(true))
        {
            return preferred.Id;
        }

        // Target is archived/deleted/unopenable: fall back to the active root session of this lineage/workspace.
        var root = await FindActiveRootAsync(preferred ?? owner, getSession, findActiveRootByWorkspace, ct).ConfigureAwait(true);
        if (root is { Status: SessionStatus.Active }
            && await ensureOpenWritableTab(root, ct).ConfigureAwait(true))
        {
            return root.Id;
        }

        return null;
    }

    private static async Task<SessionInfo?> ResolveOwningAgentSessionAsync(
        SessionInfo current,
        Func<string, CancellationToken, Task<SessionInfo?>> getSession,
        CancellationToken ct)
    {
        var cursor = current;
        for (var depth = 0; depth < MaxLineageDepth; depth++)
        {
            if (cursor.ParentSessionId is not { Length: > 0 } parentId)
            {
                return cursor;
            }

            var parent = await getSession(parentId, ct).ConfigureAwait(true);
            if (parent is null)
            {
                return cursor;
            }

            cursor = parent;
        }

        return cursor;
    }

    private static async Task<SessionInfo?> FindActiveRootAsync(
        SessionInfo start,
        Func<string, CancellationToken, Task<SessionInfo?>> getSession,
        Func<string, CancellationToken, Task<SessionInfo?>> findActiveRootByWorkspace,
        CancellationToken ct)
    {
        var cursor = start;
        for (var depth = 0; depth < MaxLineageDepth && cursor.ParentSessionId is { Length: > 0 } parentId; depth++)
        {
            var parent = await getSession(parentId, ct).ConfigureAwait(true);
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

        return string.IsNullOrWhiteSpace(start.WorkspacePath)
            ? null
            : await findActiveRootByWorkspace(start.WorkspacePath, ct).ConfigureAwait(true);
    }
}

internal sealed partial class MainWindowViewModel
{
    /// <summary>
    /// Resolves which live session tab receives review comments owned by <paramref name="ownerSessionId"/>, opening
    /// that tab in the background when it is active but not currently open.
    /// </summary>
    private Task<string?> ResolveReviewTargetSessionAsync(string ownerSessionId, CancellationToken ct) =>
        ReviewTargetRouter.ResolveAsync(
            ownerSessionId,
            GetReviewSessionInfoAsync,
            FindActiveRootForWorkspaceAsync,
            EnsureReviewTargetTabOpenAsync,
            ct);

    private async Task<SessionInfo?> GetReviewSessionInfoAsync(string sessionId, CancellationToken ct)
    {
        try
        {
            return await BackgroundRead
                .RunAsync(token => composition.Sessions.GetSessionAsync(sessionId, token), ct)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Review.ZLogWarning($"review target session '{sessionId}' could not be read: {exception.Message}");
            return null;
        }
    }

    private async Task<SessionInfo?> FindActiveRootForWorkspaceAsync(string workspacePath, CancellationToken ct)
    {
        if (activeSession is { IsReadOnlyView: false } active
            && OccupancyKey.Same(active.Info.WorkspacePath, workspacePath))
        {
            return active.Info;
        }

        try
        {
            if (composition.Sessions is not ISessionCatalog catalog)
            {
                return null;
            }

            var activeSessions = await BackgroundRead
                .RunAsync(
                    token => catalog.QueryAsync(
                        new SessionQuery
                        {
                            Status = SessionStatus.Active,
                            ParentSessionId = string.Empty,
                            WorkspacePath = string.IsNullOrWhiteSpace(workspacePath) ? null : workspacePath,
                        },
                        token),
                    ct)
                .ConfigureAwait(true);
            foreach (var session in activeSessions)
            {
                if (session.ParentSessionId is null && OccupancyKey.Same(session.WorkspacePath, workspacePath))
                {
                    return session;
                }
            }

            return null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Review.ZLogWarning($"active root for review workspace '{workspacePath}' could not be queried: {exception.Message}");
            return null;
        }
    }

    private async Task<bool> EnsureReviewTargetTabOpenAsync(SessionInfo target, CancellationToken ct)
    {
        if (sessions.TryGetValue(target.Id, out var existing))
        {
            return !existing.IsReadOnlyView;
        }

        if (target.ParentSessionId is not null)
        {
            return false;
        }

        try
        {
            await OpenSessionAsync(target, activate: false, ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or IOException)
        {
            AppLogs.Review.ZLogWarning($"review target session '{target.Id}' could not be opened: {exception.Message}");
            return false;
        }

        return sessions.TryGetValue(target.Id, out var opened) && !opened.IsReadOnlyView;
    }
}
