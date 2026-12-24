// a user-driven session's review reads only its own paths.
using Forge.Abstractions;
using Forge.App.Git;
using Forge.Core.Tools;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

public sealed class ReviewChangeSetScopeTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-review-scope-");
    private readonly GitCli git = new();

    public ReviewChangeSetScopeTests()
    {
        Directory.CreateDirectory(repo);
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "one");
        Run("add", "-A");
        Run("commit", "-q", "-m", "init");
    }

    public void Dispose() => TempDirectories.Delete(repo);

    private void Run(params string[] args)
    {
        var result = git.RunAsync(repo, args, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }

    private static ReviewChangeSetRequest Uncommitted(string repo, string sessionId) => new()
    {
        WorkingDirectory = repo,
        SessionId = sessionId,
        Scope = new ReviewScope.Branch("HEAD"),
        NarrowToSession = true,
    };

    [Fact]
    public async Task An_own_scope_narrows_the_review_to_the_session_own_paths()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "mine");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "another session's work");
        var source = new ReviewChangeSetSource(git, new FixedCommitScopes(SessionCommitScope.Own(repo, ["a.txt"])));

        var result = await source.BuildAsync(
            Uncommitted(repo, "s-own"),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Error);
        Assert.NotNull(result.ChangeSet);
        var changeSet = result.ChangeSet!;
        Assert.Equal(["a.txt"], changeSet.Paths);
        // The other session's file is not listed either: the reviewer never sees it as part of this change set.
        var file = Assert.Single(changeSet.Files);
        Assert.Equal("a.txt", file.Path);
    }

    [Fact]
    public async Task A_root_scope_reviews_the_whole_change_set()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "mine");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "theirs");
        var source = new ReviewChangeSetSource(git, new FixedCommitScopes(SessionCommitScope.Root(repo)));

        var result = await source.BuildAsync(
            Uncommitted(repo, "s-root"),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Error);
        Assert.NotNull(result.ChangeSet);
        var changeSet = result.ChangeSet!;
        Assert.Empty(changeSet.Paths);
        Assert.Equal(
            ["a.txt", "b.txt"],
            changeSet.Files.Select(static file => file.Path).OrderBy(static path => path, StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_owned_scope_with_no_paths_yet_reviews_nothing_instead_of_the_whole_worktree()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "mine");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "another session's work");
        var source = new ReviewChangeSetSource(git, new FixedCommitScopes(SessionCommitScope.Own(repo, [])));

        var result = await source.BuildAsync(
            Uncommitted(repo, "s-own-empty"),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Error);
        Assert.NotNull(result.ChangeSet);
        var changeSet = result.ChangeSet!;
        Assert.Empty(changeSet.Files);
        Assert.Empty(changeSet.Commits);
        Assert.Equal(string.Empty, changeSet.DiffText);
        Assert.Empty(changeSet.Paths);
    }
}
