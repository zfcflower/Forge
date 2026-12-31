using Forge.Abstractions;

namespace Forge.App.Backend;

internal sealed partial class ForgeBackendService
{
    private async Task<T> RunReviewMutationAsync<T>(
        string workspacePath,
        Func<Task<T>> action,
        CancellationToken ct = default) =>
        await _reviewLock.RunAsync(workspacePath, action, ct).ConfigureAwait(false);

    private async Task RunReviewMutationAsync(
        string workspacePath,
        Func<Task> action,
        CancellationToken ct = default) =>
        await _reviewLock.RunAsync(workspacePath, action, ct).ConfigureAwait(false);

    private async Task<T> RunReviewMutationAsync<T>(
        IReadOnlyList<string> workspacePaths,
        Func<Task<T>> action,
        CancellationToken ct = default)
    {
        if (workspacePaths.Count == 0)
        {
            return await _reviewLock.RunAsync(string.Empty, action, ct).ConfigureAwait(false);
        }

        return await RunAtAsync(0).ConfigureAwait(false);

        async Task<T> RunAtAsync(int index) =>
            index == workspacePaths.Count - 1
                ? await _reviewLock.RunAsync(workspacePaths[index], action, ct).ConfigureAwait(false)
                : await _reviewLock.RunAsync(workspacePaths[index], () => RunAtAsync(index + 1), ct).ConfigureAwait(false);
    }

    private async Task RunReviewMutationAsync(
        IReadOnlyList<string> workspacePaths,
        Func<Task> action,
        CancellationToken ct = default) =>
        await RunReviewMutationAsync<object?>(
                workspacePaths,
                async () =>
                {
                    await action().ConfigureAwait(false);
                    return null;
                },
                ct)
            .ConfigureAwait(false);

    private async Task<string> ReviewWorkspaceOfIdAsync(long id, CancellationToken ct)
    {
        var comment = await _reviews.GetAsync(id, ct).ConfigureAwait(false);
        return comment?.WorkspacePath ?? string.Empty;
    }

    private async Task<IReadOnlyList<string>> ReviewWorkspaceOfIdsAsync(IReadOnlyList<long> ids, CancellationToken ct)
    {
        var workspaces = new List<string>();
        var seen = new HashSet<string>(PathComparer);
        for (var index = 0; index < ids.Count; index++)
        {
            var comment = await _reviews.GetAsync(ids[index], ct).ConfigureAwait(false);
            if (comment is { WorkspacePath.Length: > 0 } && seen.Add(comment.WorkspacePath))
            {
                workspaces.Add(comment.WorkspacePath);
            }
        }

        // Acquire every workspace in one deterministic order so a batch spanning two workspaces cannot deadlock with a
        // single-workspace mutation.
        workspaces.Sort(PathComparer);
        return workspaces;
    }

    private async Task<string> ReviewWorkspaceOfSessionAsync(string sessionId, CancellationToken ct)
    {
        var session = await _sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        return session is null ? string.Empty : ResolveSessionWorkingDirectory(session);
    }
}
