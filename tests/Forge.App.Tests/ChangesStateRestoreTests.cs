using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Workbench;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What the changes panel comes back to in a worktree it has been in before (<c>forge-app-ui/R11</c>): the comparison base the
/// reader picked and the range they were looking at. The base is a branch, the range carries whatever it needs to be rebuilt —
/// a commit's own identity, or the session a turn number belongs to.
/// </summary>
public sealed class ChangesStateRestoreTests : IDisposable
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    private readonly string repo = TempDirectories.Create("forge-changes-state-");
    private readonly GitCli git = new();
    private readonly RecordingUiState ui = new();

    public ChangesStateRestoreTests()
    {
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\n");
        Run("add", "-A");
        Run("commit", "-q", "-m", "one");
        Run("branch", "-m", "main");
        Run("checkout", "-q", "-b", "work");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\ntwo\n");
        Run("add", "-A");
        Run("commit", "-q", "-m", "two");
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

    private ChangesViewModel NewReview() => new(
        git,
        new FakeTurnCheckpointStore(),
        openFile: null,
        notifications: null,
        states: new ChangesStateStore(ui));

    private static Task<T> Bounded<T>(Task<T> signal) => signal.WaitAsync(Budget, TestContext.Current.CancellationToken);

    private static Task Bounded(Task signal) => signal.WaitAsync(Budget, TestContext.Current.CancellationToken);

    // forge-app-ui/R11
    [Fact]
    public async Task The_base_and_the_range_come_back_in_the_worktree_they_were_left_in()
    {
        // An uncommitted file makes the untouched default 「未提交改动」: the scope in the saved state is what puts 「全部改动」 back.
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");
        ui.Entries[ChangesStateStore.KeyOf(repo)] = (
            ChangesState.CurrentVersion,
            "{\"version\":2,\"base\":\"refs/heads/main\",\"scope\":\"all\"}");

        using var review = NewReview();
        var restored = new TaskCompletionSource();
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // Settled means both halves are in place: the scope, and the base the saved state named. Waiting for the scope alone
            // reads the base while the branch read it needs may still be in flight.
            if (review.SelectedScope == ChangeScope.All && review.SelectedBranch is not null)
            {
                restored.TrySetResult();
            }
        }

        review.PropertyChanged += OnChanged;
        try
        {
            review.Attach(new PanelContext("session", repo, null));
            await Bounded(restored.Task);
        }
        finally
        {
            review.PropertyChanged -= OnChanged;
        }

        Assert.Equal(ChangeScope.All, review.SelectedScope);
        Assert.Equal("refs/heads/main", review.SelectedBranch?.RefName);

        // The scope the restore selected reads its files off the base that came back with it: the committed change only —
        // the uncommitted b.txt belongs to 「未提交改动」, which is what the panel would have shown without the state.
        var loaded = new TaskCompletionSource();
        void OnFiles(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            // A replaced list raises once per replacement: the one to wait for is the read that has files in it.
            if (review.Files.Count > 0)
            {
                loaded.TrySetResult();
            }
        }
        review.Files.CollectionChanged += OnFiles;
        try
        {
            await Bounded(loaded.Task);
        }
        finally
        {
            review.Files.CollectionChanged -= OnFiles;
        }

        Assert.Equal("a.txt", Assert.Single(review.Files).Path);
    }

    // forge-app-ui/R11
    [Fact]
    public void A_saved_state_only_fills_an_untouched_document()
    {
        // Nothing chosen: the state may fill the panel in, whichever of the two defaults the tree put the document on.
        Assert.True(ChangesViewModel.MayApplyState(readerMoved: false, ChangeScope.Uncommitted, commit: null));
        Assert.True(ChangesViewModel.MayApplyState(readerMoved: false, ChangeScope.All, commit: null));

        // A range, a commit or a base the reader picked while the state was being read is theirs to keep - each of the three
        // alone is enough to refuse.
        Assert.False(ChangesViewModel.MayApplyState(readerMoved: true, ChangeScope.Uncommitted, commit: null));
        Assert.False(ChangesViewModel.MayApplyState(readerMoved: true, ChangeScope.All, commit: null));

        var chosen = new CommitChoiceViewModel(
            new GitCommitInfo("abc1234", "abc1234", "two", DateTimeOffset.UnixEpoch, []),
            _ => { });
        Assert.False(ChangesViewModel.MayApplyState(readerMoved: false, ChangeScope.Uncommitted, chosen));
    }

    // forge-app-ui/R11
    [Fact]
    public async Task A_turn_range_is_only_restored_for_the_session_that_recorded_it()
    {
        ui.Entries[ChangesStateStore.KeyOf(repo)] = (
            ChangesState.CurrentVersion,
            "{\"version\":2,\"scope\":\"turn\",\"turnSession\":\"another-session\",\"turn\":3}");

        using var review = NewReview();
        review.Attach(new PanelContext("session", repo, null));
        await review.LoadAsync(TestContext.Current.CancellationToken);

        // A turn number belongs to a session: another session's turn is not a range this document can show, so the panel
        // stays on its own default — the branch's committed changes across a clean tree.
        Assert.Equal(ChangeScope.All, review.SelectedScope);
    }

    // forge-app-ui/R11
    [Fact]
    public async Task Changing_the_range_remembers_it_for_the_next_open()
    {
        using var review = NewReview();
        review.Attach(new PanelContext("session", repo, null));
        await review.LoadAsync(TestContext.Current.CancellationToken);

        var saved = ui.NextWrite();
        review.UncommittedCommand.Execute(null);
        var written = await Bounded(saved);

        Assert.Equal(ChangesStateStore.KeyOf(repo), written.Key);
        Assert.Equal(ChangesState.ScopeUncommitted, written.State?.Scope);
    }

    // forge-app-ui/R11
    [Fact]
    public async Task Choosing_the_scope_already_shown_saves_it_as_the_readers_choice()
    {
        using var review = NewReview();
        review.Attach(new PanelContext("session", repo, null));
        await review.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ChangeScope.All, review.SelectedScope);

        // The clean tree put the panel on 「全部改动」 by itself; clicking that same entry is still the reader's
        // choice and has to be recorded, or a restart after the tree turns dirty takes the range back.
        var saved = ui.NextWrite();
        review.AllChangesCommand.Execute(null);
        var written = await Bounded(saved);

        Assert.Equal(ChangesState.ScopeAll, written.State?.Scope);
    }

    [Fact]
    public async Task The_default_range_falls_back_to_the_branch_changes_once_the_tree_is_clean()
    {
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");
        using var review = NewReview();
        review.Attach(new PanelContext("session", repo, null));
        await review.LoadAsync(TestContext.Current.CancellationToken);

        // Anything uncommitted: the panel opens on the uncommitted list, as the dock beside it commits from.
        Assert.Equal(ChangeScope.Uncommitted, review.SelectedScope);
        Assert.Equal("b.txt", Assert.Single(review.Files).Path);

        // Committed - the watcher tick reads the tree again: the changed-files list does not go empty. The default falls
        // back to the branch's committed changes against the compare base, which now hold both files.
        Run("add", "-A");
        Run("commit", "-q", "-m", "three");
        await review.RefreshFromFileSystemChangeAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal(ChangeScope.All, review.SelectedScope);
        Assert.Equal(["a.txt", "b.txt"], review.Files.Select(static file => file.Path).Order(StringComparer.Ordinal));

        // Edited again: the tree has uncommitted work, so the default comes back to it without the reader switching.
        File.WriteAllText(Path.Combine(repo, "c.txt"), "again");
        await review.RefreshFromFileSystemChangeAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal(ChangeScope.Uncommitted, review.SelectedScope);
        Assert.Equal("c.txt", Assert.Single(review.Files).Path);
    }

    [Fact]
    public async Task A_range_the_reader_chose_is_not_moved_by_the_clean_tree_default()
    {
        using var review = NewReview();
        review.Attach(new PanelContext("session", repo, null));
        await review.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ChangeScope.All, review.SelectedScope);

        // Chosen by hand: a clean tree no longer switches it, and the commit the watcher sees does not bring the default back.
        review.UncommittedCommand.Execute(null);
        await review.LoadAsync(TestContext.Current.CancellationToken);
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");
        Run("add", "-A");
        Run("commit", "-q", "-m", "three");
        await review.RefreshFromFileSystemChangeAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal(ChangeScope.Uncommitted, review.SelectedScope);
        Assert.Empty(review.Files);
    }

    /// <summary>A <c>ui_state</c> table held in memory, one entry per key, with a signal for what gets written.</summary>
    private sealed class RecordingUiState : IUiStateStore
    {
        private readonly List<(TaskCompletionSource<Stored> Signal, int After)> waits = [];

        public sealed record Stored(string Key, ChangesState? State);

        public Dictionary<string, (int Version, string Json)> Entries { get; } = new(StringComparer.Ordinal);

        public List<(string Key, int Version, string Json)> Writes { get; } = [];

        /// <summary>A signal for the next write, regardless of key.</summary>
        public Task<Stored> NextWrite()
        {
            var signal = new TaskCompletionSource<Stored>(TaskCreationOptions.RunContinuationsAsynchronously);
            waits.Add((signal, Writes.Count));
            return signal.Task;
        }

        public Task<UiStateEntry?> GetAsync(string key, CancellationToken ct) =>
            Task.FromResult(Entries.TryGetValue(key, out var entry)
                ? new UiStateEntry(key, entry.Version, entry.Json, DateTimeOffset.UnixEpoch)
                : null);

        public Task PutAsync(string key, int version, string json, CancellationToken ct)
        {
            Entries[key] = (version, json);
            Writes.Add((key, version, json));
            foreach (var (signal, after) in waits.Where(wait => Writes.Count > wait.After).ToArray())
            {
                waits.Remove((signal, after));
                signal.TrySetResult(new Stored(key, System.Text.Json.JsonSerializer.Deserialize<ChangesState>(json)));
            }

            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(string key, CancellationToken ct) => Task.FromResult(Entries.Remove(key));
    }
}
