using Forge.App.Agents;
using Forge.Core.Storage;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The shared snapshot policy of turn checkpoints: tracked content stays repository-wide and uncapped, while untracked
/// files outside the session directory or over the size cap are left out of every snapshot - including the current-tree
/// snapshot a rewind diffs against, so those files are never mistaken for session changes.
/// </summary>
public sealed class SnapshotPolicyTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-snapshot-policy-");
    private readonly string repo;
    private readonly string sub;
    private readonly GitCli git = new();

    public SnapshotPolicyTests()
    {
        repo = Path.Combine(directory, "repo");
        sub = Path.Combine(repo, "sub");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            TempDirectories.Delete(directory);
        }
    }

    private async Task InitializeRepositoryAsync()
    {
        Directory.CreateDirectory(sub);
        await RunGitAsync("init", "-q", "-b", "main");
        await RunGitAsync("config", "user.email", "t@t");
        await RunGitAsync("config", "user.name", "t");
        await RunGitAsync("config", "commit.gpgsign", "false");
        await RunGitAsync("config", "core.autocrlf", "false");
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "one\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(sub, "tracked.txt"), "sub\n", TestContext.Current.CancellationToken);
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-q", "-m", "init");
    }

    private async Task RunGitAsync(params string[] arguments)
    {
        var result = await git.RunAsync(repo, arguments, TestContext.Current.CancellationToken);
        Assert.True(result.Success, $"git {string.Join(' ', arguments)} failed: {result.StandardError}");
    }

    private async Task<string> GitOutputAsync(params string[] arguments)
    {
        var result = await git.RunAsync(repo, arguments, TestContext.Current.CancellationToken);
        Assert.True(result.Success, $"git {string.Join(' ', arguments)} failed: {result.StandardError}");
        return result.StandardOutput.Trim();
    }

    [Fact]
    public async Task Oversized_untracked_file_is_excluded_while_small_untracked_and_tracked_changes_stay()
    {
        var ct = TestContext.Current.CancellationToken;
        await InitializeRepositoryAsync();
        var headTree = await GitOutputAsync("rev-parse", "HEAD^{tree}");
        var oversized = new string('x', (int)GitSnapshotPolicy.DefaultMaxUntrackedFileBytes + 1);

        // The tracked modification is over the cap too: the cap applies only to untracked files.
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), oversized, ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "small.txt"), "small\n", ct);
        var big = Path.Combine(repo, "big.bin");
        await File.WriteAllTextAsync(big, oversized, ct);

        var snapshot = await git.SnapshotTreeAsync(repo, ct);
        var paths = await git.GetTreeDiffPathsAsync(repo, headTree, snapshot, ct);
        Assert.Equal(["a.txt", "small.txt"], paths.Order(StringComparer.Ordinal).ToArray());

        File.Delete(big);
        var withoutBig = await git.SnapshotTreeAsync(repo, ct);
        Assert.Equal(snapshot, withoutBig);
    }

    [Fact]
    public async Task Activity_directory_confines_untracked_files_while_tracked_changes_stay_repository_wide()
    {
        var ct = TestContext.Current.CancellationToken;
        await InitializeRepositoryAsync();
        var headTree = await GitOutputAsync("rev-parse", "HEAD^{tree}");
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "two\n", ct);
        await File.WriteAllTextAsync(Path.Combine(sub, "tracked.txt"), "sub-two\n", ct);
        await File.WriteAllTextAsync(Path.Combine(sub, "new.txt"), "new\n", ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "outside.txt"), "outside\n", ct);

        var snapshot = await git.SnapshotTreeAsync(repo, new GitSnapshotPolicy { ActivityDirectory = "sub" }, ct);
        var paths = await git.GetTreeDiffPathsAsync(repo, headTree, snapshot, ct);
        Assert.Equal(["a.txt", "sub/new.txt", "sub/tracked.txt"], paths.Order(StringComparer.Ordinal).ToArray());

        var absolute = await git.SnapshotTreeAsync(repo, new GitSnapshotPolicy { ActivityDirectory = sub }, ct);
        Assert.Equal(snapshot, absolute);
    }

    [Fact]
    public async Task Turn_checkpoint_rewind_and_undo_ignore_omitted_untracked_files()
    {
        var ct = TestContext.Current.CancellationToken;
        await InitializeRepositoryAsync();
        var dataDirectory = Path.Combine(directory, "db");
        await using var checkpoints = new SqliteTurnCheckpointStore(dataDirectory);
        await using var metrics = new SqliteTurnMetricsStore(dataDirectory);
        var service = new TurnCheckpointService(git, checkpoints, metrics);

        var big = Path.Combine(sub, "big.bin");
        var bigText = new string('b', (int)GitSnapshotPolicy.DefaultMaxUntrackedFileBytes + 1);
        var outside = Path.Combine(repo, "outside.txt");
        await File.WriteAllTextAsync(big, bigText, ct);
        await File.WriteAllTextAsync(outside, "outside\n", ct);

        await service.BeginAsync("s1", 1, sub, ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "two\n", ct);
        await File.WriteAllTextAsync(Path.Combine(sub, "new.txt"), "new\n", ct);
        await service.CompleteAsync("s1", 1, sub, ct);

        await service.BeginAsync("s1", 2, sub, ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "three\n", ct);

        var restore = Assert.IsType<TurnFileRestore>(await service.RewindFilesAsync("s1", 1, 0, ct));
        Assert.Equal("one\n", await File.ReadAllTextAsync(Path.Combine(repo, "a.txt"), ct));
        Assert.False(File.Exists(Path.Combine(sub, "new.txt")));
        Assert.Equal("outside\n", await File.ReadAllTextAsync(outside, ct));
        Assert.Equal(bigText, await File.ReadAllTextAsync(big, ct));

        await service.RestoreFilesAsync(restore, ct);
        Assert.Equal("three\n", await File.ReadAllTextAsync(Path.Combine(repo, "a.txt"), ct));
        Assert.Equal("new\n", await File.ReadAllTextAsync(Path.Combine(sub, "new.txt"), ct));
        Assert.Equal("outside\n", await File.ReadAllTextAsync(outside, ct));
        Assert.Equal(bigText, await File.ReadAllTextAsync(big, ct));
    }
}
