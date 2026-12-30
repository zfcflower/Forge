using Forge.Abstractions;
using Forge.Core.Tools;
using Forge.Logging;
using Forge.Workspace;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// Reads the branch's unowned commits over the app's git layer: commits in the default branch's merge-base..HEAD range that
/// no step of the session claims. Used by the plan panel to list them and by a review to turn <c>commit:&lt;sha&gt;</c>
/// into the synthetic step that review runs on. Results are cached per session/worktree while HEAD is unchanged and the
/// cache is dropped whenever the todo store changes (owned commits).
/// </summary>
internal sealed class ForgeAdoptedCommitSource : IAdoptedCommitSource
{
    internal const int CommitListLimit = 200;
    private const int MaxCacheEntries = 32;

    private readonly GitCli _git;
    private readonly ITodoStore _todos;
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    public ForgeAdoptedCommitSource(GitCli git, ITodoStore todos)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(todos);
        _git = git;
        _todos = todos;
        _todos.Changed += _ => Invalidate();
    }

    public async Task<IReadOnlyList<AdoptedCommit>> ListAsync(string sessionId, string workingDirectory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return [];
        }

        try
        {
            var head = await _git.RevParseAsync(workingDirectory, "HEAD", ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(head))
            {
                return [];
            }

            var key = CacheKey(sessionId, workingDirectory);
            lock (_cacheLock)
            {
                if (_cache.TryGetValue(key, out var cached)
                    && string.Equals(cached.Head, head, StringComparison.OrdinalIgnoreCase))
                {
                    return cached.Commits;
                }
            }

            var owned = await OwnedShasAsync(sessionId, ct).ConfigureAwait(false);
            var commits = await ReadRangeAsync(workingDirectory, head, ct).ConfigureAwait(false);
            var adopted = new List<AdoptedCommit>(commits.Count);
            foreach (var commit in commits)
            {
                if (!owned.Contains(commit.Sha))
                {
                    adopted.Add(commit);
                }
            }

            var result = adopted.ToArray();
            lock (_cacheLock)
            {
                if (_cache.Count >= MaxCacheEntries && !_cache.ContainsKey(key))
                {
                    _cache.Clear();
                }

                _cache[key] = new CacheEntry(head, result);
            }

            return result;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("review", $"could not list adopted commits in '{workingDirectory}': {exception.Message}");
            return [];
        }
    }

    public async Task<AdoptedCommit?> FindAsync(
        string sessionId,
        string workingDirectory,
        string sha,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || string.IsNullOrWhiteSpace(sha))
        {
            return null;
        }

        foreach (var commit in await ListAsync(sessionId, workingDirectory, ct).ConfigureAwait(false))
        {
            if (string.Equals(commit.Sha, sha, StringComparison.OrdinalIgnoreCase))
            {
                return commit;
            }
        }

        return null;
    }

    private void Invalidate()
    {
        lock (_cacheLock)
        {
            _cache.Clear();
        }
    }

    private static string CacheKey(string sessionId, string workingDirectory)
    {
        var path = Path.TrimEndingDirectorySeparator(workingDirectory.Trim());
        if (OperatingSystem.IsWindows())
        {
            path = path.ToUpperInvariant();
        }

        return sessionId + "\u001f" + path;
    }

    private async Task<HashSet<string>> OwnedShasAsync(string sessionId, CancellationToken ct)
    {
        var items = await _todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            foreach (var sha in item.AllCommitIds())
            {
                owned.Add(sha);
            }
        }

        return owned;
    }

    private async Task<IReadOnlyList<AdoptedCommit>> ReadRangeAsync(
        string workingDirectory,
        string head,
        CancellationToken ct)
    {
        var baseBranch = await _git.GetDefaultBranchAsync(workingDirectory, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseBranch))
        {
            return [];
        }

        var mergeBase = await _git.GetMergeBaseAsync(workingDirectory, baseBranch, head, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(mergeBase))
        {
            return [];
        }

        var commits = await _git
            .GetCommitsAsync(workingDirectory, mergeBase, head, CommitListLimit, ct)
            .ConfigureAwait(false);
        var adopted = new List<AdoptedCommit>(commits.Count);
        foreach (var commit in commits)
        {
            adopted.Add(new AdoptedCommit(commit.Sha, commit.Subject, commit.AuthorDate));
        }

        return adopted;
    }

    private sealed record CacheEntry(string Head, IReadOnlyList<AdoptedCommit> Commits);
}
