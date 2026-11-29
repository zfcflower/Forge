using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.App.Git;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The dock under the file list, end to end on a real repository: the primary button follows the branch (commit while the
/// tree is dirty), the form opens in place, a commit lands in git, and a discard throws the tree away - with the new file
/// going to the trash, not to nowhere.
/// </summary>
[Collection("forge-app-ui")]
public sealed class GitDockTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-dock-");
    private readonly GitCli git = new();

    public GitDockTests()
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

    private static async Task UntilAsync(GitSyncViewModel sync, Func<bool> done)
    {
        var reached = new TaskCompletionSource();
        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (done())
            {
                reached.TrySetResult();
            }
        }

        sync.PropertyChanged += OnChanged;
        try
        {
            if (!done())
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            sync.PropertyChanged -= OnChanged;
        }
    }

    private GitSyncViewModel NewSync(List<string> trashed) => new(
        git,
        new GitPanelSettings(() => GitPullStrategy.FastForwardOnly, () => TimeSpan.FromSeconds(30)),
        trash: (path, _) =>
        {
            trashed.Add(path);
            File.Delete(path);
            return Task.CompletedTask;
        });

    private static T Find<T>(Window window, string automationId)
        where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == automationId);

    [Fact]
    public Task A_dirty_tree_offers_commit_and_the_commit_lands_in_git() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        var context = new PanelContext("session", repo, null);
        using var sync = NewSync([]);
        using var panel = new FilesPanelViewModel(git, _ => { }, _ => { }, _ => { }, lineCountsFactory: null, gitSync: sync);
        panel.Attach(context);
        sync.Attach(context);
        await UntilAsync(sync, () => sync.HasChanges && !sync.IsBusy);

        var window = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);

        Assert.Equal(GitPrimary.Commit, sync.PrimaryKind);
        var primary = Find<Button>(window, "git-primary");
        Assert.Equal(sync.PrimaryLabel, primary.Content);
        Assert.False(Find<StackPanel>(window, "git-commit-form").IsVisible);

        primary.Command!.Execute(null);
        SharedUi.Settle(window);
        Assert.True(Find<StackPanel>(window, "git-commit-form").IsVisible);
        Assert.False(sync.CommitCommand.CanExecute(null));

        // Ctrl+Enter inside the multi-line box commits; plain Enter stays a new line.
        var box = Find<TextBox>(window, "git-commit-message");
        box.Focus();
        box.Text = "feat: change a";
        Assert.True(sync.CommitCommand.CanExecute(null));
        window.KeyPress(Key.Enter, RawInputModifiers.Control, PhysicalKey.Enter, null);
        await UntilAsync(sync, () => !sync.HasChanges && sync.IsIdle && !sync.IsBusy);

        var log = await git.RunAsync(repo, ["log", "-1", "--format=%s"], TestContext.Current.CancellationToken);
        Assert.Equal("feat: change a", log.StandardOutput.Trim());
        Assert.Equal(string.Empty, (await git.RunAsync(repo, ["status", "--porcelain"], TestContext.Current.CancellationToken)).StandardOutput.Trim());
        window.Close();
    });

    [Fact]
    public Task Discarding_resets_tracked_files_and_sends_new_files_to_the_trash() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "new.txt"), "new");
        var trashed = new List<string>();
        var context = new PanelContext("session", repo, null);
        using var sync = NewSync(trashed);
        sync.Attach(context);
        await UntilAsync(sync, () => sync.ChangedCount == 2 && !sync.IsBusy);

        sync.BeginDiscardCommand.Execute(null);
        Assert.True(sync.IsConfirmingDiscard);
        sync.DiscardCommand.Execute(null);
        await UntilAsync(sync, () => !sync.HasChanges && sync.IsIdle && !sync.IsBusy);

        Assert.Equal("one", File.ReadAllText(Path.Combine(repo, "a.txt")));
        Assert.Equal([Path.Combine(repo, "new.txt")], trashed);
    });

    [Fact]
    public Task Discarding_sends_an_intent_to_add_file_to_the_trash_too() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "added.txt"), "new");
        Run("add", "-N", "added.txt");
        var trashed = new List<string>();
        using var sync = NewSync(trashed);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.ChangedCount == 1 && !sync.IsBusy);

        sync.BeginDiscardCommand.Execute(null);
        sync.DiscardCommand.Execute(null);
        await UntilAsync(sync, () => !sync.HasChanges && sync.IsIdle && !sync.IsBusy);

        Assert.Equal([Path.Combine(repo, "added.txt")], trashed);
    });

    [Fact]
    public Task Unmerged_files_without_a_merge_in_progress_offer_no_commit() => SharedUi.RunAsync(async () =>
    {
        // A conflicted stash pop leaves unmerged entries and no MERGE_HEAD: committing would stage the conflict markers.
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        Run("stash", "push");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "three");
        Run("commit", "-qam", "three");
        await git.RunAsync(repo, ["stash", "pop"], TestContext.Current.CancellationToken);
        using var sync = NewSync([]);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.HasChanges && !sync.IsBusy);

        Assert.Equal(GitPrimary.None, sync.PrimaryKind);
        Assert.False(sync.BeginCommitCommand.CanExecute(null));
        Assert.False(sync.StashCommand.CanExecute(null));
        Assert.False(sync.BeginDiscardCommand.CanExecute(null));
    });

    [Fact]
    public Task An_agent_session_tab_of_the_same_worktree_has_no_dock() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        var root = new PanelContext("session", repo, null);
        using var sync = NewSync([]);
        sync.Attach(root);
        await UntilAsync(sync, () => sync.HasChanges && !sync.IsBusy);
        Assert.True(sync.ShowsDock);
        Assert.True(sync.BeginCommitCommand.CanExecute(null));

        sync.Attach(root with { SessionId = "agent", GitWrites = false });

        Assert.False(sync.ShowsDock);
        Assert.Equal(GitPrimary.None, sync.PrimaryKind);
        Assert.False(sync.BeginCommitCommand.CanExecute(null));

        sync.Attach(root);
        Assert.True(sync.ShowsDock);
        Assert.True(sync.BeginCommitCommand.CanExecute(null));
    });

    [Fact]
    public Task A_branch_with_no_commit_can_commit_but_not_discard() => SharedUi.RunAsync(async () =>
    {
        var fresh = TempDirectories.Create("forge-dock-unborn-");
        try
        {
            var init = await git.RunAsync(fresh, ["init", "-q"], TestContext.Current.CancellationToken);
            Assert.True(init.Success);
            File.WriteAllText(Path.Combine(fresh, "first.txt"), "x");
            using var sync = NewSync([]);
            sync.Attach(new PanelContext("session", fresh, null));
            await UntilAsync(sync, () => sync.HasChanges && !sync.IsBusy);

            Assert.True(sync.BeginCommitCommand.CanExecute(null));
            Assert.False(sync.BeginDiscardCommand.CanExecute(null));
        }
        finally
        {
            TempDirectories.Delete(fresh);
        }
    });
}
