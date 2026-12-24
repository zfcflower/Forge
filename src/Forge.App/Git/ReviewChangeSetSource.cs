using Forge.Abstractions;
using Forge.Core.Tools;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>
/// Builds the git side of a review request: what changed in the requested <see cref="ReviewScope"/>, in which commits, as
/// the raw unified diff. A commitless step review narrows to that session's own paths - the same ones its commit would
/// take - so the gate's fingerprint and the diff the reviewer reads describe one change set instead of the worktree's whole
/// unrelated state; every other request reads exactly the range it named.
/// </summary>
internal sealed class ReviewChangeSetSource(GitCli git, ISessionCommitScopeSource scopes)
    : IReviewChangeSetSource
{
    /// <summary>
    /// Commits listed for a range review, newest first; one more than the cap is fetched so a truncated list is known to be
    /// truncated instead of being presented as the branch's commit count.
    /// </summary>
    internal const int DefaultCommitListLimit = 1_000;

    /// <summary>
    /// Bytes of each untracked file read to build its file entry. The package only lists untracked files (path, status,
    /// binary or not); the reviewer opens them itself. 8000 bytes is git's own binary heuristic window, so the binary flag
    /// is what git would say, without reading up to a megabyte of every untracked file only to throw the text away.
    /// </summary>
    internal const int UntrackedProbeBytes = 8_000;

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
                        DiffText = string.Empty,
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

            var changed = new List<ReviewChangedFile>(built.Snapshot.Files.Count);
            foreach (var file in built.Snapshot.Files)
            {
                changed.Add(new ReviewChangedFile(file.Path, StatusWord(file.Status), file.IsBinary));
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
                    IncludesWorktree = request.Scope is ReviewScope.Branch or ReviewScope.Uncommitted,
                    SingleSpan = built.SingleSpan,
                    Paths = paths,
                    Files = changed,
                    Commits = built.Commits,
                    CommitsTruncated = built.CommitsTruncated,
                    DiffText = built.Snapshot.Text,
                    // This source returns git's text whole or fails above; it never cuts the diff itself.
                    DiffTruncated = false,
                });
        }
        catch (GitOutputTruncatedException)
        {
            return ReviewChangeSetResult.Failed(
                "The diff is larger than git's capture limit; narrow it with paths or read git_diff statOnly first.",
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
        GitDiffSnapshot Snapshot,
        string? Base,
        string? Head,
        IReadOnlyList<ReviewCommit> Commits,
        bool CommitsTruncated)
    {
        public string? Error { get; init; }

        public bool SingleSpan { get; init; } = true;

        public static ScopeBuild Failed(string error) =>
            new(new GitDiffSnapshot(string.Empty, []), null, null, [], false) { Error = error };
    }

    /// <summary>Resolves the requested scope to a diff, a start commit and a list of commits.</summary>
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
                    // No HEAD yet (an unborn branch) means the whole index and worktree is the change set.
                    From = worktreeHead,
                    Paths = paths,
                    IncludeUntracked = true,
                    MaxUntrackedBytes = UntrackedProbeBytes,
                };
                var snapshot = await git.GetDiffSnapshotAsync(directory, options, ct).ConfigureAwait(false);
                return new ScopeBuild(snapshot, worktreeHead, worktreeHead, [], false);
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
            // without a second diff of committed-then-uncommitted.
            From = baseRevision,
            Paths = paths,
            // git has no diff text for a file it does not track; the file list adds synthetic add-diffs for them.
            IncludeUntracked = true,
            MaxUntrackedBytes = UntrackedProbeBytes,
        };
        var snapshot = await git.GetDiffSnapshotAsync(directory, options, ct).ConfigureAwait(false);

        var history = worktreeHead is null || baseRevision is null
            ? []
            : await ReadCommitsAsync(directory, baseRevision, worktreeHead, paths, ct).ConfigureAwait(false);
        var truncated = history.Count > commitCap;
        return new ScopeBuild(snapshot, baseRevision, worktreeHead, truncated ? [.. history.Take(commitCap)] : history, truncated);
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
            var snapshot = await git.GetDiffSnapshotAsync(directory, options, ct).ConfigureAwait(false);
            return new ScopeBuild(snapshot, parent, commit.Sha, [new ReviewCommit(commit.Sha, commit.Subject)], false);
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
        GitDiffSnapshot span;
        if (contiguous)
        {
            var options = new GitDiffOptions
            {
                From = firstParent ?? GitCli.EmptyTreeSha,
                To = resolved[^1].Sha,
                Paths = paths,
            };
            span = await git.GetDiffSnapshotAsync(directory, options, ct).ConfigureAwait(false);
        }
        else
        {
            var combinedFilesByPath = new Dictionary<string, FileDiff>(StringComparer.Ordinal);
            var textParts = new List<string>(resolved.Count);
            for (var index = 0; index < resolved.Count; index++)
            {
                var commit = resolved[index];
                var partOptions = new GitDiffOptions
                {
                    From = commit.ParentShas.Count > 0 ? commit.ParentShas[0] : GitCli.EmptyTreeSha,
                    To = commit.Sha,
                    Paths = paths,
                };
                var part = await git.GetDiffSnapshotAsync(directory, partOptions, ct).ConfigureAwait(false);
                foreach (var file in part.Files)
                {
                    combinedFilesByPath[file.Path] = file;
                }

                if (!string.IsNullOrEmpty(part.Text))
                {
                    textParts.Add(part.Text.TrimEnd('\n'));
                }
            }

            var combinedFiles = combinedFilesByPath.Values.ToList();
            combinedFiles.Sort(static (left, right) => string.CompareOrdinal(left.Path, right.Path));
            span = new GitDiffSnapshot(string.Join("\n", textParts), combinedFiles);
        }

        var spanCommits = new List<ReviewCommit>(resolved.Count);
        for (var index = resolved.Count - 1; index >= 0; index--)
        {
            spanCommits.Add(new ReviewCommit(resolved[index].Sha, resolved[index].Subject));
        }

        return new ScopeBuild(span, firstParent, resolved[^1].Sha, spanCommits, false) { SingleSpan = contiguous };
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
        var snapshot = await git.GetDiffSnapshotAsync(directory, options, ct).ConfigureAwait(false);
        var history = await ReadCommitsAsync(directory, mergeBase, toSha, paths, ct).ConfigureAwait(false);
        var truncated = history.Count > commitCap;
        return new ScopeBuild(snapshot, mergeBase, toSha, truncated ? [.. history.Take(commitCap)] : history, truncated);
    }

    private static string ShortSha(string sha) => sha.Length <= 7 ? sha : sha[..7];

    /// <summary>
    /// The commits the package lists: the range's own commits, newest first, narrowed to the requested paths like the file
    /// list and the diff are. A commit whose changes are all outside those paths is not part of this change set, and listing
    /// it would make the reviewer read a change it was not given. One commit beyond the cap is fetched so the caller can say
    /// the list is a prefix instead of presenting the cap as a total.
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
                new GitLogOptions { Revision = exclude + ".." + head, Paths = paths, Limit = commitCap + 1 },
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

    /// <summary>The lower-case status word a review package lists a file under.</summary>
    private static string StatusWord(FileDiffStatus status) => status switch
    {
        FileDiffStatus.Added => "added",
        FileDiffStatus.Deleted => "deleted",
        FileDiffStatus.Renamed => "renamed",
        FileDiffStatus.Copied => "copied",
        _ => "modified",
    };
}
