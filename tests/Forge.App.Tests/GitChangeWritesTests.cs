using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The three working-tree writes behind the files panel's commit button, against a real repository: they are the ones that
/// can lose work, so what each leaves behind is pinned exactly.
/// </summary>
public sealed class GitChangeWritesTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-changes-");
    private readonly GitCli git = new();

    public GitChangeWritesTests()
    {
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one");
        Run("add", "-A");
        Run("commit", "-q", "-m", "init");
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        TempDirectories.Delete(repo);
    }

    private void Run(params string[] args)
    {
        var result = git.RunAsync(repo, args, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }

    private async Task<string> OutputAsync(params string[] args) =>
        (await git.RunAsync(repo, args, TestContext.Current.CancellationToken)).StandardOutput.Trim();

    [Fact]
    public async Task Amend_folds_edits_additions_and_deletions_into_the_last_commit_and_keeps_its_message()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");

        var amended = await git.AmendAsync(repo, ct: TestContext.Current.CancellationToken);

        Assert.Equal("init", amended.Subject);
        Assert.Equal("1", await OutputAsync("rev-list", "--count", "HEAD"));
        Assert.Equal(string.Empty, await OutputAsync("status", "--porcelain"));
        Assert.Equal("two", await OutputAsync("show", "HEAD:a.txt"));
        Assert.Equal("new", await OutputAsync("show", "HEAD:b.txt"));
    }

    [Fact]
    public async Task Stash_takes_tracked_edits_and_untracked_files_and_leaves_a_clean_tree()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");

        await git.StashAsync(repo, ct: TestContext.Current.CancellationToken);

        Assert.Equal(string.Empty, await OutputAsync("status", "--porcelain"));
        Assert.Equal("one", File.ReadAllText(Path.Combine(repo, "a.txt")));
        Assert.False(File.Exists(Path.Combine(repo, "b.txt")));
        Assert.Single((await OutputAsync("stash", "list")).Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task Reset_to_head_restores_tracked_files_and_drops_staged_additions_but_never_touches_untracked_files()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "staged.txt"), "staged");
        Run("add", "staged.txt");
        File.WriteAllText(Path.Combine(repo, "loose.txt"), "loose");

        await git.ResetToHeadAsync(repo, TestContext.Current.CancellationToken);

        Assert.Equal("one", File.ReadAllText(Path.Combine(repo, "a.txt")));
        Assert.False(File.Exists(Path.Combine(repo, "staged.txt")));
        Assert.Equal("loose", File.ReadAllText(Path.Combine(repo, "loose.txt")));
        Assert.Equal("?? loose.txt", await OutputAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task Amend_with_paths_takes_only_those_files_and_leaves_the_rest_dirty()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");

        await git.AmendAsync(repo, ["a.txt"], ct: TestContext.Current.CancellationToken);

        Assert.Equal("two", await OutputAsync("show", "HEAD:a.txt"));
        Assert.Equal("?? b.txt", await OutputAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task Stash_with_paths_takes_only_those_files()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");

        await git.StashAsync(repo, ["b.txt"], TestContext.Current.CancellationToken);

        Assert.False(File.Exists(Path.Combine(repo, "b.txt")));
        Assert.Equal("two", File.ReadAllText(Path.Combine(repo, "a.txt")));
        Assert.Equal("M a.txt", await OutputAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task Discard_paths_restores_tracked_files_and_unstages_new_ones_without_touching_the_rest()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "kept.txt"), "kept");
        File.WriteAllText(Path.Combine(repo, "staged.txt"), "staged");
        Run("add", "staged.txt");
        File.Delete(Path.Combine(repo, "staged.txt"));

        await git.DiscardPathsAsync(repo, ["a.txt"], ["staged.txt"], TestContext.Current.CancellationToken);

        Assert.Equal("one", File.ReadAllText(Path.Combine(repo, "a.txt")));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(repo, "kept.txt")));
        Assert.Equal("?? kept.txt", await OutputAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task A_new_file_in_a_subdirectory_keeps_its_repository_relative_name_in_the_diff()
    {
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        File.WriteAllText(Path.Combine(repo, "docs", "a.txt"), "new");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");

        var diff = await git.GetDiffAsync(
            Path.Combine(repo, "docs"),
            new GitDiffOptions { IncludeUntracked = true, Paths = ["."] },
            TestContext.Current.CancellationToken);

        // Same key as git status gives it: a bare "a.txt" would collide with the modified file at the root.
        Assert.Equal(["docs/a.txt"], diff.Select(file => file.Path));
    }
}
