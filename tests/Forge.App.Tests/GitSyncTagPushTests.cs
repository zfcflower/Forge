using System.Diagnostics;
using Forge.Abstractions;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Publishing a release tag needs a push the agent is allowed to make: shell refuses <c>git push</c> in favour of
/// <c>git_sync</c>, so pushing the tag <c>git tag</c> created is the tool's job. These cases pin that push, its refusals,
/// and the lease discipline the branch push already carries.
/// </summary>
public sealed class GitSyncTagPushTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-git-tag-");
    private readonly GitTools tools = new(new GitCli(), new GitToolSettings());
    private readonly string remote;
    private readonly string repo;

    public GitSyncTagPushTests()
    {
        remote = Path.Combine(root, "remote.git");
        repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(remote);
        Directory.CreateDirectory(repo);
        Git(remote, "init", "-q", "--bare", "-b", "main");
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "config", "user.email", "t@t");
        Git(repo, "config", "user.name", "t");
        Git(repo, "config", "commit.gpgsign", "false");
        Git(repo, "config", "tag.gpgsign", "false");
        Git(repo, "remote", "add", "origin", remote);
        Commit("a.txt", "one\n", "first");
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        TempDirectories.Delete(root);
    }

    [Fact]
    public async Task A_local_tag_is_pushed_to_refs_tags_on_the_remote()
    {
        Git(repo, "tag", "v0.06");

        var result = await PushAsync("""{"operation":"push","tag":"v0.06"}""");

        Assert.False(result.IsError, result.Content);
        Assert.Equal("Pushed tag v0.06 to origin (new tag).", result.Content);
        Assert.Equal(GitOutput(repo, "rev-parse", "HEAD"), GitOutput(remote, "rev-parse", "refs/tags/v0.06"));
    }

    [Fact]
    public async Task Pushing_a_tag_that_was_never_created_tells_the_agent_to_create_it()
    {
        var result = await PushAsync("""{"operation":"push","tag":"v9.9"}""");

        Assert.True(result.IsError);
        Assert.Equal("Other: Tag v9.9 does not exist locally; create it with git tag v9.9 first.", result.Content);
    }

    [Fact]
    public async Task A_remote_tag_at_another_commit_is_refused_and_left_untouched()
    {
        Git(repo, "tag", "v1");
        var first = await PushAsync("""{"operation":"push","tag":"v1"}""");
        Assert.False(first.IsError, first.Content);
        var published = GitOutput(remote, "rev-parse", "refs/tags/v1");

        Commit("a.txt", "two\n", "second");
        Git(repo, "tag", "-f", "v1");

        var result = await PushAsync("""{"operation":"push","tag":"v1"}""");

        Assert.True(result.IsError);
        Assert.StartsWith("NonFastForward: Could not push tag v1 to origin.", result.Content, StringComparison.Ordinal);
        Assert.Contains("Next: The remote tag exists at another commit", result.Content, StringComparison.Ordinal);
        Assert.Equal(published, GitOutput(remote, "rev-parse", "refs/tags/v1"));
    }

    [Fact]
    public async Task An_annotated_tag_is_pushed_as_its_tag_object()
    {
        Git(repo, "tag", "-a", "v3", "-m", "release 0.06");

        var result = await PushAsync("""{"operation":"push","tag":"v3"}""");

        Assert.False(result.IsError, result.Content);
        Assert.Equal("Pushed tag v3 to origin (new tag).", result.Content);
        var localTag = GitOutput(repo, "rev-parse", "refs/tags/v3");
        Assert.Equal(localTag, GitOutput(remote, "rev-parse", "refs/tags/v3"));
        Assert.Equal(GitOutput(repo, "rev-parse", "HEAD"), GitOutput(remote, "rev-parse", "refs/tags/v3^{commit}"));
    }

    [Fact]
    public async Task A_lease_on_a_tag_the_remote_never_had_pushes_it_and_says_the_tag_must_not_exist()
    {
        Git(repo, "tag", "v1");

        var result = await PushAsync("""{"operation":"push","tag":"v1","forceWithLease":true}""");

        Assert.False(result.IsError, result.Content);
        Assert.Equal("Pushed tag v1 to origin (new tag, lease: the tag must not exist).", result.Content);
        Assert.Equal(GitOutput(repo, "rev-parse", "refs/tags/v1"), GitOutput(remote, "rev-parse", "refs/tags/v1"));
    }

    [Fact]
    public async Task A_leased_repush_of_the_same_tag_also_reports_that_nothing_was_pushed()
    {
        Git(repo, "tag", "v1");
        var first = await PushAsync("""{"operation":"push","tag":"v1"}""");
        Assert.False(first.IsError, first.Content);

        var result = await PushAsync("""{"operation":"push","tag":"v1","forceWithLease":true}""");

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            $"Tag v1 on origin is already at {GitOutput(repo, "rev-parse", "refs/tags/v1")[..7]}; nothing was pushed.",
            result.Content);
    }

    [Fact]
    public async Task A_stale_lease_refuses_the_move_and_names_the_failure()
    {
        Git(repo, "tag", "v1");
        var first = await PushAsync("""{"operation":"push","tag":"v1"}""");
        Assert.False(first.IsError, first.Content);

        Commit("a.txt", "two\n", "second");
        Git(repo, "tag", "-f", "v1");

        var result = await new GitCli().PushAsync(
            repo,
            new GitPushOptions
            {
                Tag = "v1",
                ForceWithLease = true,
                ExpectedRemoteCommit = new string('a', 40),
            },
            ct: CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(GitRemoteFailureKind.NonFastForward, result.Failure);
        Assert.StartsWith("Could not push tag v1 to origin.", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SourceCommit_is_refused_with_a_tag_because_only_a_branch_is_pinned_to_one()
    {
        Git(repo, "tag", "v1");

        var result = await new GitCli().PushAsync(
            repo,
            new GitPushOptions { Tag = "v1", SourceCommit = GitOutput(repo, "rev-parse", "HEAD") },
            ct: CancellationToken.None);

        Assert.Equal(GitRemoteFailureKind.Other, result.Failure);
        Assert.Equal("SourceCommit applies to a branch push, not a tag.", result.Message);
    }

    [Fact]
    public async Task A_name_that_is_not_a_valid_ref_is_refused_before_git_touches_the_remote()
    {
        var result = await PushAsync("""{"operation":"push","tag":"v1:main"}""");

        Assert.True(result.IsError);
        Assert.Equal("Other: 'v1:main' is not a valid tag name; see git check-ref-format.", result.Content);
    }

    [Fact]
    public async Task Moving_a_remote_tag_happens_only_under_a_lease_of_the_observed_tip()
    {
        Git(repo, "tag", "v1");
        var first = await PushAsync("""{"operation":"push","tag":"v1"}""");
        Assert.False(first.IsError, first.Content);
        var published = GitOutput(remote, "rev-parse", "refs/tags/v1");

        Commit("a.txt", "two\n", "second");
        Git(repo, "tag", "-f", "v1");

        var result = await PushAsync("""{"operation":"push","tag":"v1","forceWithLease":true}""");

        Assert.False(result.IsError, result.Content);
        Assert.Equal($"Pushed tag v1 to origin (lease {published[..7]}).", result.Content);
        Assert.Equal(GitOutput(repo, "rev-parse", "refs/tags/v1"), GitOutput(remote, "rev-parse", "refs/tags/v1"));
    }

    [Fact]
    public async Task Pushing_the_same_tag_again_reports_that_nothing_was_pushed()
    {
        Git(repo, "tag", "v1");
        var first = await PushAsync("""{"operation":"push","tag":"v1"}""");
        Assert.False(first.IsError, first.Content);

        var result = await PushAsync("""{"operation":"push","tag":"v1"}""");

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            $"Tag v1 on origin is already at {GitOutput(repo, "rev-parse", "refs/tags/v1")[..7]}; nothing was pushed.",
            result.Content);
    }

    [Fact]
    public async Task A_detached_head_does_not_block_pushing_a_tag()
    {
        Git(repo, "checkout", "-q", "--detach");
        Git(repo, "tag", "v2");

        var result = await PushAsync("""{"operation":"push","tag":"v2"}""");

        Assert.False(result.IsError, result.Content);
        Assert.Equal("Pushed tag v2 to origin (new tag).", result.Content);
        Assert.Equal(GitOutput(repo, "rev-parse", "HEAD"), GitOutput(remote, "rev-parse", "refs/tags/v2"));
    }

    [Fact]
    public async Task SetUpstream_with_a_tag_is_refused_because_only_a_branch_tracks_one()
    {
        Git(repo, "tag", "v1");

        var result = await PushAsync("""{"operation":"push","tag":"v1","setUpstream":true}""");

        Assert.True(result.IsError);
        Assert.Equal("Other: setUpstream applies to a branch push, not a tag.", result.Content);
    }

    [Fact]
    public async Task Tag_outside_a_push_operation_is_refused_instead_of_being_ignored()
    {
        Git(repo, "tag", "v1");

        var result = await PushAsync("""{"operation":"pull","tag":"v1"}""");

        Assert.True(result.IsError);
        Assert.Equal(
            ToolArgumentError.Refusal("git_sync", "'tag' applies to the push operation only."),
            result.Content);
    }

    [Fact]
    public async Task An_empty_tag_name_is_an_error_rather_than_a_branch_push()
    {
        var result = await PushAsync("""{"operation":"push","tag":""}""");

        Assert.True(result.IsError);
        Assert.Equal("Other: A tag name is required.", result.Content);
    }

    private async Task<ToolResult> PushAsync(string json) =>
        await tools.Sync.InvokeAsync(new ToolCall("c", GitTools.SyncName, json), new ToolContext("s1", repo), CancellationToken.None);

    private void Commit(string name, string content, string message)
    {
        File.WriteAllText(Path.Combine(repo, name), content);
        Git(repo, "add", name);
        Git(repo, "commit", "-q", "-m", message);
    }

    private static void Git(string directory, params string[] args) => GitOutput(directory, args);

    private static string GitOutput(string directory, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in args)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        // stderr is drained on its own task first: a full stderr pipe would block the child while stdout is still being read.
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(
            process.ExitCode == 0,
            $"git {string.Join(' ', args)} exited {process.ExitCode}: {stderr.GetAwaiter().GetResult()}");
        return stdout.Trim();
    }
}
