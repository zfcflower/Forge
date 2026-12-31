using Forge.Abstractions;
using Forge.Core.Tools;
using Forge.Workspace;

namespace Forge.App.Backend;

/// <summary>
/// Builds the git side of a review request: the changed paths and commits of the requested <see cref="ReviewScope"/>. The
/// diff itself is not read - the reviewer fetches it with <c>git_diff</c> from the range the package text states - so a
/// change larger than git's capture limit still resolves to its scope. A commitless step review narrows to that session's
/// own paths - the same ones its commit would take - so the change set and the diff the reviewer reads describe one change
/// set instead of the worktree's whole unrelated state; every other request reads exactly the range it named.
/// </summary>
internal sealed class ForgeReviewChangeSetSource(GitCli git, ISessionCommitScopeSource scopes)
    : IReviewChangeSetSource
{
    /// <summary>Commits listed for a range review, newest first; the cap keeps a long branch's list bounded.</summary>
    internal const int DefaultCommitListLimit = 1_000;

    private readonly int commitCap = DefaultCommitListLimit;

    /// <summary>
    /// Reads one change set: the requested scope resolved against the worktree, narrowed to the requested paths (or, for a
    /// commitless step review, the session's own paths). Runs once per review on a background thread, so it keeps one pass
    /// and no state.
    /// </summary>
    public async Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var directory = request.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return ReviewChangeSetResult.Failed("The session has no working directory, so there is nothing to review.");
        }

        try
        {
            var narrowing = await NarrowAsync(request, ct).ConfigureAwait(false);

            // A session whose own paths are empty has nothing of its own to review, and an empty path list in a change set means
            // "the whole worktree" - so this cannot be expressed by narrowing and has to be answered here, before git reads the
            // shared worktree. Narrowing answers an empty review before git reads anything.
            if (narrowing.Empty)
            {
                return ReviewChangeSetResult.Ok(
                    new ReviewChangeSet
                    {
                        WorkingDirectory = directory,
                        Scope = request.Scope,
                        Files = [],
                        Commits = [],
                    });
            }

            var paths = narrowing.Paths;

            // Inside the try with everything else: a git that cannot start (missing binary, a broken install) throws from
            // here too, and the caller must get that as reviewable text rather than as a failed agent turn.
            if (await git.GetRepositoryRootAsync(directory, ct).ConfigureAwait(false) is null)
            {
                return ReviewChangeSetResult.Failed($"'{directory}' is not inside a git repository, so there is no change set to review.");
            }

            var status = await git.GetBranchStatusAsync(directory, ct).ConfigureAwait(false);

            // Null only in an unborn repository: there is no HEAD to review against yet.
            var worktreeHead = status.HeadCommit;

            var built = await BuildScopeAsync(directory, request.Scope, paths, worktreeHead, ct).ConfigureAwait(false);
            if (built.Error is { } error)
            {
                return ReviewChangeSetResult.Failed(error);
            }

            IReadOnlyList<string> files = built.Files;
            if (request.WorktreePaths.Count > 0)
            {
                var worktreeFiles = await BuildWorktreeFilesAsync(directory, request.WorktreePaths, worktreeHead, ct).ConfigureAwait(false);
                var merged = new SortedSet<string>(files, StringComparer.Ordinal);
                foreach (var file in worktreeFiles)
                {
                    merged.Add(file);
                }

                files = [.. merged];
            }

            return ReviewChangeSetResult.Ok(
                new ReviewChangeSet
                {
                    WorkingDirectory = directory,
                    Branch = status.Branch,
                    HeadCommit = built.Head,
                    Base = built.Base,
                    Scope = request.Scope,
                    WorktreeHead = worktreeHead,
                    IncludesWorktree = request.Scope is ReviewScope.Branch or ReviewScope.Uncommitted
                                      || request.WorktreePaths.Count > 0,
                    SingleSpan = built.SingleSpan,
                    Paths = paths,
                    WorktreePaths = request.WorktreePaths,
                    Files = files,
                    Commits = built.Commits,
                });
        }
        catch (GitOutputTruncatedException)
        {
            return ReviewChangeSetResult.Failed(
                "The change list is larger than git's capture limit; narrow it with paths.",
                canFallbackToFull: false);
        }
        catch (GitException exception)
        {
            return ReviewChangeSetResult.Failed(exception.Message);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return ReviewChangeSetResult.Failed("Reading the change set failed: " + exception.Message);
        }
    }

    /// <summary>What one scope resolved to, or why it resolved to nothing.</summary>
    private sealed record ScopeBuild(
        IReadOnlyList<string> Files,
        string? Base,
        string? Head,
        IReadOnlyList<ReviewCommit> Commits)
    {
        public string? Error { get; init; }

        public bool SingleSpan { get; init; } = true;

        public static ScopeBuild Failed(string error) =>
            new([], null, null, []) { Error = error };
    }

    /// <summary>Resolves the requested scope to its changed paths, a start commit and a list of commits.</summary>
    private async Task<ScopeBuild> BuildScopeAsync(
        string directory,
        ReviewScope scope,
        IReadOnlyList<string> paths,
        string? worktreeHead,
        CancellationToken ct)
    {
        switch (scope)
        {
            case ReviewScope.Uncommitted:
            {
                var options = new GitDiffOptions
                {
                    // No HEAD yet (an unborn branch) means the index and worktree against the empty tree are the change set,
                    // so a staged-only file counts instead of being absent from both the worktree diff and the untracked list.
                    From = worktreeHead ?? GitCli.EmptyTreeSha,
                    Paths = paths,
                    IncludeUntracked = true,
                };
                var files = await git.GetChangedPathsAsync(directory, options, ct).ConfigureAwait(false);
                return new ScopeBuild(files, worktreeHead, worktreeHead, []);
            }

            case ReviewScope.Commit commit:
                return await BuildCommitsAsync(directory, [commit.Revision], paths, ct).ConfigureAwait(false);

            case ReviewScope.CommitSet set:
                return set.Revisions.Count == 0
                    ? ScopeBuild.Failed("The review has no commits to compare.")
                    : await BuildCommitsAsync(directory, set.Revisions, paths, ct).ConfigureAwait(false);

            case ReviewScope.CommitRange range:
                return await BuildRangeAsync(directory, range, paths, ct).ConfigureAwait(false);

            case ReviewScope.Branch branch:
                return await BuildBranchAsync(directory, branch.Base, paths, worktreeHead, ct).ConfigureAwait(false);

            default:
                return await BuildBranchAsync(directory, null, paths, worktreeHead, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The uncommitted working-tree changes (untracked files included) limited to the given repo-relative paths.</summary>
    private async Task<IReadOnlyList<string>> BuildWorktreeFilesAsync(
        string directory,
        IReadOnlyList<string> worktreePaths,
        string? worktreeHead,
        CancellationToken ct)
    {
        var options = new GitDiffOptions
        {
            From = worktreeHead ?? GitCli.EmptyTreeSha,
            Paths = worktreePaths,
            IncludeUntracked = true,
        };
        return await git.GetChangedPathsAsync(directory, options, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Branch scope: the merge-base of the base and HEAD (a base that moved ahead must not turn upstream commits into
    /// deletions) to the working tree, untracked files included, plus the commits the branch has since that fork point.
    /// </summary>
    private async Task<ScopeBuild> BuildBranchAsync(
        string directory,
        string? requestedBase,
        IReadOnlyList<string> paths,
        string? worktreeHead,
        CancellationToken ct)
    {
        var baseName = string.IsNullOrWhiteSpace(requestedBase)
            ? await git.GetDefaultBranchAsync(directory, ct).ConfigureAwait(false)
            : requestedBase.Trim();

        // Threaded into `git diff` after --end-of-options, but git would still read a leading '-' as an option of its own.
        if (baseName is { Length: > 0 } && baseName[0] == '-')
        {
            return ScopeBuild.Failed(
                $"Base '{baseName}' cannot be used: a leading '-' would be read as a git option rather than a revision.");
        }

        var baseSha = baseName is null
            ? null
            : await git.RevParseAsync(directory, baseName, ct).ConfigureAwait(false);
        if (baseName is not null && baseSha is null)
        {
            return ScopeBuild.Failed(
                $"Base '{baseName}' does not resolve in this repository; fetch first, or pass base explicitly.");
        }

        // Compare from the merge-base, not from the base itself: `git diff <base>` is two-dot and would show every
        // commit the base gained since the fork as a deletion in this change set, while the rest of the app (git_diff,
        // the pull request body) reads `base...HEAD`. The merge-base is also a sha, so the package can shorten it - a ref
        // name shortened to seven characters reads as `origin/`.
        if (baseSha is not null && worktreeHead is not null)
        {
            baseSha = await git.GetMergeBaseAsync(directory, baseSha, worktreeHead, ct).ConfigureAwait(false);
            if (baseSha is null)
            {
                return ScopeBuild.Failed(
                    $"Base '{baseName}' shares no history with HEAD, so there is no change set to compare.");
            }
        }

        // No base at all means nothing committed is in the change set, so it is the uncommitted tree against HEAD
        // (ReviewChangeSet.Base names that case); only an unborn repository has neither.
        var baseRevision = baseSha ?? worktreeHead;
        var options = new GitDiffOptions
        {
            // From the merge-base to the working tree in one read: that is the branch's commits plus everything uncommitted,
            // without a second diff of committed-then-uncommitted. An unborn repository compares against the empty tree, so a
            // staged-only file is still part of the change set.
            From = baseRevision ?? GitCli.EmptyTreeSha,
            Paths = paths,
            // git has no diff text for a file it does not track; the path list adds them.
            IncludeUntracked = true,
        };
        var files = await git.GetChangedPathsAsync(directory, options, ct).ConfigureAwait(false);

        var history = worktreeHead is null || baseRevision is null
            ? []
            : await ReadCommitsAsync(directory, baseRevision, worktreeHead, paths, ct).ConfigureAwait(false);
        return new ScopeBuild(files, baseRevision, worktreeHead, history);
    }

    /// <summary>
    /// The resolved commits oldest first. A <see cref="ReviewScope.CommitSet"/> names commits in whatever order its caller
    /// listed them (the steps of a set, a delta list, the panel's pick), so they are put on their parent chain before Base,
    /// HeadCommit and the newest-first package list are taken from them. Commits that are not one chain keep every parent
    /// before its children, then go by author date, with the caller's order breaking an exact tie.
    /// </summary>
    private static List<GitCommitInfo> ChronologicalOrder(IReadOnlyList<GitCommitInfo> resolved)
    {
        if (resolved.Count <= 1)
        {
            return [.. resolved];
        }

        var indexBySha = new Dictionary<string, int>(resolved.Count, StringComparer.Ordinal);
        for (var index = 0; index < resolved.Count; index++)
        {
            indexBySha[resolved[index].Sha] = index;
        }

        var parentIndex = new int[resolved.Count];
        Array.Fill(parentIndex, -1);
        var children = new List<int>?[resolved.Count];
        for (var index = 0; index < resolved.Count; index++)
        {
            var parents = resolved[index].ParentShas;
            if (parents.Count > 0
                && indexBySha.TryGetValue(parents[0], out var parent)
                && parent != index)
            {
                parentIndex[index] = parent;
                (children[parent] ??= []).Add(index);
            }
        }

        // A whole parent chain is walked from its oldest commit, whatever order the caller named it in.
        var starts = 0;
        var start = -1;
        for (var index = 0; index < resolved.Count; index++)
        {
            if (parentIndex[index] < 0)
            {
                starts++;
                start = index;
            }
        }

        if (starts == 1)
        {
            var chain = new List<GitCommitInfo>(resolved.Count);
            var visited = new bool[resolved.Count];
            for (var current = start; current >= 0 && !visited[current];)
            {
                visited[current] = true;
                chain.Add(resolved[current]);
                var next = children[current];
                current = next is { Count: 1 } && !visited[next[0]] ? next[0] : -1;
            }

            if (chain.Count == resolved.Count)
            {
                return chain;
            }
        }

        // Not one chain: every parent still precedes its children; unrelated commits go by author date (input order on a tie).
        var ordered = new List<GitCommitInfo>(resolved.Count);
        var emitted = new bool[resolved.Count];
        var ready = new List<int>(resolved.Count);
        for (var index = 0; index < resolved.Count; index++)
        {
            if (parentIndex[index] < 0)
            {
                ready.Add(index);
            }
        }

        while (ready.Count > 0)
        {
            var pick = 0;
            for (var candidate = 1; candidate < ready.Count; candidate++)
            {
                var left = resolved[ready[candidate]];
                var right = resolved[ready[pick]];
                if (left.AuthorDate < right.AuthorDate
                    || (left.AuthorDate == right.AuthorDate && ready[candidate] < ready[pick]))
                {
                    pick = candidate;
                }
            }

            var taken = ready[pick];
            ready.RemoveAt(pick);
            emitted[taken] = true;
            ordered.Add(resolved[taken]);
            if (children[taken] is { } takenChildren)
            {
                ready.AddRange(takenChildren);
            }
        }

        // Acyclic git history reaches every commit; keep any leftover listed rather than dropping it.
        for (var index = 0; index < resolved.Count; index++)
        {
            if (!emitted[index])
            {
                ordered.Add(resolved[index]);
            }
        }

        return ordered;
    }

    /// <summary>
    /// One list of commits: a single one against its first parent (a root commit against the empty tree), or a step's
    /// commits as one span against the oldest commit's first parent. Commits that are not a parent chain are read one by
    /// one against their own parents so interleaved unrelated commits never leak into the review.
    /// </summary>
    private async Task<ScopeBuild> BuildCommitsAsync(
        string directory,
        IReadOnlyList<string> revisions,
        IReadOnlyList<string> paths,
        CancellationToken ct)
    {
        var resolved = new List<GitCommitInfo>(revisions.Count);
        for (var index = 0; index < revisions.Count; index++)
        {
            var revision = revisions[index];
            // Resolve first: `git log <missing sha>` exits 128 with git's own fatal line, and a commit that was rebased away
            // or collected must come back as something the model can act on.
            var sha = await git.RevParseAsync(directory, revision + "^{commit}", ct).ConfigureAwait(false);
            var info = sha is null
                ? []
                : await git.GetCommitsAsync(directory, exclude: string.Empty, head: sha, limit: 1, ct).ConfigureAwait(false);
            if (info.Count == 0)
            {
                return ScopeBuild.Failed($"Commit '{revision}' does not exist in this repository.");
            }

            resolved.Add(info[0]);
        }

        resolved = ChronologicalOrder(resolved);

        if (resolved.Count == 1)
        {
            var commit = resolved[0];
            var parent = commit.ParentShas.Count > 0 ? commit.ParentShas[0] : null;
            var options = new GitDiffOptions
            {
                // A root commit has no parent; the empty tree is what it is reviewed against, and git resolves that object
                // even when the repository does not contain it.
                From = parent ?? GitCli.EmptyTreeSha,
                To = commit.Sha,
                Paths = paths,
            };
            var singleFiles = await git.GetChangedPathsAsync(directory, options, ct).ConfigureAwait(false);
            return new ScopeBuild(singleFiles, parent, commit.Sha, [new ReviewCommit(commit.Sha, commit.Subject)]);
        }

        // Check whether the commits form a contiguous parent chain; if interleaved unrelated commits sit in
        // between, diff each commit against its own first parent so unrelated commits never leak into the review.
        var contiguous = true;
        for (var index = 1; index < resolved.Count; index++)
        {
            if (resolved[index].ParentShas.Count == 0
                || !string.Equals(resolved[index].ParentShas[0], resolved[index - 1].Sha, StringComparison.Ordinal))
            {
                contiguous = false;
                break;
            }
        }

        var firstParent = resolved[0].ParentShas.Count > 0 ? resolved[0].ParentShas[0] : null;
        IReadOnlyList<string> files;
        if (contiguous)
        {
            var options = new GitDiffOptions
            {
                From = firstParent ?? GitCli.EmptyTreeSha,
                To = resolved[^1].Sha,
                Paths = paths,
            };
            files = await git.GetChangedPathsAsync(directory, options, ct).ConfigureAwait(false);
        }
        else
        {
            var combinedPaths = new SortedSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < resolved.Count; index++)
            {
                var commit = resolved[index];
                var partOptions = new GitDiffOptions
                {
                    From = commit.ParentShas.Count > 0 ? commit.ParentShas[0] : GitCli.EmptyTreeSha,
                    To = commit.Sha,
                    Paths = paths,
                };
                foreach (var path in await git.GetChangedPathsAsync(directory, partOptions, ct).ConfigureAwait(false))
                {
                    combinedPaths.Add(path);
                }
            }

            files = [.. combinedPaths];
        }

        var spanCommits = new List<ReviewCommit>(resolved.Count);
        for (var index = resolved.Count - 1; index >= 0; index--)
        {
            spanCommits.Add(new ReviewCommit(resolved[index].Sha, resolved[index].Subject));
        }

        return new ScopeBuild(files, firstParent, resolved[^1].Sha, spanCommits) { SingleSpan = contiguous };
    }

    /// <summary>
    /// Explicit commit range: both ends are resolved to commits and compared from their merge-base to <c>To</c>, the same
    /// rule the branch scope applies (commits the <c>From</c> ref gained since the fork never surface as phantom deletions).
    /// </summary>
    private async Task<ScopeBuild> BuildRangeAsync(
        string directory,
        ReviewScope.CommitRange range,
        IReadOnlyList<string> paths,
        CancellationToken ct)
    {
        var fromSha = await git.RevParseAsync(directory, range.From + "^{commit}", ct).ConfigureAwait(false);
        if (fromSha is null)
        {
            return ScopeBuild.Failed($"Review base '{range.From}' does not resolve in this repository; fetch first, or correct base.");
        }

        var toSha = await git.RevParseAsync(directory, range.To + "^{commit}", ct).ConfigureAwait(false);
        if (toSha is null)
        {
            return ScopeBuild.Failed($"Review to '{range.To}' does not resolve in this repository; fetch first, or correct to.");
        }

        if (string.Equals(fromSha, toSha, StringComparison.Ordinal))
        {
            return ScopeBuild.Failed(
                $"Review base and to resolve to the same commit ({ShortSha(fromSha)}); pass review.commit to review that commit against its parent.");
        }

        var mergeBase = await git.GetMergeBaseAsync(directory, fromSha, toSha, ct).ConfigureAwait(false);
        if (mergeBase is null)
        {
            return ScopeBuild.Failed("Review base and to share no common history, so there is no change set to compare.");
        }

        if (string.Equals(mergeBase, toSha, StringComparison.Ordinal))
        {
            return ScopeBuild.Failed(
                $"Review to ({ShortSha(toSha)}) is an ancestor of base ({ShortSha(fromSha)}); swap base and to.");
        }

        var options = new GitDiffOptions { From = mergeBase, To = toSha, Paths = paths };
        var files = await git.GetChangedPathsAsync(directory, options, ct).ConfigureAwait(false);
        var history = await ReadCommitsAsync(directory, mergeBase, toSha, paths, ct).ConfigureAwait(false);
        return new ScopeBuild(files, mergeBase, toSha, history);
    }

    private static string ShortSha(string sha) => sha.Length <= 7 ? sha : sha[..7];

    /// <summary>
    /// The commits a range review lists: the range's own commits, newest first, narrowed to the requested paths like the
    /// changed paths are, so a commit whose changes are all outside those paths is not part of this change set.
    /// </summary>
    private async Task<IReadOnlyList<ReviewCommit>> ReadCommitsAsync(
        string directory,
        string exclude,
        string head,
        IReadOnlyList<string> paths,
        CancellationToken ct)
    {
        var history = await git.GetLogAsync(
                directory,
                new GitLogOptions { Revision = exclude + ".." + head, Paths = paths, Limit = commitCap },
                ct)
            .ConfigureAwait(false);
        var commits = new List<ReviewCommit>(history.Count);
        foreach (var commit in history)
        {
            commits.Add(new ReviewCommit(commit.Id, commit.Subject));
        }

        return commits;
    }

    /// <summary>
    /// The paths this review is narrowed to. The model's own <c>paths</c> argument wins - it asked for a narrower review than
    /// the one this would build. Only a commitless step review (<see cref="ReviewChangeSetRequest.NarrowToSession"/>) is
    /// narrowed to the session's own written paths, so reviewing a shared worktree ignores pre-existing WIP and other
    /// sessions' work; such a session that has not changed anything yet is <see cref="Narrowing.Empty"/> - an empty path list
    /// would mean "everything". Every other scope reads the range it named.
    /// </summary>
    private async Task<Narrowing> NarrowAsync(ReviewChangeSetRequest request, CancellationToken ct)
    {
        if (request.Paths.Count > 0)
        {
            return new Narrowing(request.Paths, Empty: false);
        }

        if (!request.NarrowToSession
            || string.IsNullOrWhiteSpace(request.SessionId)
            || request.Scope is not (ReviewScope.Branch or ReviewScope.Uncommitted))
        {
            return new Narrowing([], Empty: false);
        }

        var scope = await scopes.ResolveAsync(request.SessionId, ct).ConfigureAwait(false);
        return scope.Kind == SessionCommitScopeKind.Own
            ? new Narrowing(scope.Paths ?? [], Empty: scope.Paths is not { Count: > 0 })
            : new Narrowing([], Empty: false);
    }

    /// <summary>What one review is narrowed to, and whether a session the user drives has nothing of its own to review.</summary>
    private readonly record struct Narrowing(IReadOnlyList<string> Paths, bool Empty);
}
