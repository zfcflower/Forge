using System.Collections.Concurrent;
using System.Diagnostics;
using Forge.IO;
using Forge.Logging;
using Forge.Workspace;

namespace Forge.App.Cushty.Backend;

internal sealed partial class ForgeBackendService
{
    private static readonly TimeSpan SidebarGitStateLifetime = TimeSpan.FromSeconds(15);
    private const int MaxSidebarGitReads = 4;

    private readonly record struct SidebarCheckoutCacheEntry(
        GitHead Head,
        GitOperationKind Operation,
        bool Sparse,
        bool SparseChecked,
        bool ReadOk,
        long Stamp);

    private sealed class SidebarGitReadState(bool reuseStale)
    {
        public bool ReuseStale { get; } = reuseStale;
        public bool UsedStale { get; set; }
    }

    private readonly ConcurrentDictionary<string, SidebarCheckoutCacheEntry> _sidebarCheckoutCache = new(PathComparer);
    private readonly ConcurrentDictionary<string, (string? Branch, long Stamp)> _sidebarDefaultBranchCache = new(PathComparer);
    private readonly ConcurrentDictionary<string, (IReadOnlyList<GitWorktree>? List, long Stamp, HashSet<string> Judged)> _sidebarWorktreeListCache = new(PathComparer);

    public void InvalidateSidebarGitState()
    {
        _sidebarCheckoutCache.Clear();
        _sidebarDefaultBranchCache.Clear();
        _sidebarWorktreeListCache.Clear();
    }

    private static bool SidebarGitFresh(long stamp, long now) =>
        Stopwatch.GetElapsedTime(stamp, now) < SidebarGitStateLifetime;

    private async Task<SidebarCheckoutCacheEntry> ReadSidebarCheckoutStateAsync(
        string directory,
        bool includeSparse,
        SidebarGitReadState readState,
        CancellationToken ct)
    {
        if (!Directory.Exists(directory))
        {
            return new SidebarCheckoutCacheEntry(GitHead.NotRepository, GitOperationKind.None, false, false, true, Stopwatch.GetTimestamp());
        }

        var now = Stopwatch.GetTimestamp();
        if (_sidebarCheckoutCache.TryGetValue(directory, out var cached))
        {
            var fresh = SidebarGitFresh(cached.Stamp, now);
            if ((fresh || readState.ReuseStale)
                && (!includeSparse || cached.SparseChecked || cached.Head.Kind == GitHeadKind.NotRepository || !cached.ReadOk))
            {
                if (!fresh)
                {
                    readState.UsedStale = true;
                }

                return cached;
            }
        }

        SidebarCheckoutCacheEntry entry;
        try
        {
            var (head, operation) = await _git.GetCheckoutStateAsync(directory, ct).ConfigureAwait(false);
            var sparse = false;
            var sparseChecked = false;
            if (includeSparse && head.Kind != GitHeadKind.NotRepository)
            {
                sparse = await _git.GetSparseConfigAsync(directory, ct).ConfigureAwait(false) is not null;
                sparseChecked = true;
            }

            entry = new SidebarCheckoutCacheEntry(head, operation, sparse, sparseChecked, true, Stopwatch.GetTimestamp());
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            ForgeLog.Warn("tree", $"could not read the checkout state of '{directory}': {exception.Message}");
            entry = new SidebarCheckoutCacheEntry(GitHead.NotRepository, GitOperationKind.None, false, false, false, Stopwatch.GetTimestamp());
        }

        _sidebarCheckoutCache[directory] = entry;
        return entry;
    }

    private SidebarCheckoutCacheEntry? CachedSidebarCheckoutState(string directory)
    {
        return _sidebarCheckoutCache.TryGetValue(directory, out var entry) ? entry : null;
    }

    private async Task<string?> ReadSidebarDefaultBranchAsync(string root, SidebarGitReadState readState, CancellationToken ct)
    {
        var now = Stopwatch.GetTimestamp();
        if (_sidebarDefaultBranchCache.TryGetValue(root, out var cached))
        {
            var fresh = SidebarGitFresh(cached.Stamp, now);
            if (fresh || readState.ReuseStale)
            {
                if (!fresh)
                {
                    readState.UsedStale = true;
                }

                return cached.Branch;
            }
        }

        string? branch = null;
        try
        {
            if (Directory.Exists(root))
            {
                branch = await _git.GetDefaultBranchAsync(root, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            ForgeLog.Warn("tree", $"could not read the default branch of '{root}': {exception.Message}");
        }

        _sidebarDefaultBranchCache[root] = (branch, Stopwatch.GetTimestamp());
        return branch;
    }

    private async Task<IReadOnlyList<GitWorktree>?> ReadSidebarWorktreeListAsync(
        string root,
        IReadOnlySet<string> linkedPaths,
        SidebarGitReadState readState,
        CancellationToken ct)
    {
        var now = Stopwatch.GetTimestamp();
        if (_sidebarWorktreeListCache.TryGetValue(root, out var cached))
        {
            var fresh = SidebarGitFresh(cached.Stamp, now);
            if ((fresh || readState.ReuseStale)
                && (cached.List is null
                    || linkedPaths.All(path => cached.Judged.Contains(path)
                                               || SidebarFindWorktree(cached.List, path) is not null
                                               || !Directory.Exists(path))))
            {
                if (!fresh)
                {
                    readState.UsedStale = true;
                }

                return cached.List;
            }
        }

        IReadOnlyList<GitWorktree>? list = null;
        try
        {
            if (Directory.Exists(root))
            {
                list = await _git.ListWorktreesAsync(root, ct).ConfigureAwait(false);
                if (list.Count == 0)
                {
                    ForgeLog.Warn("tree", $"the worktree list of '{root}' came back empty; its workspaces stay unverified");
                    list = null;
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            ForgeLog.Warn("tree", $"could not list the worktrees of '{root}': {exception.Message}");
        }

        _sidebarWorktreeListCache[root] = (list, Stopwatch.GetTimestamp(), new HashSet<string>(linkedPaths, PathComparer));
        return list;
    }

    private static GitWorktree? SidebarFindWorktree(IReadOnlyList<GitWorktree> list, string directory)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (SameDirectory(list[i].Path, directory))
            {
                return list[i];
            }
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (SidebarSameWorktreePath(list[i].Path, directory))
            {
                return list[i];
            }
        }

        return null;
    }

    private static bool SidebarSameWorktreePath(string left, string right)
    {
        if (SameDirectory(left, right))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return WorkspacePath.SamePath(left, right);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private void PruneSidebarGitCaches(
        IReadOnlySet<string> repositoryRoots,
        IReadOnlySet<string> directories)
    {
        foreach (var key in _sidebarDefaultBranchCache.Keys)
        {
            if (!repositoryRoots.Contains(key))
            {
                _sidebarDefaultBranchCache.TryRemove(key, out _);
            }
        }

        foreach (var key in _sidebarWorktreeListCache.Keys)
        {
            if (!repositoryRoots.Contains(key))
            {
                _sidebarWorktreeListCache.TryRemove(key, out _);
            }
        }

        foreach (var key in _sidebarCheckoutCache.Keys)
        {
            if (!directories.Contains(key))
            {
                _sidebarCheckoutCache.TryRemove(key, out _);
            }
        }
    }
}
