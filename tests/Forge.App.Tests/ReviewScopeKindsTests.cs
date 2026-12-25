using Forge.Abstractions;
using Forge.App.Git;
using Forge.Core.Tools;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The review scope kinds beyond the branch: one commit, a commit range (`base`..`to`, `to` not necessarily HEAD) and only the
/// uncommitted tree. Each resolves against a real repository, states the revisions and changed paths the package will
/// describe, and refuses the ambiguous shapes with words the caller can act on. The package text carries no diff, file
/// list or count: it states the exact range, a `git_diff` call that reproduces it (paths included when narrowed), and the
/// working-tree warning for every scope that leaves the working tree out.
/// </summary>
public sealed class ReviewScopeKindsTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-review-scopes-");
    private readonly GitCli git = new();
    private readonly ReviewChangeSetSource source;

    public ReviewScopeKindsTests()
    {
        Directory.CreateDirectory(repo);
        Run("init", "-q", "-b", "main");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        Commit("a.txt", "a1\n", "a");
        source = new ReviewChangeSetSource(git, new RootScopes());
    }

    public void Dispose() => TempDirectories.Delete(repo);

    private void Run(params string[] args)
    {
        var result = git.RunAsync(repo, args, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }

    private string Commit(string name, string content, string message, string? date = null)
    {
        File.WriteAllText(Path.Combine(repo, name), content);
        Run("add", name);
        if (date is null)
        {
            Run("commit", "-q", "-m", message);
        }
        else
        {
            Run("commit", "-q", "-m", message, "--date=" + date);
        }

        return Head();
    }

    private string Head()
    {
        var result = git.RunAsync(repo, ["rev-parse", "HEAD"], TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private async Task<ReviewChangeSet> BuildAsync(ReviewScope scope, IReadOnlyList<string>? paths = null)
    {
        var result = await source.BuildAsync(
            new ReviewChangeSetRequest { WorkingDirectory = repo, Scope = scope, Paths = paths ?? [] },
            TestContext.Current.CancellationToken);
        Assert.False(result.IsError, result.Error);
        return result.ChangeSet!;
    }

    private async Task<ReviewChangeSetResult> TryBuildAsync(ReviewScope scope) =>
        await source.BuildAsync(
            new ReviewChangeSetRequest { WorkingDirectory = repo, Scope = scope },
            TestContext.Current.CancellationToken);

    private sealed class RootScopes : ISessionCommitScopeSource
    {
        public Task<SessionCommitScope> ResolveAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(SessionCommitScope.Root(Directory.GetCurrentDirectory()));
    }

    [Fact]
    public async Task A_commit_range_reads_from_the_merge_base_to_its_end_and_ignores_the_worktree()
    {
        var first = Head();
        var second = Commit("b.txt", "b1\n", "b");
        Commit("c.txt", "c1\n", "c");

        File.WriteAllText(Path.Combine(repo, "dirty.txt"), "not in a committed range\n");

        var changeSet = await BuildAsync(new ReviewScope.CommitRange(first, "HEAD~1"));

        Assert.Equal(second, changeSet.HeadCommit);
        Assert.Equal(first, changeSet.Base);
        Assert.Equal(Head(), changeSet.WorktreeHead);
        Assert.False(changeSet.IncludesWorktree);
        Assert.Equal(["b.txt"], changeSet.Files);
        Assert.Equal([second], changeSet.Commits.Select(static commit => commit.Sha));
    }

    [Fact]
    public async Task A_commit_range_on_a_forked_base_shows_only_what_its_end_added()
    {
        var fork = Head();
        Run("switch", "-q", "-c", "feature");
        Commit("feature.txt", "feature\n", "feature work");
        Run("switch", "-q", "main");
        Commit("main.txt", "main\n", "main work");
        Run("switch", "-q", "feature");
        Commit("feature2.txt", "feature2\n", "more feature work");

        var changeSet = await BuildAsync(new ReviewScope.CommitRange("main", "HEAD"));

        Assert.Equal(fork, changeSet.Base);
        Assert.Equal(
            ["feature.txt", "feature2.txt"],
            changeSet.Files.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("main.txt", changeSet.Files);
        Assert.Equal(2, changeSet.Commits.Count);
    }

    [Fact]
    public async Task A_commit_range_refuses_same_endpoints_reversed_order_and_unknown_refs()
    {
        var first = Head();
        var second = Commit("b.txt", "b1\n", "b");

        var same = await TryBuildAsync(new ReviewScope.CommitRange(first, first));
        Assert.Equal(
            $"Review base and to resolve to the same commit ({first[..7]}); pass review.commit to review that commit against its parent.",
            same.Error);

        var reversed = await TryBuildAsync(new ReviewScope.CommitRange(second, first));
        Assert.Equal($"Review to ({first[..7]}) is an ancestor of base ({second[..7]}); swap base and to.", reversed.Error);

        var missing = await TryBuildAsync(new ReviewScope.CommitRange("no-such-ref", second));
        Assert.Equal("Review base 'no-such-ref' does not resolve in this repository; fetch first, or correct base.", missing.Error);

        var missingTo = await TryBuildAsync(new ReviewScope.CommitRange(first, "no-such-to"));
        Assert.Equal("Review to 'no-such-to' does not resolve in this repository; fetch first, or correct to.", missingTo.Error);
    }

    [Fact]
    public async Task A_single_commit_reads_its_first_parent_and_a_root_commit_the_empty_tree()
    {
        var root = Head();
        var second = Commit("b.txt", "b1\n", "b");

        var commit = await BuildAsync(new ReviewScope.Commit(second));
        Assert.Equal(second, commit.HeadCommit);
        Assert.Equal(root, commit.Base);
        Assert.False(commit.IncludesWorktree);
        Assert.Equal(["b.txt"], commit.Files);
        Assert.Equal([second], commit.Commits.Select(static value => value.Sha));

        var rootCommit = await BuildAsync(new ReviewScope.Commit(root));
        Assert.Equal(root, rootCommit.HeadCommit);
        Assert.Null(rootCommit.Base);
        Assert.Equal(["a.txt"], rootCommit.Files);
    }

    [Fact]
    public async Task The_uncommitted_scope_reads_only_the_worktree_changes()
    {
        var first = Head();
        Commit("b.txt", "b1\n", "b");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "changed\n");
        File.WriteAllText(Path.Combine(repo, "new.txt"), "untracked\n");

        var changeSet = await BuildAsync(new ReviewScope.Uncommitted());

        Assert.True(changeSet.IncludesWorktree);
        Assert.Equal(Head(), changeSet.HeadCommit);
        Assert.Empty(changeSet.Commits);
        Assert.Equal(
            ["b.txt", "new.txt"],
            changeSet.Files.Order(StringComparer.Ordinal));
        Assert.NotEqual(first, changeSet.HeadCommit);
    }

    [Fact]
    public async Task A_range_honours_the_requested_paths()
    {
        var first = Head();
        Commit("b.txt", "b1\n", "b");
        Commit("c.txt", "c1\n", "c");

        var changeSet = await BuildAsync(new ReviewScope.CommitRange(first, "HEAD"), ["c.txt"]);

        Assert.Equal(["c.txt"], changeSet.Files);
        Assert.Equal(["c.txt"], changeSet.Paths);
    }

    [Fact]
    public async Task A_range_review_is_not_narrowed_to_the_sessions_own_paths()
    {
        var first = Head();
        var second = Commit("b.txt", "b1\n", "b");
        var narrow = new ReviewChangeSetSource(git, new OwnScopes(repo, []));

        var result = await narrow.BuildAsync(
            new ReviewChangeSetRequest
            {
                WorkingDirectory = repo,
                SessionId = "s-empty",
                Scope = new ReviewScope.CommitRange(first, second),
            },
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Error);
        Assert.Equal(["b.txt"], result.ChangeSet!.Files);
    }

    [Fact]
    public async Task A_commit_set_orders_its_commits_oldest_first_however_they_are_listed()
    {
        var root = Head();
        var first = Commit("b.txt", "b1\n", "b", "2024-01-01T00:00:01Z");
        var second = Commit("c.txt", "c1\n", "c", "2024-01-01T00:00:02Z");
        var third = Commit("d.txt", "d1\n", "d", "2024-01-01T00:00:03Z");

        // A whole parent chain is one span from the oldest commit's parent to the newest, whatever order the caller lists.
        foreach (var revisions in new[] { new[] { third, second, first }, [second, third, first] })
        {
            var chain = await BuildAsync(new ReviewScope.CommitSet(revisions));

            Assert.True(chain.SingleSpan);
            Assert.Equal(third, chain.HeadCommit);
            Assert.Equal(root, chain.Base);
            Assert.Equal([third, second, first], chain.Commits.Select(static commit => commit.Sha));
            Assert.Equal(
                ["b.txt", "c.txt", "d.txt"],
                chain.Files.Order(StringComparer.Ordinal));
        }

        // An unrelated commit between two listed commits splits the read; the newest named commit is still the head.
        Commit("x.txt", "x\n", "interleaved", "2024-01-01T00:00:04Z");
        var last = Commit("e.txt", "e1\n", "e", "2024-01-01T00:00:05Z");
        var split = await BuildAsync(new ReviewScope.CommitSet([last, first]));

        Assert.False(split.SingleSpan);
        Assert.Equal(last, split.HeadCommit);
        Assert.Equal(root, split.Base);
        Assert.Equal([last, first], split.Commits.Select(static commit => commit.Sha));
        Assert.Equal(["b.txt", "e.txt"], split.Files.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("x.txt", split.Files);
    }

    // A commit scope whose head is also the current HEAD still needs the warning: read and grep read the working tree,
    // which may hold uncommitted edits the review does not cover.
    [Fact]
    public void Scopes_without_the_working_tree_carry_the_read_grep_warning_even_when_head_is_current()
    {
        const string baseSha = "aaaaaaa0000000000000000000000000000000000";
        const string headSha = "bbbbbbb0000000000000000000000000000000000";

        var commit = Render(CommitSet(new ReviewScope.Commit(headSha), baseSha, headSha, headSha));

        Assert.Contains("commit bbbbbbb against its first parent aaaaaaa, no working tree", commit, StringComparison.Ordinal);
        Assert.Contains("note: the working tree is not part of this review - `read` and `grep` see the current working tree", commit, StringComparison.Ordinal);
        Assert.DoesNotContain("not at the current HEAD", commit, StringComparison.Ordinal);
        Assert.Contains($"git_diff {{\"commit\": \"{headSha}\"}}", commit, StringComparison.Ordinal);
    }

    private sealed class OwnScopes(string worktree, IReadOnlyList<string> paths) : ISessionCommitScopeSource
    {
        public Task<SessionCommitScope> ResolveAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(SessionCommitScope.Own(worktree, paths));
    }

    private static string Render(ReviewChangeSet changeSet, ReviewBrief? brief = null) =>
        ReviewPackageText.Render(brief ?? new ReviewBrief("check the change set"), changeSet);

    private static ReviewChangeSet CommitSet(ReviewScope scope, string? baseSha, string headSha, string? worktreeHead) => new()
    {
        WorkingDirectory = "C:/work/repo",
        Branch = "main",
        HeadCommit = headSha,
        Base = baseSha,
        Scope = scope,
        WorktreeHead = worktreeHead,
        IncludesWorktree = scope is ReviewScope.Branch or ReviewScope.Uncommitted,
        Files = ["src/App.cs"],
        Commits = [new ReviewCommit(headSha, "change")],
    };

    [Fact]
    public void The_package_states_each_scope_and_gives_the_reproducing_git_diff_arguments()
    {
        const string baseSha = "aaaaaaa0000000000000000000000000000000000";
        const string headSha = "bbbbbbb0000000000000000000000000000000000";
        const string worktreeHead = "ccccccc0000000000000000000000000000000000";

        var commit = Render(CommitSet(new ReviewScope.Commit(headSha), baseSha, headSha, worktreeHead));
        Assert.Contains("commit bbbbbbb against its first parent aaaaaaa, no working tree", commit, StringComparison.Ordinal);
        Assert.Contains($"git_diff {{\"commit\": \"{headSha}\"}}", commit, StringComparison.Ordinal);
        Assert.Contains("the reviewed range ends at bbbbbbb, not at the current HEAD (ccccccc)", commit, StringComparison.Ordinal);
        Assert.DoesNotContain("plus the working tree", commit, StringComparison.Ordinal);

        var range = Render(CommitSet(new ReviewScope.CommitRange("v1", "v2"), baseSha, headSha, headSha));
        Assert.Contains("base aaaaaaa .. head bbbbbbb, no working tree", range, StringComparison.Ordinal);
        Assert.Contains($"git_diff {{\"base\": \"{baseSha}\", \"to\": \"{headSha}\"}}", range, StringComparison.Ordinal);
        Assert.DoesNotContain("not at the current HEAD", range, StringComparison.Ordinal);
        Assert.DoesNotContain("plus the working tree", range, StringComparison.Ordinal);
        Assert.Contains("note: the working tree is not part of this review", range, StringComparison.Ordinal);

        var uncommitted = Render(CommitSet(new ReviewScope.Uncommitted(), headSha, headSha, headSha));
        Assert.Contains("head bbbbbbb, plus the working tree (uncommitted and untracked files)", uncommitted, StringComparison.Ordinal);
        Assert.Contains("git_diff {\"uncommitted\": true}", uncommitted, StringComparison.Ordinal);
        Assert.DoesNotContain("note: the working tree is not part of this review", uncommitted, StringComparison.Ordinal);

        var branch = Render(CommitSet(new ReviewScope.Branch("main"), baseSha, headSha, headSha));
        Assert.Contains("base aaaaaaa .. head bbbbbbb, plus the working tree (uncommitted and untracked files)", branch, StringComparison.Ordinal);
        Assert.Contains($"git_diff {{\"base\": \"{baseSha}\"}}", branch, StringComparison.Ordinal);
        Assert.Contains("that base reproduces exactly this change set", branch, StringComparison.Ordinal);
        Assert.DoesNotContain("note: the working tree is not part of this review", branch, StringComparison.Ordinal);
    }

    [Fact]
    public void The_package_never_lists_diff_files_or_counts_and_names_the_narrowed_paths_in_the_git_diff_call()
    {
        const string baseSha = "aaaaaaa0000000000000000000000000000000000";
        const string headSha = "bbbbbbb0000000000000000000000000000000000";
        var changeSet = CommitSet(new ReviewScope.Commit(headSha), baseSha, headSha, headSha) with
        {
            Paths = ["src/A.cs", "src/B.cs"],
        };

        var rendered = Render(changeSet);

        Assert.Contains("This is a review request. The change set is described below, not included: read it with your tools.", rendered, StringComparison.Ordinal);
        Assert.Contains("narrowed to: src/A.cs, src/B.cs (only these paths were reviewed; changes outside them are not part of this review)", rendered, StringComparison.Ordinal);
        Assert.Contains($"git_diff {{\"commit\": \"{headSha}\", \"paths\": [\"src/A.cs\", \"src/B.cs\"]}}", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("adding paths to narrow it", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("\nDiff:\n", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("\nFiles:", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("src/App.cs", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("file(s)", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("changed,", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void The_package_lists_the_steps_a_scope_covers_and_reads_a_split_commit_set_per_commit()
    {
        var covered = new ReviewBrief(
            "review steps",
            CoveredSteps:
            [
                new ReviewCoveredStep("step-1", "Wire parser", "aaaaaaa, bbbbbbb", "Parser wired", "dotnet test passed"),
                new ReviewCoveredStep("step-2", "Add tests", null, null, null),
            ]);
        var changeSet = CommitSet(new ReviewScope.CommitSet(["aaaaaaa", "bbbbbbb"]), "ddddddd0000000000000000000000000000000000", "bbbbbbb0000000000000000000000000000000000", "bbbbbbb0000000000000000000000000000000000") with
        {
            SingleSpan = false,
            Commits =
            [
                new ReviewCommit("bbbbbbb0000000000000000000000000000000000", "second"),
                new ReviewCommit("aaaaaaa0000000000000000000000000000000000", "first"),
            ],
        };

        var rendered = Render(changeSet, covered);

        Assert.Contains("Steps covered by this scope:", rendered, StringComparison.Ordinal);
        Assert.Contains("- step-1: Wire parser (commits aaaaaaa, bbbbbbb)", rendered, StringComparison.Ordinal);
        Assert.Contains("  summary: Parser wired", rendered, StringComparison.Ordinal);
        Assert.Contains("  verification: dotnet test passed", rendered, StringComparison.Ordinal);
        Assert.Contains("- step-2: Add tests", rendered, StringComparison.Ordinal);
        Assert.Contains(
            "commits bbbbbbb0000000000000000000000000000000000, aaaaaaa0000000000000000000000000000000000 (each against its own first parent), no working tree",
            rendered,
            StringComparison.Ordinal);
        Assert.Contains("git_diff {\"commit\": \"<sha>\"} for each commit listed above - these commits are not one span, so one range cannot reproduce them", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void The_package_words_root_commit_sets_and_uncommitted_scopes()
    {
        const string baseSha = "aaaaaaa0000000000000000000000000000000000";
        const string headSha = "bbbbbbb0000000000000000000000000000000000";

        // Uncommitted: Base names HEAD for the diff's start, but the package must not print "base X .. X".
        var uncommitted = Render(CommitSet(new ReviewScope.Uncommitted(), headSha, headSha, headSha));
        Assert.Contains("head bbbbbbb, plus the working tree", uncommitted, StringComparison.Ordinal);
        Assert.DoesNotContain("base bbbbbbb ..", uncommitted, StringComparison.Ordinal);

        // A CommitSet rooted at the repository's first commit reports the empty tree, not "after unknown".
        var root = CommitSet(new ReviewScope.CommitSet([headSha]), null, headSha, headSha);
        var rootRendered = Render(root);
        Assert.Contains("commit bbbbbbb against the empty tree (a root commit), no working tree", rootRendered, StringComparison.Ordinal);
        Assert.Contains($"git_diff {{\"commit\": \"{headSha}\"}}", rootRendered, StringComparison.Ordinal);
        Assert.DoesNotContain("after unknown", rootRendered, StringComparison.Ordinal);

        // A root chain is one span but has no base revision git_diff can take: name each commit, not "not one span".
        var chain = CommitSet(new ReviewScope.CommitSet([baseSha, headSha]), null, headSha, headSha) with
        {
            Commits = [new ReviewCommit(headSha, "second"), new ReviewCommit(baseSha, "root")],
        };
        var chainRendered = Render(chain);
        Assert.Contains(
            "commits bbbbbbb0000000000000000000000000000000000, aaaaaaa0000000000000000000000000000000000 (each against its own first parent), no working tree",
            chainRendered,
            StringComparison.Ordinal);
        Assert.Contains(
            "git_diff {\"commit\": \"<sha>\"} for each commit listed above - the chain starts at a root commit, so no base revision can reproduce it",
            chainRendered,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_larger_than_the_diff_capture_limit_still_resolves_its_paths()
    {
        Commit("big.txt", string.Concat(Enumerable.Range(0, 40).Select(static i => $"line {i}\n")), "big");
        var capped = new GitCli { MaxCapturedCharacters = 200 };
        var cappedSource = new ReviewChangeSetSource(capped, new RootScopes());

        var result = await cappedSource.BuildAsync(
            new ReviewChangeSetRequest { WorkingDirectory = repo, Scope = new ReviewScope.Commit(Head()) },
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Error);
        Assert.Equal(["big.txt"], result.ChangeSet!.Files);
    }

    [Fact]
    public async Task A_change_list_over_the_capture_limit_fails_without_a_full_fallback()
    {
        File.WriteAllText(Path.Combine(repo, new string('a', 100) + ".txt"), "one\n");
        File.WriteAllText(Path.Combine(repo, new string('b', 100) + ".txt"), "two\n");
        Run("add", "-A");
        Run("commit", "-q", "-m", "long names");
        var capped = new GitCli { MaxCapturedCharacters = 200 };
        var cappedSource = new ReviewChangeSetSource(capped, new RootScopes());

        var result = await cappedSource.BuildAsync(
            new ReviewChangeSetRequest { WorkingDirectory = repo, Scope = new ReviewScope.Commit(Head()) },
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal("The change list is larger than git's capture limit; narrow it with paths.", result.Error);
        Assert.False(result.CanFallbackToFull);
    }

    [Fact]
    public async Task An_unborn_repository_reads_a_staged_file_in_the_uncommitted_scope()
    {
        var unborn = TempDirectories.Create("forge-review-unborn-");
        try
        {
            var init = await git.RunAsync(unborn, ["init", "-q", "-b", "main"], TestContext.Current.CancellationToken);
            Assert.True(init.Success, init.StandardError);
            File.WriteAllText(Path.Combine(unborn, "a.txt"), "x\n");
            var add = await git.RunAsync(unborn, ["add", "a.txt"], TestContext.Current.CancellationToken);
            Assert.True(add.Success, add.StandardError);

            var result = await source.BuildAsync(
                new ReviewChangeSetRequest { WorkingDirectory = unborn, Scope = new ReviewScope.Uncommitted() },
                TestContext.Current.CancellationToken);

            Assert.False(result.IsError, result.Error);
            Assert.Equal(["a.txt"], result.ChangeSet!.Files);
        }
        finally
        {
            TempDirectories.Delete(unborn);
        }
    }
}
