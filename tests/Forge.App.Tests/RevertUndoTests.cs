using System.Text;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A revert keeps what it wrote, so it can be taken back: the receipt holds both sides of the edit, and the undo refuses when the
/// file is no longer what the revert left there. That refusal is the whole safety net - a file an agent has written to since is
/// not the file the reader meant to restore.
/// </summary>
public sealed class RevertUndoTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-revert-undo-");
    private readonly GitCli git = new();

    public RevertUndoTests()
    {
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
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

    private void Commit(string name, string content)
    {
        File.WriteAllText(Path.Combine(repo, name), content);
        Run("add", "-A");
        Run("commit", "-q", "-m", name);
    }

    private async Task<FileDiff> DiffAsync(string path)
    {
        var diffs = await git.GetDiffAsync(
            repo,
            new GitDiffOptions { IncludeUntracked = true, Paths = [path], ContextLines = GitCli.FullContextLines },
            TestContext.Current.CancellationToken);
        return Assert.Single(diffs);
    }

    // forge-workspace/R16
    [Fact]
    public async Task A_revert_can_be_taken_back_and_the_file_comes_back_exactly()
    {
        Commit("a.txt", "one\ntwo\n");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\nTWO\n");

        var reverted = await ChangeBlockReverter.RevertFileAsync(repo, await DiffAsync("a.txt"), TestContext.Current.CancellationToken);
        Assert.True(reverted.Succeeded, reverted.Detail);
        Assert.Equal("one\ntwo\n", File.ReadAllText(Path.Combine(repo, "a.txt")));

        var receipt = Assert.IsType<RevertReceipt>(reverted.Receipt);
        Assert.Equal(Path.Combine(repo, "a.txt"), receipt.FullPath);

        // Both sides of the edit, in the order they happened: what the working tree had, then what the revert left.
        Assert.Equal(Encoding.UTF8.GetBytes("one\nTWO\n"), receipt.Before);
        Assert.Equal(Encoding.UTF8.GetBytes("one\ntwo\n"), receipt.After);

        Assert.Equal(UndoOutcome.Restored, await ChangeBlockReverter.UndoAsync(receipt, TestContext.Current.CancellationToken));
        Assert.Equal("one\nTWO\n", File.ReadAllText(Path.Combine(repo, "a.txt")));
    }

    // forge-workspace/R16
    [Fact]
    public async Task An_undo_is_refused_when_the_file_changed_after_the_revert()
    {
        Commit("a.txt", "one\ntwo\n");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\nTWO\n");
        var receipt = Assert.IsType<RevertReceipt>((await ChangeBlockReverter.RevertFileAsync(
            repo,
            await DiffAsync("a.txt"),
            TestContext.Current.CancellationToken)).Receipt);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "someone else wrote this\n");

        Assert.Equal(UndoOutcome.FileChanged, await ChangeBlockReverter.UndoAsync(receipt, TestContext.Current.CancellationToken));

        // Nothing was written: the refusal is the whole answer, not a partial edit.
        Assert.Equal("someone else wrote this\n", File.ReadAllText(Path.Combine(repo, "a.txt")));
    }

    // forge-workspace/R16
    [Fact]
    public async Task Taking_back_the_revert_of_an_added_file_puts_the_file_back()
    {
        Commit("keep.txt", "keep\n");
        File.WriteAllText(Path.Combine(repo, "new.txt"), "added\n");
        var receipt = Assert.IsType<RevertReceipt>((await ChangeBlockReverter.RevertFileAsync(
            repo,
            await DiffAsync("new.txt"),
            TestContext.Current.CancellationToken)).Receipt);

        // The revert of an added file deletes it, so the undo's "after" side is absence itself.
        Assert.False(File.Exists(Path.Combine(repo, "new.txt")));
        Assert.Null(receipt.After);
        Assert.Equal(Encoding.UTF8.GetBytes("added\n"), receipt.Before);

        Assert.Equal(UndoOutcome.Restored, await ChangeBlockReverter.UndoAsync(receipt, TestContext.Current.CancellationToken));
        Assert.Equal("added\n", File.ReadAllText(Path.Combine(repo, "new.txt")));
    }

    // forge-workspace/R16
    [Fact]
    public async Task Taking_back_the_revert_of_a_deleted_file_deletes_it_again()
    {
        Commit("gone.txt", "restore me\n");
        File.Delete(Path.Combine(repo, "gone.txt"));
        var receipt = Assert.IsType<RevertReceipt>((await ChangeBlockReverter.RevertFileAsync(
            repo,
            await DiffAsync("gone.txt"),
            TestContext.Current.CancellationToken)).Receipt);
        Assert.Equal("restore me\n", File.ReadAllText(Path.Combine(repo, "gone.txt")));
        Assert.Null(receipt.Before);

        Assert.Equal(UndoOutcome.Restored, await ChangeBlockReverter.UndoAsync(receipt, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(repo, "gone.txt")));
    }

    // forge-workspace/R16
    [Fact]
    public async Task A_file_too_large_to_hold_gets_reverted_without_an_undo_offer()
    {
        var big = new string('x', ChangeBlockReverter.MaxUndoBytes + 1);
        Commit("big.txt", "one\n");
        File.WriteAllText(Path.Combine(repo, "big.txt"), big);

        var reverted = await ChangeBlockReverter.RevertFileAsync(repo, await DiffAsync("big.txt"), TestContext.Current.CancellationToken);

        // The revert still happens; what is dropped is only the offer to take it back.
        Assert.True(reverted.Succeeded, reverted.Detail);
        Assert.Null(reverted.Receipt);
        Assert.Equal("one\n", File.ReadAllText(Path.Combine(repo, "big.txt")));
    }
}
