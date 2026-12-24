using Forge.Abstractions;
using Forge.App.Git;
using Forge.Core.Tools;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The review scope kinds beyond the branch: one commit, a commit range (`base`..`to`, `to` not necessarily HEAD) and only the
/// uncommitted tree. Each resolves against a real repository, states the commits and boundaries the package will describe, and
/// refuses the ambiguous shapes with words the caller can act on. The package text must follow the scope: no untracked note
/// for a committed range, a warning when the reviewed range ends before HEAD, and a `git_diff` call that reproduces it.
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
        Assert.Equal(["b.txt"], changeSet.Files.Select(static file => file.Path));
        Assert.Equal([second], changeSet.Commits.Select(static commit => commit.Sha));
        Assert.Contains("+b1", changeSet.DiffText, StringComparison.Ordinal);
        Assert.DoesNotContain("dirty.txt", changeSet.DiffText, StringComparison.Ordinal);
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
            changeSet.Files.Select(static file => file.Path).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("main.txt", changeSet.Files.Select(static file => file.Path));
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
        Assert.Equal(["b.txt"], commit.Files.Select(static file => file.Path));
        Assert.Equal([second], commit.Commits.Select(static value => value.Sha));

        var rootCommit = await BuildAsync(new ReviewScope.Commit(root));
        Assert.Equal(root, rootCommit.HeadCommit);
        Assert.Null(rootCommit.Base);
        Assert.Equal(["a.txt"], rootCommit.Files.Select(static file => file.Path));
        Assert.Contains("+a1", rootCommit.DiffText, StringComparison.Ordinal);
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
            changeSet.Files.Select(static file => file.Path).Order(StringComparer.Ordinal));
        Assert.NotEqual(first, changeSet.HeadCommit);
    }

    [Fact]
    public async Task A_range_honours_the_requested_paths()
    {
        var first = Head();
        Commit("b.txt", "b1\n", "b");
        Commit("c.txt", "c1\n", "c");

        var changeSet = await BuildAsync(new ReviewScope.CommitRange(first, "HEAD"), ["c.txt"]);

        Assert.Equal(["c.txt"], changeSet.Files.Select(static file => file.Path));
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
        Assert.Equal(["b.txt"], result.ChangeSet!.Files.Select(static file => file.Path));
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
                chain.Files.Select(static file => file.Path).Order(StringComparer.Ordinal));
            Assert.Contains("+b1", chain.DiffText, StringComparison.Ordinal);
            Assert.Contains("+c1", chain.DiffText, StringComparison.Ordinal);
            Assert.Contains("+d1", chain.DiffText, StringComparison.Ordinal);
        }

        // An unrelated commit between two listed commits splits the read; the newest named commit is still the head.
        Commit("x.txt", "x\n", "interleaved", "2024-01-01T00:00:04Z");
        var last = Commit("e.txt", "e1\n", "e", "2024-01-01T00:00:05Z");
        var split = await BuildAsync(new ReviewScope.CommitSet([last, first]));

        Assert.False(split.SingleSpan);
        Assert.Equal(last, split.HeadCommit);
        Assert.Equal(root, split.Base);
        Assert.Equal([last, first], split.Commits.Select(static commit => commit.Sha));
        Assert.Equal(["b.txt", "e.txt"], split.Files.Select(static file => file.Path).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("x.txt", split.Files.Select(static file => file.Path), StringComparer.Ordinal);
    }

    private sealed class OwnScopes(string worktree, IReadOnlyList<string> paths) : ISessionCommitScopeSource
    {
        public Task<SessionCommitScope> ResolveAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(SessionCommitScope.Own(worktree, paths));
    }

    private static ReviewPackageBuild Render(ReviewChangeSet changeSet, ReviewBrief? brief = null, ReviewPackageLimits? limits = null) =>
        ReviewPackageText.Render(brief ?? new ReviewBrief("check the change set"), changeSet, limits);

    private static ReviewChangeSet CommitSet(ReviewScope scope, string? baseSha, string headSha, string? worktreeHead) => new()
    {
        WorkingDirectory = "C:/work/repo",
        Branch = "main",
        HeadCommit = headSha,
        Base = baseSha,
        Scope = scope,
        WorktreeHead = worktreeHead,
        IncludesWorktree = scope is ReviewScope.Branch or ReviewScope.Uncommitted,
        Files = [new ReviewChangedFile("src/App.cs", "modified", false)],
        Commits = [new ReviewCommit(headSha, "change")],
        DiffText = "diff --git\n+changed\n",
    };

    [Fact]
    public void The_package_states_each_scope_and_gives_the_reproducing_git_diff_arguments()
    {
        const string baseSha = "aaaaaaa0000000000000000000000000000000000";
        const string headSha = "bbbbbbb0000000000000000000000000000000000";
        const string worktreeHead = "ccccccc0000000000000000000000000000000000";
        var cut = new ReviewPackageLimits { DiffChars = 8 };

        var commit = Render(CommitSet(new ReviewScope.Commit(headSha), baseSha, headSha, worktreeHead), limits: cut);
        Assert.Contains("it covers commit bbbbbbb against its first parent (aaaaaaa).", commit.Text, StringComparison.Ordinal);
        Assert.Contains($"git_diff {{\"commit\": \"{headSha}\"}}", commit.Text, StringComparison.Ordinal);
        Assert.Contains("the reviewed range ends at bbbbbbb, not at the current HEAD (ccccccc)", commit.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("untracked - read it before you judge", commit.Text, StringComparison.Ordinal);
        Assert.True(commit.DiffCut);

        var range = Render(CommitSet(new ReviewScope.CommitRange("v1", "v2"), baseSha, headSha, headSha), limits: cut);
        Assert.Contains($"it covers the commits after {baseSha[..7]} up to {headSha[..7]}, with no working tree.", range.Text, StringComparison.Ordinal);
        Assert.Contains($"git_diff {{\"base\": \"{baseSha}\", \"to\": \"{headSha}\"}}", range.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("not at the current HEAD", range.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("untracked - read it before you judge", range.Text, StringComparison.Ordinal);

        var uncommitted = Render(CommitSet(new ReviewScope.Uncommitted(), headSha, headSha, headSha), limits: cut);
        Assert.Contains("it covers the uncommitted working-tree changes against HEAD.", uncommitted.Text, StringComparison.Ordinal);
        Assert.Contains("git_diff {\"uncommitted\": true}", uncommitted.Text, StringComparison.Ordinal);
        Assert.Contains("untracked - read it before you judge", uncommitted.Text, StringComparison.Ordinal);

        var branch = Render(CommitSet(new ReviewScope.Branch("main"), baseSha, headSha, headSha), limits: cut);
        Assert.Contains("it covers the branch and the uncommitted tree.", branch.Text, StringComparison.Ordinal);
        Assert.Contains($"git_diff {{\"base\": \"{baseSha}\"}}", branch.Text, StringComparison.Ordinal);
        Assert.Contains("untracked - read it before you judge", branch.Text, StringComparison.Ordinal);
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
            Files = [new ReviewChangedFile("src/App.cs", "modified", false)],
            DiffText = "diff\n+x\n",
        };

        var rendered = Render(changeSet, covered, new ReviewPackageLimits { DiffChars = 4 });

        Assert.Contains("Steps covered by this scope:", rendered.Text, StringComparison.Ordinal);
        Assert.Contains("- step-1: Wire parser (commits aaaaaaa, bbbbbbb)", rendered.Text, StringComparison.Ordinal);
        Assert.Contains("  summary: Parser wired", rendered.Text, StringComparison.Ordinal);
        Assert.Contains("  verification: dotnet test passed", rendered.Text, StringComparison.Ordinal);
        Assert.Contains("- step-2: Add tests", rendered.Text, StringComparison.Ordinal);
        Assert.Contains("git_diff {\"commit\": \"<sha>\"} for each commit listed above", rendered.Text, StringComparison.Ordinal);
        Assert.Contains("read one by one against their own parents", rendered.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_package_words_root_commit_sets_split_commits_uncommitted_and_stat_only_hints()
    {
        const string baseSha = "aaaaaaa0000000000000000000000000000000000";
        const string headSha = "bbbbbbb0000000000000000000000000000000000";
        var cut = new ReviewPackageLimits { DiffChars = 8 };

        // Uncommitted: Base names HEAD for the diff's start, but the package must not print "base X .. X".
        var uncommitted = Render(CommitSet(new ReviewScope.Uncommitted(), headSha, headSha, headSha), limits: cut);
        Assert.Contains("head bbbbbbb\n", uncommitted.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("base bbbbbbb", uncommitted.Text, StringComparison.Ordinal);

        // A CommitSet rooted at the repository's first commit reports the empty tree, not "after unknown".
        var root = CommitSet(new ReviewScope.CommitSet([headSha]), null, headSha, headSha);
        var rootRendered = Render(root, limits: cut);
        Assert.Contains(
            "it covers the step commits up to bbbbbbb from the empty tree, with no working tree.",
            rootRendered.Text,
            StringComparison.Ordinal);
        Assert.Contains($"git_diff {{\"commit\": \"{headSha}\"}}", rootRendered.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("after unknown", rootRendered.Text, StringComparison.Ordinal);

        // A root chain is one span but has no base revision git_diff can take: name each commit, not "not one span".
        var chain = CommitSet(new ReviewScope.CommitSet([baseSha, headSha]), null, headSha, headSha) with
        {
            Commits = [new ReviewCommit(headSha, "second"), new ReviewCommit(baseSha, "root")],
        };
        var chainRendered = Render(chain, limits: cut);
        Assert.Contains(
            "it covers the step commits up to bbbbbbb from the empty tree, with no working tree.",
            chainRendered.Text,
            StringComparison.Ordinal);
        Assert.Contains(
            "git_diff {\"commit\": \"<sha>\"} for each commit listed above - the chain starts at a root commit, so no base revision can reproduce it",
            chainRendered.Text,
            StringComparison.Ordinal);

        // The file-list truncation hint on a split set asks for statOnly, not full diffs per commit.
        var split = CommitSet(new ReviewScope.CommitSet([baseSha, headSha]), baseSha, headSha, headSha) with
        {
            SingleSpan = false,
            Files =
            [
                new ReviewChangedFile("src/A.cs", "modified", false),
                new ReviewChangedFile("src/B.cs", "modified", false),
            ],
        };
        var splitRendered = Render(split, limits: new ReviewPackageLimits { FileLines = 1, DiffChars = 100_000 });
        Assert.Contains("head bbbbbbb\n", splitRendered.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("base aaaaaaa .. bbbbbbb", splitRendered.Text, StringComparison.Ordinal);
        Assert.Contains(
            "git_diff {\"commit\": \"<sha>\", \"statOnly\": true} for each commit listed above - these commits are not one span, so one range cannot reproduce them",
            splitRendered.Text,
            StringComparison.Ordinal);
    }
}
