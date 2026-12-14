using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// 「忽略空白」 - the switch that hides changes that are only whitespace (<c>forge-app-ui/R12</c>). What these cases pin is that it
/// really reads the diff under <c>-w</c>, that a real change beside a reindented line still shows, and - the part that has to
/// hold for the button to be safe - that reverting the whole file still puts the file back exactly, whitespace included.
/// </summary>
[Collection("forge-app-ui")]
public sealed class WhitespaceIgnoreTests : IDisposable
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    private readonly string repo = TempDirectories.Create("forge-whitespace-");
    private readonly GitCli git = new();
    private readonly string file;

    public WhitespaceIgnoreTests()
    {
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        file = Path.Combine(repo, "a.txt");
        File.WriteAllText(file, "one\ntwo\n");
        Run("add", "-A");
        Run("commit", "-q", "-m", "one");
    }

    public void Dispose()
    {
        foreach (var candidate in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(candidate, FileAttributes.Normal);
        }

        TempDirectories.Delete(repo);
    }

    private void Run(params string[] args)
    {
        var result = git.RunAsync(repo, args, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }

    private async Task<ChangesViewModel> AttachedAsync()
    {
        var review = new ChangesViewModel(git, new FakeTurnCheckpointStore());
        review.Attach(new PanelContext("session", repo, null));
        await review.LoadAsync(TestContext.Current.CancellationToken);
        return review;
    }

    /// <summary>
    /// Flips the switch and waits for the read it starts to be *applied*: <c>HasFiles</c> is raised after the new rows exist and
    /// their owners are attached, so a revert asked for at this point is the one a click would be able to ask for.
    /// </summary>
    private static async Task ReloadAsync(ChangesViewModel review)
    {
        var reloaded = new TaskCompletionSource();
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ChangesViewModel.HasFiles))
            {
                reloaded.TrySetResult();
            }
        }

        review.PropertyChanged += OnChanged;
        try
        {
            review.ToggleWhitespaceCommand.Execute(null);
            await reloaded.Task.WaitAsync(Budget, TestContext.Current.CancellationToken);
        }
        finally
        {
            review.PropertyChanged -= OnChanged;
        }
    }

    // forge-app-ui/R12
    [Fact]
    public Task A_whitespace_only_change_disappears_when_whitespace_is_ignored() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(file, "  one\ntwo\n");
        using var review = await AttachedAsync();
        Assert.Single(review.Files);

        await ReloadAsync(review);

        Assert.True(review.IgnoreWhitespace);
        Assert.Empty(review.Files);
    });

    // forge-app-ui/R12
    [Fact]
    public Task A_real_change_beside_a_reindented_line_keeps_only_the_real_one() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(file, "  one\nTWO\n");
        using var review = await AttachedAsync();
        var both = Assert.Single(review.Files);
        Assert.Equal(2, both.Added);
        Assert.Equal(2, both.Removed);

        await ReloadAsync(review);

        // Only the line that actually changed is left; the reindent is gone with it.
        var only = Assert.Single(review.Files);
        Assert.Equal(1, only.Added);
        Assert.Equal(1, only.Removed);
    });

    // forge-app-ui/R12
    [Fact]
    public Task Reverting_the_whole_file_restores_it_including_the_whitespace() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(file, "  one\nTWO\n");
        using var review = await AttachedAsync();
        await ReloadAsync(review);
        var visible = Assert.Single(review.Files);
        Assert.True(visible.CanRevert, $"revertable={review.FilesRevertable} files={review.Files.Count} status={visible.Diff.Status} msg=[{review.Message}]");

        // The diff on screen has no block for the reindented first line, so reverting by it alone would leave the file dirty:
        // the whole-file action reads the file's own diff again before writing.
        await review.RevertFileAsync(visible);

        Assert.Equal("one\ntwo\n", File.ReadAllText(file));
    });

    // forge-app-ui/R12
    [Fact]
    public async Task The_flag_reaches_git_as_ignore_all_space()
    {
        File.WriteAllText(file, "  one\ntwo\n");

        var ignored = await git.GetDiffAsync(
            repo,
            new GitDiffOptions { IncludeUntracked = true, Paths = ["."], IgnoreWhitespace = true },
            TestContext.Current.CancellationToken);
        var shown = await git.GetDiffAsync(
            repo,
            new GitDiffOptions { IncludeUntracked = true, Paths = ["."] },
            TestContext.Current.CancellationToken);

        Assert.Empty(ignored);
        Assert.Single(shown);
    }
}
