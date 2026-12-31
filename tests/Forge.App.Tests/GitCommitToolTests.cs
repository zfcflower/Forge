// git_commit commits only the calling session's own paths.
using Forge.Abstractions;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>A commit scope fixed per test; every session resolves to the same scope.</summary>
internal sealed class FixedCommitScopes(SessionCommitScope scope) : ISessionCommitScopeSource
{
    public Task<SessionCommitScope> ResolveAsync(string sessionId, CancellationToken ct) => Task.FromResult(scope);
}

public sealed class GitCommitToolTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-commit-tool-");
    private readonly GitCli git = new();

    public GitCommitToolTests()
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

    private async Task<string> GitOutputAsync(params string[] args)
    {
        var result = await git.RunAsync(repo, args, TestContext.Current.CancellationToken);
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
        return result.StandardOutput.Trim();
    }

    private GitTools Tools(SessionCommitScope scope) =>
        new(git, new GitToolSettings(), new FixedCommitScopes(scope), new FakeTurnCheckpointStore());

    private static ToolCall CommitCall(string subject) =>
        new("1", GitToolNames.Commit, "{\"subject\":\"" + subject + "\"}");

    [Fact]
    public async Task The_tool_commits_only_the_calling_session_own_paths()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "mine");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "another session's work");
        var tools = Tools(SessionCommitScope.Own(repo, ["a.txt"]));

        var result = await tools.Commit!.InvokeAsync(
            CommitCall("own work"),
            new ToolContext("s-own", repo),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Text);
        Assert.StartsWith("Committed ", result.Text, StringComparison.Ordinal);
        Assert.Equal("a.txt", await GitOutputAsync("show", "--name-only", "--format=", "HEAD"));
        // The other session's file is untouched in content and still uncommitted.
        Assert.Equal("another session's work", File.ReadAllText(Path.Combine(repo, "b.txt")));
        Assert.Equal("M b.txt", await GitOutputAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task An_own_session_with_nothing_of_its_own_left_gets_a_non_error_nothing_to_commit()
    {
        File.WriteAllText(Path.Combine(repo, "b.txt"), "another session's work");
        var headBefore = await GitOutputAsync("rev-parse", "HEAD");
        var tools = Tools(SessionCommitScope.Own(repo, ["a.txt"]));

        var result = await tools.Commit!.InvokeAsync(
            CommitCall("own work"),
            new ToolContext("s-own", repo),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Text);
        Assert.StartsWith("Nothing to commit", result.Text, StringComparison.Ordinal);
        Assert.Equal(headBefore, await GitOutputAsync("rev-parse", "HEAD"));
    }

    [Fact]
    public void Git_commit_is_registered_only_when_a_commit_scope_exists()
    {
        var withScopes = Tools(SessionCommitScope.Own(repo, ["a.txt"]));
        Assert.NotNull(withScopes.Commit);
        Assert.Contains(GitToolNames.Commit, withScopes.All.Select(static tool => tool.Definition.Name));

        var withoutScopes = new GitTools(git, new GitToolSettings());
        Assert.Null(withoutScopes.Commit);
        Assert.DoesNotContain(GitToolNames.Commit, withoutScopes.All.Select(static tool => tool.Definition.Name));
    }
}
