using Forge.Abstractions;
using Forge.Core.Tools;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>
/// Builds the git side of a review request: what changed, in which commits, as the raw unified diff. A request from a main
/// session is narrowed to that session's own paths - the same ones its commit would take - so the gate's fingerprint and the
/// diff the reviewer reads describe one change set instead of the worktree's whole unrelated state.
/// </summary>
internal sealed class ReviewChangeSetSource(GitCli git, ISessionCommitScopeSource scopes)
    : IReviewChangeSetSource
{
    /// <summary>
    /// Commits listed for a branch review, newest first; one more than the cap is fetched so a truncated list is known to be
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
    /// Reads one change set: one commit against its first parent, or the branch plus the uncommitted tree against a base
    /// (the repository's default branch unless one is given), narrowed to the requested paths. Runs once per review on a
    /// background thread, so it keeps one pass and no state.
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
            // shared worktree. The step gate treats the same state as clean, so the two agree.
            if (narrowing.Empty)
            {
                return ReviewChangeSetResult.Ok(
                    new ReviewChangeSet
                    {
                        WorkingDirectory = directory,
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
            var head = status.HeadCommit;

            // The revision the diff runs from: the reviewed commit's parent, or the merge-base the branch is compared against.
            string? baseRevision;
            IReadOnlyList<ReviewCommit> commits;
            bool commitsTruncated;
            var singleCommit = !string.IsNullOrWhiteSpace(request.Commit)
                || (request.Commits.Count == 1 && !string.IsNullOrWhiteSpace(request.Commits[0]));
            var multiCommit = !singleCommit && request.Commits.Count > 1;
            var treeDelta = !singleCommit
                && !multiCommit
                && !string.IsNullOrWhiteSpace(request.FromTree)
                && !string.IsNullOrWhiteSpace(request.ToTree);
            GitDiffSnapshot snapshot;

            if (treeDelta)
            {
                if (!TrySplitTreeFingerprint(request.FromTree!, out var fromPresentArg, out var fromDeletedArg)
                    || !TrySplitTreeFingerprint(request.ToTree!, out var toPresentArg, out var toDeletedArg))
                {
                    return ReviewChangeSetResult.Failed(
                        "Tree reference is malformed or starts with '-': a leading '-' would be read as a git option.");
                }

                var fromPresentSha = await git.RevParseAsync(directory, fromPresentArg + "^{tree}", ct).ConfigureAwait(false);
                if (fromPresentSha is null)
                {
                    return ReviewChangeSetResult.Failed($"Tree '{fromPresentArg}' does not exist in this repository.");
                }

                var toPresentSha = await git.RevParseAsync(directory, toPresentArg + "^{tree}", ct).ConfigureAwait(false);
                if (toPresentSha is null)
                {
                    return ReviewChangeSetResult.Failed($"Tree '{toPresentArg}' does not exist in this repository.");
                }

                string? fromDeletedSha = null;
                if (fromDeletedArg is not null)
                {
                    fromDeletedSha = await git.RevParseAsync(directory, fromDeletedArg + "^{tree}", ct).ConfigureAwait(false);
                    if (fromDeletedSha is null)
                    {
                        return ReviewChangeSetResult.Failed($"Tree '{fromDeletedArg}' does not exist in this repository.");
                    }
                }

                string? toDeletedSha = null;
                if (toDeletedArg is not null)
                {
                    toDeletedSha = await git.RevParseAsync(directory, toDeletedArg + "^{tree}", ct).ConfigureAwait(false);
                    if (toDeletedSha is null)
                    {
                        return ReviewChangeSetResult.Failed($"Tree '{toDeletedArg}' does not exist in this repository.");
                    }
                }

                var explicitPaths = request.Paths.Count > 0 ? request.Paths : null;
                snapshot = await git.GetTreeDiffSnapshotAsync(directory, fromPresentSha, toPresentSha, explicitPaths, ct).ConfigureAwait(false);
                snapshot = await RefineTreeDeltaAgainstHeadAsync(
                        directory,
                        head,
                        fromPresentSha,
                        toPresentSha,
                        fromDeletedSha,
                        toDeletedSha,
                        explicitPaths,
                        snapshot,
                        ct)
                    .ConfigureAwait(false);
                baseRevision = fromPresentSha;
                commits = [];
                commitsTruncated = false;
            }
            else if (singleCommit)
            {
                var targetCommit = !string.IsNullOrWhiteSpace(request.Commit) ? request.Commit! : request.Commits[0];
                // Resolve first: `git log <missing sha>` exits 128 with git's own fatal line, and a step whose commit was
                // rebased away or collected must come back as something the model can act on.
                var commitSha = await git.RevParseAsync(directory, targetCommit + "^{commit}", ct).ConfigureAwait(false);
                var matches = commitSha is null
                    ? []
                    : await git.GetCommitsAsync(directory, exclude: string.Empty, head: commitSha, limit: 1, ct).ConfigureAwait(false);
                if (matches.Count == 0)
                {
                    return ReviewChangeSetResult.Failed($"Commit '{targetCommit}' does not exist in this repository.");
                }

                var commit = matches[0];
                baseRevision = commit.ParentShas.Count > 0 ? commit.ParentShas[0] : null;
                var options = new GitDiffOptions
                {
                    // A root commit has no parent; the empty tree is what it is reviewed against, and git resolves that object
                    // even when the repository does not contain it.
                    From = baseRevision ?? GitCli.EmptyTreeSha,
                    To = commit.Sha,
                    Paths = paths,
                };
                snapshot = await git.GetDiffSnapshotAsync(directory, options, ct).ConfigureAwait(false);
                commits = [new ReviewCommit(commit.Sha, commit.Subject)];
                head = commit.Sha;
                commitsTruncated = false;
            }
            else if (multiCommit)
            {
                // Resolve every commit in chronological order; fail explicitly if any commit is missing.
                var resolved = new List<GitCommitInfo>(request.Commits.Count);
                for (var index = 0; index < request.Commits.Count; index++)
                {
                    var arg = request.Commits[index];
                    var sha = await git.RevParseAsync(directory, arg + "^{commit}", ct).ConfigureAwait(false);
                    var info = sha is null
                        ? []
                        : await git.GetCommitsAsync(directory, exclude: string.Empty, head: sha, limit: 1, ct).ConfigureAwait(false);
                    if (info.Count == 0)
                    {
                        return ReviewChangeSetResult.Failed($"Commit '{arg}' does not exist in this repository.");
                    }

                    resolved.Add(info[0]);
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

                baseRevision = resolved[0].ParentShas.Count > 0 ? resolved[0].ParentShas[0] : null;
                if (contiguous)
                {
                    var options = new GitDiffOptions
                    {
                        From = baseRevision ?? GitCli.EmptyTreeSha,
                        To = resolved[^1].Sha,
                        Paths = paths,
                    };
                    snapshot = await git.GetDiffSnapshotAsync(directory, options, ct).ConfigureAwait(false);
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
                    snapshot = new GitDiffSnapshot(string.Join("\n", textParts), combinedFiles);
                }

                var spanCommits = new List<ReviewCommit>(resolved.Count);
                for (var index = resolved.Count - 1; index >= 0; index--)
                {
                    spanCommits.Add(new ReviewCommit(resolved[index].Sha, resolved[index].Subject));
                }

                commits = spanCommits;
                head = resolved[^1].Sha;
                commitsTruncated = false;
            }
            else
            {
                var baseName = string.IsNullOrWhiteSpace(request.Base)
                    ? await git.GetDefaultBranchAsync(directory, ct).ConfigureAwait(false)
                    : request.Base.Trim();

                // Threaded into `git diff` after --end-of-options, but git would still read a leading '-' as an option of its own.
                if (baseName is { Length: > 0 } && baseName[0] == '-')
                {
                    return ReviewChangeSetResult.Failed(
                        $"Base '{baseName}' cannot be used: a leading '-' would be read as a git option rather than a revision.");
                }

                var baseSha = baseName is null
                    ? null
                    : await git.RevParseAsync(directory, baseName, ct).ConfigureAwait(false);
                if (baseName is not null && baseSha is null)
                {
                    return ReviewChangeSetResult.Failed(
                        $"Base '{baseName}' does not resolve in this repository; fetch first, or pass base explicitly.");
                }

                // Compare from the merge-base, not from the base itself: `git diff <base>` is two-dot and would show every
                // commit the base gained since the fork as a deletion in this change set, while the rest of the app (git_diff,
                // the pull request body) reads `base...HEAD`. The merge-base is also a sha, so the package can
                // shorten it - a ref name shortened to seven characters reads as `origin/`.
                if (baseSha is not null && head is not null)
                {
                    baseSha = await git.GetMergeBaseAsync(directory, baseSha, head, ct).ConfigureAwait(false);
                    if (baseSha is null)
                    {
                        return ReviewChangeSetResult.Failed(
                            $"Base '{baseName}' shares no history with HEAD, so there is no change set to compare.");
                    }
                }

                // No base at all means nothing committed is in the change set, so it is the uncommitted tree against HEAD
                // (ReviewChangeSet.Base names that case); only an unborn repository has neither.
                baseRevision = baseSha ?? head;
                var options = new GitDiffOptions
                {
                    // From the merge-base to the working tree in one read: that is the branch's commits plus everything
                    // uncommitted, without a second diff of committed-then-uncommitted.
                    From = baseRevision,
                    Paths = paths,
                    // git has no diff text for a file it does not track; the file list adds synthetic add-diffs for them.
                    IncludeUntracked = true,
                    MaxUntrackedBytes = UntrackedProbeBytes,
                };
                snapshot = await git.GetDiffSnapshotAsync(directory, options, ct).ConfigureAwait(false);

                var history = head is null || baseRevision is null
                    ? []
                    : await ReadCommitsAsync(directory, baseRevision, head, paths, ct).ConfigureAwait(false);
                commitsTruncated = history.Count > commitCap;
                commits = commitsTruncated ? [.. history.Take(commitCap)] : history;
            }

            var changed = new List<ReviewChangedFile>(snapshot.Files.Count);
            foreach (var file in snapshot.Files)
            {
                changed.Add(new ReviewChangedFile(file.Path, StatusWord(file.Status), file.IsBinary));
            }

            return ReviewChangeSetResult.Ok(
                new ReviewChangeSet
                {
                    WorkingDirectory = directory,
                    Branch = status.Branch,
                    HeadCommit = head,
                    Base = baseRevision,
                    SingleCommit = singleCommit,
                    TreeDelta = treeDelta,
                    Paths = paths,
                    Files = changed,
                    Commits = commits,
                    CommitsTruncated = commitsTruncated,
                    DiffText = snapshot.Text,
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
    /// the one this would build. Root sessions and user-driven child sessions otherwise get their own paths, so reviewing a
    /// shared worktree ignores pre-existing WIP and other sessions' work. Such a session that has not changed anything yet is
    /// <see cref="Narrowing.Empty"/> - an empty path list would mean "everything".
    /// </summary>
    private async Task<Narrowing> NarrowAsync(ReviewChangeSetRequest request, CancellationToken ct)
    {
        if (request.Paths.Count > 0)
        {
            return new Narrowing(request.Paths, Empty: false);
        }

        if (!string.IsNullOrWhiteSpace(request.Commit))
        {
            return new Narrowing([], Empty: false);
        }

        if (string.IsNullOrWhiteSpace(request.SessionId))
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

    private static bool TrySplitTreeFingerprint(string raw, out string presentTree, out string? deletedTree)
    {
        presentTree = string.Empty;
        deletedTree = null;
        var trimmed = raw.Trim();
        var plus = trimmed.IndexOf('+');
        if (plus < 0)
        {
            if (trimmed.Length == 0 || trimmed[0] == '-')
            {
                return false;
            }

            presentTree = trimmed;
            return true;
        }

        var first = trimmed[..plus];
        var second = trimmed[(plus + 1)..];
        if (first.Length == 0 || first[0] == '-' || second.Length == 0 || second[0] == '-' || second.Contains('+', StringComparison.Ordinal))
        {
            return false;
        }

        presentTree = first;
        deletedTree = second;
        return true;
    }

    /// <summary>
    /// Symmetrically refines a tree-to-tree delta against <paramref name="head"/>:
    /// <list type="bullet">
    /// <item>Tracks newly touched files that already existed in <paramref name="head"/> as modifications against <paramref name="head"/> instead of full-file additions.</item>
    /// <item>Surfaces tracked files newly deleted in round 2 (present in <paramref name="toDeletedTree"/> and <paramref name="head"/>, absent from <paramref name="fromPresentTree"/> and <paramref name="fromDeletedTree"/>) as deletions or renames against <paramref name="head"/>.</item>
    /// </list>
    /// </summary>
    private async Task<GitDiffSnapshot> RefineTreeDeltaAgainstHeadAsync(
        string directory,
        string? head,
        string fromPresentTree,
        string toPresentTree,
        string? fromDeletedTree,
        string? toDeletedTree,
        IReadOnlyList<string>? explicitPaths,
        GitDiffSnapshot snapshot,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(head))
        {
            return snapshot;
        }

        var fromDeletedSet = fromDeletedTree is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(await git.ListTreePathsAsync(directory, fromDeletedTree, explicitPaths, ct).ConfigureAwait(false), StringComparer.Ordinal);

        var newlyDeletedInHead = new List<string>();
        if (toDeletedTree is not null && !string.Equals(fromDeletedTree, toDeletedTree, StringComparison.Ordinal))
        {
            var toDeleted = await git.ListTreePathsAsync(directory, toDeletedTree, explicitPaths, ct).ConfigureAwait(false);
            var candidateDeleted = new List<string>(toDeleted.Count);
            foreach (var path in toDeleted)
            {
                if (!fromDeletedSet.Contains(path))
                {
                    candidateDeleted.Add(path);
                }
            }

            if (candidateDeleted.Count > 0)
            {
                var inFromPresent = await git.ListTreePathsAsync(directory, fromPresentTree, candidateDeleted, ct).ConfigureAwait(false);
                var fromPresentLookup = new HashSet<string>(inFromPresent, StringComparer.Ordinal);
                var notInFromPresent = new List<string>(candidateDeleted.Count);
                foreach (var path in candidateDeleted)
                {
                    if (!fromPresentLookup.Contains(path))
                    {
                        notInFromPresent.Add(path);
                    }
                }

                if (notInFromPresent.Count > 0)
                {
                    newlyDeletedInHead.AddRange(await git.ListTreePathsAsync(directory, head, notInFromPresent, ct).ConfigureAwait(false));
                }
            }
        }

        var candidateNewPaths = new List<string>();
        var genuinelyAddedPaths = new List<string>();
        foreach (var file in snapshot.Files)
        {
            if (file.Status is FileDiffStatus.Added or FileDiffStatus.Renamed && !fromDeletedSet.Contains(file.Path))
            {
                candidateNewPaths.Add(file.Path);
            }
        }

        var trackedNewSet = new HashSet<string>(StringComparer.Ordinal);
        if (candidateNewPaths.Count > 0)
        {
            var inHead = await git.ListTreePathsAsync(directory, head, candidateNewPaths, ct).ConfigureAwait(false);
            if (inHead.Count > 0)
            {
                var alsoInFrom = await git.ListTreePathsAsync(directory, fromPresentTree, inHead, ct).ConfigureAwait(false);
                var fromSet = new HashSet<string>(alsoInFrom, StringComparer.Ordinal);
                foreach (var path in inHead)
                {
                    if (!fromSet.Contains(path))
                    {
                        trackedNewSet.Add(path);
                    }
                }
            }
        }

        if (newlyDeletedInHead.Count > 0)
        {
            foreach (var file in snapshot.Files)
            {
                if (file.Status == FileDiffStatus.Added
                    && !fromDeletedSet.Contains(file.Path)
                    && !trackedNewSet.Contains(file.Path))
                {
                    genuinelyAddedPaths.Add(file.Path);
                }
            }
        }

        if (trackedNewSet.Count == 0 && newlyDeletedInHead.Count == 0)
        {
            return snapshot;
        }

        var headDiffSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in trackedNewSet)
        {
            headDiffSet.Add(path);
        }

        foreach (var path in newlyDeletedInHead)
        {
            headDiffSet.Add(path);
        }

        foreach (var path in genuinelyAddedPaths)
        {
            headDiffSet.Add(path);
        }

        var otherSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in snapshot.Files)
        {
            if (file.Status == FileDiffStatus.Renamed)
            {
                if (headDiffSet.Contains(file.Path))
                {
                    if (!string.IsNullOrEmpty(file.OldPath) && !headDiffSet.Contains(file.OldPath))
                    {
                        otherSet.Add(file.OldPath);
                    }
                }
                else
                {
                    otherSet.Add(file.Path);
                    if (!string.IsNullOrEmpty(file.OldPath))
                    {
                        otherSet.Add(file.OldPath);
                    }
                }
            }
            else if (!headDiffSet.Contains(file.Path))
            {
                otherSet.Add(file.Path);
            }
        }

        var headDiffPaths = headDiffSet.ToList();
        headDiffPaths.Sort(StringComparer.Ordinal);
        var otherPaths = otherSet.ToList();
        otherPaths.Sort(StringComparer.Ordinal);

        var headDelta = await git.GetTreeDiffSnapshotAsync(directory, head, toPresentTree, headDiffPaths, ct).ConfigureAwait(false);
        var restDelta = otherPaths.Count > 0
            ? await git.GetTreeDiffSnapshotAsync(directory, fromPresentTree, toPresentTree, otherPaths, ct).ConfigureAwait(false)
            : new GitDiffSnapshot(string.Empty, []);

        var combinedFiles = new List<FileDiff>(restDelta.Files.Count + headDelta.Files.Count);
        combinedFiles.AddRange(restDelta.Files);
        combinedFiles.AddRange(headDelta.Files);
        combinedFiles.Sort(static (left, right) => string.CompareOrdinal(left.Path, right.Path));

        var combinedText = string.IsNullOrEmpty(restDelta.Text)
            ? headDelta.Text
            : string.IsNullOrEmpty(headDelta.Text)
                ? restDelta.Text
                : restDelta.Text.TrimEnd('\n') + "\n" + headDelta.Text;
        return new GitDiffSnapshot(combinedText, combinedFiles);
    }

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
