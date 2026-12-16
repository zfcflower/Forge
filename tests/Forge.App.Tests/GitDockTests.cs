using Avalonia;
using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Logging;
using Avalonia.VisualTree;
using Forge.App.Logging;
using Forge.App.Workbench.Controls;
using Forge.App.Git;
using Forge.App.Localization;
using Forge.App.Notifications;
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

    private sealed class RecordingNotifications : INotifications
    {
        public List<(string Title, NotificationLevel Level, string Body, string? Key)> Shown { get; } = [];

        public Task NotifyAsync(NotificationLevel level, LocText title, LocText body, string? key = null, NotificationAction? action = null, CancellationToken ct = default)
        {
            Shown.Add((title.Resolve(), level, body.Resolve(), key));
            return Task.CompletedTask;
        }
    }

    private GitSyncViewModel NewSync(List<string> trashed, string? suggestion = null, INotifications? notifications = null, Forge.Abstractions.ISessionCommitScopeSource? commitScopes = null) => new(
        git,
        new GitPanelSettings(() => GitPullStrategy.FastForwardOnly, () => TimeSpan.FromSeconds(30)),
        notifications: notifications,
        trash: (path, _) =>
        {
            trashed.Add(path);
            File.Delete(path);
            return Task.CompletedTask;
        },
        suggestCommitMessage: _ => Task.FromResult(suggestion),
        commitScopes: commitScopes);

    private static T Find<T>(Window window, string automationId)
        where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == automationId);

    /// <summary>
    /// A published branch in a row built without the <c>gh</c> surface: the 打开 PR row stays in place, disabled, with the one
    /// reason — nothing is asked of anything, and the local git actions stay usable.
    /// </summary>
    [Fact]
    public Task A_row_without_the_gh_surface_disables_the_open_pull_request_row() => SharedUi.RunAsync(async () =>
    {
        var branch = (await git.RunAsync(repo, ["rev-parse", "--abbrev-ref", "HEAD"], TestContext.Current.CancellationToken)).StandardOutput.Trim();
        Run("remote", "add", "origin", "https://example.test/o/r.git");
        Run("update-ref", "refs/remotes/origin/" + branch, "HEAD");
        // The default branch is read from origin/HEAD, so the hint's "no default branch" case cannot shadow the real one.
        Run("symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/" + branch);
        Run("branch", "--set-upstream-to=origin/" + branch);
        using var sync = NewSync([]);

        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.HasUpstream && !sync.IsBusy);

        var compose = sync.ShipActions.Single(row => row.Key == "compose");
        Assert.False(compose.IsEnabled);
        Assert.Equal(GitStrings.GitShipNoPlatform, compose.DisabledReason);
    });

    [Fact]
    public Task A_dirty_tree_offers_commit_and_the_commit_lands_in_git() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        var context = new PanelContext("session", repo, null);
        var toasts = new RecordingNotifications();
        using var sync = NewSync([], notifications: toasts);
        using var panel = new FilesPanelViewModel(git, _ => { }, _ => { }, _ => { }, gitSync: sync);
        panel.Attach(context);
        sync.Attach(context);
        await UntilAsync(sync, () => sync.HasChanges && !sync.IsBusy);

        var window = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);

        Assert.Equal(GitPrimary.Commit, sync.PrimaryKind);
        var primary = Find<Button>(window, "git-primary");
        Assert.Equal(sync.PrimaryText, AutomationProperties.GetName(primary));
        Assert.False(Find<StackPanel>(window, "git-commit-form").IsVisible);

        primary.Command!.Execute(null);
        SharedUi.Settle(window);
        Assert.True(Find<StackPanel>(window, "git-commit-form").IsVisible);
        Assert.False(sync.CommitCommand.CanExecute(null));

        // It is still the one button: now it is the form's submit, and it is the same button that confirms a discard.
        Assert.Same(primary, Find<Button>(window, "git-primary"));
        Assert.Equal(sync.CommitButtonText, AutomationProperties.GetName(primary));
        Assert.Same(sync.CommitCommand, primary.Command);

        // Ctrl+Enter inside the multi-line box commits; plain Enter stays a new line.
        var box = Find<TextBox>(window, "git-commit-message");
        box.Focus();
        box.Text = "feat: change a";
        Assert.True(sync.CommitCommand.CanExecute(null));
        window.KeyPress(Key.Enter, RawInputModifiers.Control, PhysicalKey.Enter, null);
        await UntilAsync(sync, () => !sync.HasChanges && sync.IsIdle && !sync.IsBusy);

        var log = await git.RunAsync(repo, ["log", "-1", "--format=%s"], TestContext.Current.CancellationToken);
        Assert.Equal("feat: change a", log.StandardOutput.Trim());
        Assert.Equal([(NotificationsStrings.NotificationsTitleGitCommittedText().Resolve(), NotificationLevel.Success, "feat: change a", "git-commit:" + repo)], toasts.Shown);
        Assert.Equal(string.Empty, (await git.RunAsync(repo, ["status", "--porcelain"], TestContext.Current.CancellationToken)).StandardOutput.Trim());
        window.Close();
    });

    [Fact]
    public Task Committing_and_pushing_says_both_things_with_their_own_verbs() => SharedUi.RunAsync(async () =>
    {
        // A real remote, so the second half of 提交并推送 has something to do: the push runs *inside* the commit's own
        // command body, so a title read back off the worktree's flag would call it "Git finished".
        var origin = TempDirectories.Create("forge-dock-push-origin-");
        try
        {
            var init = await git.RunAsync(origin, ["init", "--bare", "-q"], TestContext.Current.CancellationToken);
            Assert.True(init.Success, $"git init --bare failed: {init.StandardError}");
            Run("remote", "add", "origin", origin);
            Run("push", "-q", "--set-upstream", "origin", "HEAD");

            File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
            var toasts = new RecordingNotifications();
            using var sync = NewSync([], suggestion: "feat: change a", notifications: toasts);
            sync.Attach(new PanelContext("session", repo, null));
            await UntilAsync(sync, () => sync.HasChanges && !sync.IsBusy);

            sync.BeginCommitCommand.Execute(null);
            await UntilAsync(sync, () => sync.IsComposing && !sync.IsBusy);
            sync.CommitMessage = "feat: change a";
            Assert.True(sync.CommitAndPushCommand.CanExecute(null));
            sync.CommitAndPushCommand.Execute(null);
            await UntilAsync(sync, () => toasts.Shown.Count == 2 && !sync.IsBusy);

            // Two records, each titled by what actually ran: the commit by its subject, the push by its verb.
            Assert.Equal(2, toasts.Shown.Count);
            Assert.Equal(NotificationsStrings.NotificationsTitleGitCommittedText().Resolve(), toasts.Shown[0].Title);
            Assert.Equal("feat: change a", toasts.Shown[0].Body);
            Assert.Equal(NotificationsStrings.NotificationsTitleGitPushedText().Resolve(), toasts.Shown[1].Title);
            Assert.NotEmpty(toasts.Shown[1].Body);
        }
        finally
        {
            TempDirectories.Delete(origin);
        }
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

        // Neither half of the writes: the branch stays the root's and this tab may not commit either (a model-spawned
        // child's tab). The commit half now lives on GitCommits, so GitWrites = false alone keeps the commit form.
        sync.Attach(root with { SessionId = "agent", GitWrites = false, GitCommits = false });

        Assert.False(sync.ShowsDock);
        Assert.Equal(GitPrimary.None, sync.PrimaryKind);
        Assert.False(sync.BeginCommitCommand.CanExecute(null));

        sync.Attach(root);
        // The root's own scope is resolved again on attach: its change list comes back with that read.
        await UntilAsync(sync, () => sync.ShowsDock && !sync.IsBusy);
        Assert.True(sync.BeginCommitCommand.CanExecute(null));
    });

    // forge-core-sessions/R3
    [Fact]
    public Task An_agent_tab_with_commit_rights_offers_the_commit_form_but_no_remote_writes() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        using var sync = NewSync([], commitScopes: new FixedCommitScopes(Forge.Abstractions.SessionCommitScope.Own(repo, ["a.txt"])));
        sync.Attach(new PanelContext("agent", repo, null) { GitWrites = false, GitCommits = true });
        await UntilAsync(sync, () => sync.HasChanges && !sync.IsBusy);

        // The commit form is offered for the session's own paths ...
        Assert.True(sync.ShowsDock);
        Assert.Equal(GitPrimary.Commit, sync.PrimaryKind);
        Assert.True(sync.BeginCommitCommand.CanExecute(null));
        // ... while the branch and the remote stay the root's: no write actions, no push.
        Assert.False(sync.ShowsWriteActions);
        Assert.False(sync.PushCommand.CanExecute(null));

        // The other session's change alone is not this tab's change: with its own paths clean the dock goes away.
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "another session's work");
        sync.NotifyWorkingTreeChanged();
        await UntilAsync(sync, () => !sync.HasChanges && !sync.IsBusy);

        Assert.False(sync.ShowsDock);
        Assert.False(sync.BeginCommitCommand.CanExecute(null));
    });

    // forge-core-sessions/R3
    [Fact]
    public Task The_root_tab_commits_only_the_paths_its_own_turns_changed() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "another session's work");
        var toasts = new RecordingNotifications();
        using var sync = NewSync([], notifications: toasts, commitScopes: new FixedCommitScopes(Forge.Abstractions.SessionCommitScope.Own(repo, ["a.txt"])));
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.HasChanges && !sync.IsBusy);

        // The dock counts the session's own paths, not the worktree: b.txt belongs to whoever else wrote it.
        Assert.Equal(1, sync.ChangedCount);

        sync.BeginCommitCommand.Execute(null);
        await UntilAsync(sync, () => sync.IsComposing && !sync.IsBusy);
        sync.CommitMessage = "feat: only mine";
        sync.CommitCommand.Execute(null);
        await UntilAsync(sync, () => toasts.Shown.Count == 1 && !sync.IsBusy);

        var log = await git.RunAsync(repo, ["log", "-1", "--format=%s"], TestContext.Current.CancellationToken);
        Assert.Equal("feat: only mine", log.StandardOutput.Trim());
        var status = await git.RunAsync(repo, ["status", "--porcelain"], TestContext.Current.CancellationToken);
        Assert.Equal("?? b.txt", status.StandardOutput.Trim());
    });

    // forge-core-sessions/R3
    [Fact]
    public Task The_root_tab_discards_only_the_paths_its_own_turns_changed() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "another session's work");
        var trashed = new List<string>();
        using var sync = NewSync(trashed, commitScopes: new FixedCommitScopes(Forge.Abstractions.SessionCommitScope.Own(repo, ["a.txt"])));
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => !sync.IsBusy);
        Assert.Equal(1, sync.ChangedCount);

        sync.BeginDiscardCommand.Execute(null);
        sync.DiscardCommand.Execute(null);
        await UntilAsync(sync, () => sync.IsIdle && !sync.IsBusy);

        Assert.Equal("one", File.ReadAllText(Path.Combine(repo, "a.txt")));
        Assert.Equal("another session's work", File.ReadAllText(Path.Combine(repo, "b.txt")));
        Assert.Empty(trashed);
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

    [Fact]
    public Task The_commit_form_starts_with_the_suggested_subject_but_never_over_what_was_typed() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        using var sync = NewSync([], suggestion: "feat: audit log view");
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.HasChanges && !sync.IsBusy);

        sync.BeginCommitCommand.Execute(null);
        await UntilAsync(sync, () => sync.CommitMessage.Length > 0);
        Assert.Equal("feat: audit log view", sync.CommitMessage);

        sync.CancelDockCommand.Execute(null);
        sync.CommitMessage = "typed by hand";
        sync.BeginCommitCommand.Execute(null);
        Assert.Equal("typed by hand", sync.CommitMessage);
    });

    [Fact]
    public Task Committing_picked_files_leaves_the_others_dirty() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");
        using var sync = NewSync([]);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.ChangedCount == 2 && !sync.IsBusy);

        sync.SetPicked(["b.txt"]);
        Assert.True(sync.IsPartial);
        sync.BeginCommitCommand.Execute(null);
        sync.CommitMessage = "feat: only b";
        sync.CommitCommand.Execute(null);
        await UntilAsync(sync, () => sync.ChangedCount == 1 && sync.IsIdle && !sync.IsBusy);

        var show = await git.RunAsync(repo, ["show", "--name-only", "--format=", "HEAD"], TestContext.Current.CancellationToken);
        Assert.Equal("b.txt", show.StandardOutput.Trim());
        Assert.Equal(" M a.txt", (await git.RunAsync(repo, ["status", "--porcelain"], TestContext.Current.CancellationToken)).StandardOutput.TrimEnd());
    });

    [Fact]
    public Task Discarding_picked_files_leaves_the_others_alone() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");
        var trashed = new List<string>();
        using var sync = NewSync(trashed);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.ChangedCount == 2 && !sync.IsBusy);

        sync.SetPicked(["a.txt"]);
        sync.BeginDiscardCommand.Execute(null);
        sync.DiscardCommand.Execute(null);
        await UntilAsync(sync, () => sync.ChangedCount == 1 && sync.IsIdle && !sync.IsBusy);

        Assert.Equal("one", File.ReadAllText(Path.Combine(repo, "a.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(repo, "b.txt")));
        Assert.Empty(trashed);
    });

    [Fact]
    public Task A_pick_that_is_no_longer_dirty_offers_nothing_instead_of_widening_to_everything() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");
        using var sync = NewSync([]);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.ChangedCount == 2 && !sync.IsBusy);
        sync.SetPicked(["a.txt"]);

        File.WriteAllText(Path.Combine(repo, "a.txt"), "one");
        sync.NotifyWorkingTreeChanged();
        await UntilAsync(sync, () => sync.ChangedCount == 1 && !sync.IsBusy);

        Assert.Equal(0, sync.ScopeCount);
        Assert.False(sync.BeginCommitCommand.CanExecute(null));
        Assert.False(sync.BeginDiscardCommand.CanExecute(null));
        Assert.False(sync.StashCommand.CanExecute(null));
    });

    /// <summary>
    /// forge-app 「已改动徽标」: the file panel hands the dock the status it read for a tick, and that read can have begun
    /// before a write of the dock's own; taken as is, it would put the discarded change back on the dock.
    /// </summary>
    [Fact]
    public Task A_status_read_from_before_a_discard_does_not_bring_the_change_back() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        using var sync = NewSync([]);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.ChangedCount == 1 && !sync.IsBusy);
        var before = await WorkingTreeStatus.ReadAsync(git, repo, TestContext.Current.CancellationToken);

        sync.BeginDiscardCommand.Execute(null);
        sync.DiscardCommand.Execute(null);
        await UntilAsync(sync, () => !sync.HasChanges && sync.IsIdle && !sync.IsBusy);
        sync.NotifyWorkingTreeChanged(before);

        Assert.Equal("a.txt", Assert.Single(before!.Entries).Path);
        Assert.False(sync.HasChanges);
    });

    [Fact]
    public Task An_open_discard_confirmation_keeps_the_scope_it_was_opened_with() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");
        var trashed = new List<string>();
        using var sync = NewSync(trashed);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.ChangedCount == 2 && !sync.IsBusy);
        sync.SetPicked(["a.txt"]);
        sync.BeginDiscardCommand.Execute(null);

        // The picked file is reverted behind the confirmation's back: confirming must not turn into "discard everything".
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one");
        sync.NotifyWorkingTreeChanged();
        await UntilAsync(sync, () => sync.ChangedCount == 1 && !sync.IsBusy);
        sync.DiscardCommand.Execute(null);
        await UntilAsync(sync, () => sync.IsIdle && !sync.IsBusy);

        Assert.Equal("new", File.ReadAllText(Path.Combine(repo, "b.txt")));
        Assert.Empty(trashed);
    });

    [Fact]
    public Task Picking_in_the_tree_of_a_subdirectory_session_scopes_the_dock_to_that_file() => SharedUi.RunAsync(async () =>
    {
        // The repository root has a modified README.md of its own; the session lives in docs/ and picks its new README.md.
        File.WriteAllText(Path.Combine(repo, "README.md"), "root");
        Run("add", "README.md");
        Run("commit", "-q", "-m", "readme");
        File.WriteAllText(Path.Combine(repo, "README.md"), "root edited");
        var docs = Path.Combine(repo, "docs");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "README.md"), "docs new");
        var context = new PanelContext("session", docs, null);
        var trashed = new List<string>();
        using var sync = NewSync(trashed);
        var review = new ChangesViewModel(git, new FakeTurnCheckpointStore());
        using var panel = new FilesPanelViewModel(git, _ => { }, _ => { }, _ => { }, changeReview: review, gitSync: sync);
        sync.Attach(context);
        review.Attach(context);
        await review.LoadAsync(TestContext.Current.CancellationToken);
        await UntilAsync(sync, () => sync.ChangedCount == 2 && !sync.IsBusy);

        var row = panel.ChangedRows.Single(candidate => candidate.Name == "README.md");
        Assert.Equal("A", row.StatusLetter);
        panel.ChangedTreeForPicking.Toggle(row);
        Assert.True(sync.IsPartial);
        Assert.Equal(1, sync.ScopeCount);

        sync.BeginDiscardCommand.Execute(null);
        sync.DiscardCommand.Execute(null);
        await UntilAsync(sync, () => sync.IsIdle && !sync.IsBusy);

        Assert.Equal([Path.Combine(repo, "docs", "README.md")], trashed);
        Assert.Equal("root edited", File.ReadAllText(Path.Combine(repo, "README.md")));
    });

    [Fact]
    public Task Committing_a_picked_rename_takes_both_sides_and_leaves_the_other_file_dirty() => SharedUi.RunAsync(async () =>
    {
        Run("mv", "a.txt", "c.txt");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");
        using var sync = NewSync([]);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.ChangedCount == 2 && !sync.IsBusy);

        sync.SetPicked(["c.txt"]);
        Assert.False(sync.StashCommand.CanExecute(null));
        sync.BeginCommitCommand.Execute(null);
        sync.CommitMessage = "rename a to c";
        sync.CommitCommand.Execute(null);
        await UntilAsync(sync, () => sync.ChangedCount == 1 && sync.IsIdle && !sync.IsBusy);

        var show = await git.RunAsync(repo, ["show", "--name-status", "--format=", "-M", "HEAD"], TestContext.Current.CancellationToken);
        Assert.Single(show.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("R", show.StandardOutput.Trim(), StringComparison.Ordinal);
        Assert.Equal("?? b.txt", (await git.RunAsync(repo, ["status", "--porcelain"], TestContext.Current.CancellationToken)).StandardOutput.Trim());
    });

    [Fact]
    public Task Discarding_a_picked_rename_brings_the_old_file_back_and_trashes_the_new_name() => SharedUi.RunAsync(async () =>
    {
        Run("mv", "a.txt", "c.txt");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");
        var trashed = new List<string>();
        using var sync = NewSync(trashed);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.ChangedCount == 2 && !sync.IsBusy);

        sync.SetPicked(["c.txt"]);
        sync.BeginDiscardCommand.Execute(null);
        sync.DiscardCommand.Execute(null);
        await UntilAsync(sync, () => sync.ChangedCount == 1 && sync.IsIdle && !sync.IsBusy);

        Assert.Equal("one", File.ReadAllText(Path.Combine(repo, "a.txt")));
        Assert.Equal([Path.Combine(repo, "c.txt")], trashed);
        Assert.Equal("new", File.ReadAllText(Path.Combine(repo, "b.txt")));
    });

    [Fact]
    public Task A_viewed_file_shows_the_eye_at_the_start_of_its_row_and_the_menu_picks_by_it() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        File.WriteAllText(Path.Combine(repo, "docs", "x.md"), "doc");
        var context = new PanelContext("session", repo, null);
        using var sync = NewSync([]);
        var review = new ChangesViewModel(git, new FakeTurnCheckpointStore());
        using var panel = new FilesPanelViewModel(git, _ => { }, _ => { }, _ => { }, changeReview: review, gitSync: sync);
        sync.Attach(context);
        review.Attach(context);
        await review.LoadAsync(TestContext.Current.CancellationToken);
        await UntilAsync(sync, () => sync.ChangedCount == 3 && !sync.IsBusy);
        panel.SelectedTab = 1;

        var window = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);
        IEnumerable<FluentIcon> Eyes() => window.GetVisualDescendants().OfType<FluentIcon>()
            .Where(icon => icon.Classes.Contains("viewed-eye") && icon.IsEffectivelyVisible);
        Assert.Empty(Eyes());

        review.Files.Single(file => file.Path == "a.txt").IsViewed = true;
        SharedUi.Settle(window);

        // Exactly one eye, on the file: the folder row has no file behind it and must not draw one in its chevron slot.
        Assert.Contains(panel.ChangedRows, row => row.IsDirectory);
        Assert.Single(Eyes());

        panel.ChangedTreeForPicking.PickViewed(viewed: true);
        Assert.Equal(["a.txt"], panel.ChangedTreeForPicking.Picked);
        Assert.Equal(1, sync.ScopeCount);
        window.Close();
    });

    [Fact]
    public Task A_folder_row_draws_its_eye_slot_without_a_binding_warning() => SharedUi.RunAsync(async () =>
    {
        // The eye only ever belongs to a file, and a folder row has none: reaching it through the row's null File produced one
        // binding warning per folder row per render - over a thousand lines a day - while the eye itself stayed hidden by its
        // fallback, so nothing looked wrong. (forge-app-ui)
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        File.WriteAllText(Path.Combine(repo, "docs", "x.md"), "doc");
        var context = new PanelContext("session", repo, null);
        using var sync = NewSync([]);
        var review = new ChangesViewModel(git, new FakeTurnCheckpointStore());
        using var panel = new FilesPanelViewModel(git, _ => { }, _ => { }, _ => { }, changeReview: review, gitSync: sync);
        sync.Attach(context);
        review.Attach(context);
        await review.LoadAsync(TestContext.Current.CancellationToken);
        await UntilAsync(sync, () => sync.HasChanges && sync.IsIdle && !sync.IsBusy);
        panel.SelectedTab = 1;

        var warnings = new WarningLog();
        var previous = Logger.Sink;
        Logger.Sink = warnings;
        try
        {
            var window = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
            window.Show();
            SharedUi.Settle(window);

            Assert.Contains(panel.ChangedRows, static row => row.IsDirectory);
            Assert.DoesNotContain(warnings.Lines, static line => line.Contains("IsViewed", StringComparison.Ordinal));
            window.Close();
        }
        finally
        {
            Logger.Sink = previous;
        }
    });

    [Fact]
    public Task A_reused_old_name_is_not_swept_up_with_the_renamed_file() => SharedUi.RunAsync(async () =>
    {
        Run("mv", "a.txt", "c.txt");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "fresh");
        var trashed = new List<string>();
        using var sync = NewSync(trashed);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.ChangedCount == 2 && !sync.IsBusy);

        // Only the rename is picked: the new file that took the old name is another file and keeps its content.
        sync.SetPicked(["c.txt"]);
        sync.BeginDiscardCommand.Execute(null);
        sync.DiscardCommand.Execute(null);
        await UntilAsync(sync, () => sync.IsIdle && !sync.IsBusy);

        Assert.Equal("fresh", File.ReadAllText(Path.Combine(repo, "a.txt")));
        Assert.Equal([Path.Combine(repo, "c.txt")], trashed);
    });

    [Fact]
    public Task The_counts_and_status_letter_sit_at_the_right_edge_of_the_row_not_after_the_name() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        var context = new PanelContext("session", repo, null);
        using var sync = NewSync([]);
        var review = new ChangesViewModel(git, new FakeTurnCheckpointStore());
        using var panel = new FilesPanelViewModel(git, _ => { }, _ => { }, _ => { }, changeReview: review, gitSync: sync);
        sync.Attach(context);
        review.Attach(context);
        await review.LoadAsync(TestContext.Current.CancellationToken);
        await UntilAsync(sync, () => sync.ChangedCount == 1 && !sync.IsBusy);
        panel.SelectedTab = 1;

        var window = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);

        var status = window.GetVisualDescendants().OfType<TextBlock>().Single(text => AutomationProperties.GetAutomationId(text) == "changed-status");
        var right = status.TranslatePoint(new Point(status.Bounds.Width, 0), window)!.Value.X;
        Assert.True(right > window.Width - 30, $"the status letter ends at {right}, far from the row's right edge ({window.Width})");
        window.Close();
    });

    [Fact]
    public Task The_idle_dock_button_wears_the_tinted_disabled_look() => SharedUi.RunAsync(async () =>
    {
        // A clean tree with no remote: there is nothing to do, so the button is disabled.
        var context = new PanelContext("session", repo, null);
        using var sync = NewSync([]);
        using var panel = new FilesPanelViewModel(git, _ => { }, _ => { }, _ => { }, gitSync: sync);
        sync.Attach(context);
        await UntilAsync(sync, () => sync.HasRepository && !sync.IsBusy);

        var window = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);

        // The SPEC's one disabled form: 45 % over the tinted tier's own fill, border and ink - not a white face with grey
        // type, which read as a second (disabled-grey) tier invented for this one button.
        var main = Find<Button>(window, "git-primary");
        Assert.False(main.IsEnabled);
        Assert.Equal(0.45d, main.Opacity);
        var face = main.GetVisualDescendants().OfType<ContentPresenter>().First(presenter => presenter.Name == "PART_Face");
        Assert.Equal(Color(Resource("BrandTintBrush")), Color(face.Background));
        Assert.Equal(Color(Resource("BrandInteractiveBrush")), Color(face.BorderBrush));

        // What is actually drawn: the label text keeps the tier's ink, at the same 45 % as the face.
        var label = main.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == sync.PrimaryText);
        Assert.Equal(Color(Resource("BrandActionBrush")), Color(label.Foreground));

        // The caret still opens its menu, so it stays enabled; it wears the same faded look, so one split button never
        // reads as half disabled.
        var caret = Find<Button>(window, "git-ship-target");
        Assert.True(caret.IsEnabled);
        Assert.Equal(0.45d, caret.Opacity);
        Assert.Equal(Color(Resource("BrandActionBrush")), Color(caret.GetVisualDescendants().OfType<FluentIcon>().Single().Foreground));

        // The row's verbs above the dock have no fill of their own, so a disabled one stays bare instead of turning into
        // the disabled-grey box Fluent would paint over the presenter.
        var push = Find<Button>(window, "git-push");
        push.IsEnabled = false;
        SharedUi.Settle(window);
        Assert.False(push.IsEnabled);
        Assert.Equal(0.45d, push.Opacity);
        var pushFace = push.GetVisualDescendants().OfType<ContentPresenter>().First(presenter => presenter.Name is "PART_Face" or "PART_ContentPresenter");
        Assert.Equal(Color(Brushes.Transparent), Color(pushFace.Background));
        window.Close();
    });

    [Fact]
    public Task Every_fetch_outcome_goes_to_a_toast_and_the_row_keeps_no_text() => SharedUi.RunAsync(async () =>
    {
        // A real remote for the first fetch: the outcome is git's own sentence ("Fetched every remote and pruned deleted
        // branches."), which used to be printed inside the 28 px branch row.
        var origin = TempDirectories.Create("forge-dock-origin-");
        try
        {
            var init = await git.RunAsync(origin, ["init", "--bare", "-q"], TestContext.Current.CancellationToken);
            Assert.True(init.Success, $"git init --bare failed: {init.StandardError}");
            Run("remote", "add", "origin", origin);
            Run("push", "-q", "--set-upstream", "origin", "HEAD");

            var toasts = new RecordingNotifications();
            using var sync = NewSync([], notifications: toasts);
            sync.Attach(new PanelContext("session", repo, null));
            await UntilAsync(sync, () => sync.FetchCommand.CanExecute(null));

            sync.FetchCommand.Execute(null);
            await UntilAsync(sync, () => toasts.Shown.Count > 0 && !sync.IsBusy);

            // A success is a success toast, titled by the verb that finished, and its body is what git said.
            var fetched = Assert.Single(toasts.Shown);
            Assert.Equal(NotificationLevel.Success, fetched.Level);
            Assert.Equal(NotificationsStrings.NotificationsTitleGitFetchedText().Resolve(), fetched.Title);
            Assert.Contains("Fetched", fetched.Body, StringComparison.Ordinal);

            // The same verb against a remote that is not there: git's own words go to the notification center as an error that
            // stays until the user closes it, keyed by the worktree so retries count onto one card.
            Run("remote", "set-url", "origin", Path.Combine(repo, "not-a-repository"));
            sync.FetchCommand.Execute(null);
            await UntilAsync(sync, () => toasts.Shown.Count > 1 && !sync.IsBusy);

            var failed = toasts.Shown[^1];
            Assert.Equal(NotificationLevel.Error, failed.Level);
            Assert.Equal(NotificationsStrings.NotificationsTitleGitOperationFailedText().Resolve(), failed.Title);
            Assert.Equal("git-op:" + repo, failed.Key);

            // The body is the explanation first, git's own words second: the hint names the cause (here: no such remote, or
            // an unclassified failure) so the toast says something even when stderr is a wall of text.
            Assert.True(
                failed.Body.StartsWith(GitStrings.GitHintRemoteNotFound + "\n", StringComparison.Ordinal) ||
                failed.Body.StartsWith(GitStrings.GitHintUnclassified + "\n", StringComparison.Ordinal),
                failed.Body);
            Assert.Contains("fatal", failed.Body);
        }
        finally
        {
            TempDirectories.Delete(origin);
        }
    });

    [Fact]
    public Task An_unpublished_branch_counts_what_it_holds_beyond_the_default_branch() => SharedUi.RunAsync(async () =>
    {
        // A session branch with no upstream and one commit of its own: nothing has been published, and the commit is not on
        // main, so it is a pending push all the same. `↑n` and the readout take the distance from the default branch until
        // the first push -u gives the branch an upstream to count against.
        Run("branch", "-m", "main");
        Run("checkout", "-q", "-b", "work");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        Run("commit", "-qam", "two");
        Run("remote", "add", "origin", Path.Combine(repo, "not-fetched.git"));

        using var sync = NewSync([]);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.HasRepository && sync.Ahead == 1 && !sync.IsBusy);

        Assert.False(sync.HasUpstream);
        Assert.True(sync.HasAhead);
        Assert.Equal("1", sync.AheadText);
        Assert.Equal(GitStrings.GitShipRemoteToPush(1), sync.RemoteStateText);
        Assert.Equal(GitPrimary.Push, sync.PrimaryKind);
        Assert.Equal(GitStrings.GitShipPublish, sync.PrimaryLabel);
        Assert.True(sync.ShipActions.Single(row => row.Key == "push").IsEnabled);

        // The first push sets no upstream yet: the branch row's command stays available either way, the count is information.
        Assert.True(sync.PushCommand.CanExecute(null));
    });

    [Fact]
    public Task A_branch_with_nothing_beyond_the_default_offers_no_publish_action() => SharedUi.RunAsync(async () =>
    {
        // Fresh branch at main with a remote: there is nothing to publish, so the dock has no verb (it writes the readout and
        // greys out) and the caret's publish row says why - it is not offered as an action that would only say "up to date".
        Run("branch", "-m", "main");
        Run("checkout", "-q", "-b", "work");
        Run("remote", "add", "origin", Path.Combine(repo, "not-fetched.git"));

        using var sync = NewSync([]);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.HasRepository && !sync.IsBusy);

        Assert.False(sync.HasUpstream);
        Assert.Equal(0, sync.Ahead);
        Assert.False(sync.HasAhead);
        Assert.Equal(GitStrings.GitShipRemoteNotPublished, sync.RemoteStateText);
        Assert.Equal(GitPrimary.None, sync.PrimaryKind);
        Assert.False(sync.HasPrimary);
        Assert.Equal(GitStrings.GitShipRemoteNotPublished, sync.PrimaryText);
        Assert.False(sync.ShipActions.Single(row => row.Key == "push").IsEnabled);
        Assert.True(sync.PushCommand.CanExecute(null));
    });

    private static IBrush? Resource(string key)
    {
        var app = Application.Current!;
        return app.TryFindResource(key, app.ActualThemeVariant, out var found) ? found as IBrush : null;
    }

    private static Avalonia.Media.Color? Color(IBrush? brush) => (brush as ISolidColorBrush)?.Color;

    [Fact]
    public Task The_caret_menu_keeps_the_content_it_opened_with_while_a_choice_changes_the_dock() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        using var sync = NewSync([]);
        sync.Attach(new PanelContext("session", repo, null));
        await UntilAsync(sync, () => sync.HasChanges && !sync.IsBusy);
        sync.BeginCommitCommand.Execute(null);

        sync.FreezeMenu();
        Assert.True(sync.MenuIsComposing);

        // "取消" returns the dock to idle at once; the open menu must not turn into the idle list on its way out.
        sync.CancelDockCommand.Execute(null);
        Assert.True(sync.IsIdle);
        Assert.True(sync.MenuIsComposing);
        Assert.False(sync.MenuIsIdle);

        sync.FreezeMenu();
        Assert.True(sync.MenuIsIdle);
    });

    /// <summary>Keeps Avalonia's warnings as the app's own sink would word them, so a case can assert on what reached the log.</summary>
    private sealed class WarningLog : ILogSink
    {
        public List<string> Lines { get; } = [];

        public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning;

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
            => Log(level, area, source, messageTemplate, []);

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            if (level >= LogEventLevel.Warning)
            {
                Lines.Add(area + ": " + AvaloniaLogSink.Render(messageTemplate, propertyValues));
            }
        }
    }
}
