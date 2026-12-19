using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The safety checks of <see cref="GitCli.RestoreTreePathsAsync"/>: a restore must not write through a path that is
/// currently a non-empty directory holding unrelated files, and must not accept paths outside the repository root.
/// </summary>
public sealed class GitRestoreTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-git-restore-");
    private readonly GitCli git = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Restoring_a_file_over_a_nonempty_directory_fails_before_any_write()
    {
        var repo = Path.Combine(directory, "repo");
        Directory.CreateDirectory(repo);
        await InitAsync(repo);
        var foo = Path.Combine(repo, "foo");
        File.WriteAllText(foo, "base\n");
        var tree = await git.SnapshotTreeAsync(repo, TestContext.Current.CancellationToken);

        File.Delete(foo);
        Directory.CreateDirectory(foo);
        var kept = Path.Combine(foo, "keep.txt");
        File.WriteAllText(kept, "keep\n");

        var error = await Assert.ThrowsAsync<GitException>(() =>
            git.RestoreTreePathsAsync(repo, tree, ["foo"], TestContext.Current.CancellationToken));

        Assert.Contains("foo", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(foo));
        Assert.Equal("keep\n", File.ReadAllText(kept));
        Assert.False(File.Exists(Path.Combine(directory, "outside.txt")));
    }

    [Fact]
    public async Task A_relative_path_escaping_the_repository_is_rejected()
    {
        var repo = Path.Combine(directory, "repo");
        Directory.CreateDirectory(repo);
        await InitAsync(repo);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a\n");
        var tree = await git.SnapshotTreeAsync(repo, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            git.RestoreTreePathsAsync(repo, tree, [Path.Combine("..", "outside.txt")], TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(directory, "outside.txt")));
    }

    private async Task InitAsync(string repo)
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var arguments in new[] { new[] { "init", "-q" }, new[] { "config", "core.autocrlf", "false" } })
        {
            var result = await git.RunAsync(repo, arguments, ct);
            Assert.True(result.Success, $"git {string.Join(' ', arguments)} failed: {result.StandardError}");
        }
    }
}
