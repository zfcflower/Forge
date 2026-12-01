using System.Diagnostics;
using Forge.App.Git;
using Forge.Core.Agents;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a command changed on disk, read from a real repository: the snapshot names the workspace's changed files by
/// workspace-relative path, and two snapshots around a command tell apart the files it changed from the ones that were
/// already changed and left alone.
/// </summary>
public sealed class GitWorkingTreeChangesTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-tree-");
    private readonly GitWorkingTreeChanges probe = new(new GitCli());

    public GitWorkingTreeChangesTests()
    {
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        Write("a.txt", "one");
        Write("sub/kept.txt", "kept");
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

    [Fact]
    public async Task A_command_that_rewrites_a_changed_file_and_creates_one_is_seen_and_an_untouched_change_is_not()
    {
        Write("a.txt", "two");
        Write("left.txt", "already here");
        var before = await probe.SnapshotAsync(repo, CancellationToken.None);

        // The "command": rewrites a file that was already dirty and creates one in a subdirectory.
        Write("a.txt", "three, longer");
        Write("sub/new.txt", "generated");
        var after = await probe.SnapshotAsync(repo, CancellationToken.None);

        Assert.NotNull(before);
        Assert.NotNull(after);
        Assert.Equal(["a.txt", "left.txt", "sub/new.txt"], after.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["a.txt", "sub/new.txt"], WorkingTreeDiff.Changed(before, after));
    }

    [Fact]
    public async Task A_workspace_inside_a_repository_sees_only_its_own_files_by_its_own_paths()
    {
        Write("a.txt", "two");
        Write("sub/new.txt", "generated");

        var files = await probe.SnapshotAsync(Path.Combine(repo, "sub"), CancellationToken.None);

        Assert.NotNull(files);
        Assert.Equal(["new.txt"], files.Keys);
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void Run(params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} exited {process.ExitCode}: {stderr.GetAwaiter().GetResult()}");
    }
}
