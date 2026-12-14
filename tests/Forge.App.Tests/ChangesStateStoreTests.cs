using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Workbench;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The comparison a worktree's changes panel was left showing: which base and which range (<c>forge-app-ui/R11</c>). The store's
/// rule is that a missing key, a foreign version or unreadable JSON is simply "nothing remembered" - deciding what range to show
/// can never be the reason the panel fails to open.
/// </summary>
public sealed class ChangesStateStoreTests
{
    private const string Worktree = @"C:\work\tree";

    // forge-app-ui/R11
    [Fact]
    public void Two_spellings_of_one_directory_share_one_state_on_windows()
    {
        // The same directory reaches the store spelled several ways (drive letter, a case a caller normalized). One state must
        // follow it, or the panel remembers half of what it was left showing.
        var upper = ChangesStateStore.KeyOf(@"C:\Work\Tree");
        var lower = ChangesStateStore.KeyOf(@"c:\work\tree");

        Assert.Equal(
            OperatingSystem.IsWindows() ? upper : @"changes:C:\Work\Tree",
            OperatingSystem.IsWindows() ? lower : @"changes:C:\Work\Tree");
    }

    [Fact]
    public async Task A_state_round_trips_under_the_worktree_it_belongs_to()
    {
        var ui = new RecordingUiState();
        var store = new ChangesStateStore(ui);

        await store.WriteAsync(
            Worktree,
            new ChangesState
            {
                BaseRef = "refs/remotes/origin/main",
                Scope = ChangesState.ScopeCommit,
                Commit = new ChangesState.StoredCommit("abc1234def", "Tidy the parser", "abc1234"),
            },
            TestContext.Current.CancellationToken);

        var (key, stored) = Assert.Single(ui.Entries);
        Assert.Equal(ChangesStateStore.KeyOf(Worktree), key);
        Assert.Equal(ChangesState.CurrentVersion, stored.Version);

        var read = Assert.IsType<ChangesState>(await store.ReadAsync(Worktree, TestContext.Current.CancellationToken));
        Assert.Equal("refs/remotes/origin/main", read.BaseRef);
        Assert.Equal(ChangesState.ScopeCommit, read.Scope);
        Assert.Equal(new ChangesState.StoredCommit("abc1234def", "Tidy the parser", "abc1234"), read.Commit);
    }

    [Fact]
    public async Task A_turn_state_keeps_the_session_that_can_read_it()
    {
        var store = new ChangesStateStore(new RecordingUiState());
        await store.WriteAsync(
            Worktree,
            new ChangesState { Scope = ChangesState.ScopeTurn, TurnSession = "session-7", Turn = 12 },
            TestContext.Current.CancellationToken);

        var read = Assert.IsType<ChangesState>(await store.ReadAsync(Worktree, TestContext.Current.CancellationToken));
        Assert.Equal(ChangesState.ScopeTurn, read.Scope);
        Assert.Equal("session-7", read.TurnSession);
        Assert.Equal(12, read.Turn);
    }

    [Fact]
    public async Task Nothing_remembered_unreadable_or_from_another_version_is_no_state()
    {
        var ui = new RecordingUiState();
        var store = new ChangesStateStore(ui);

        Assert.Null(await store.ReadAsync(Worktree, TestContext.Current.CancellationToken));

        ui.Entries["changes:" + Worktree] = (1, "not json at all");
        Assert.Null(await store.ReadAsync(Worktree, TestContext.Current.CancellationToken));

        // A version this build does not know is a state written by a newer one: read as absent, not migrated by guessing.
        ui.Entries["changes:" + Worktree] = (99, "{\"version\":99,\"scope\":\"all\"}");
        Assert.Null(await store.ReadAsync(Worktree, TestContext.Current.CancellationToken));
    }

    // forge-app-ui/R10
    [Fact]
    public void The_changes_tab_is_named_after_the_range_it_lists()
    {
        var review = new ChangesViewModel(new GitCli(), new FakeTurnCheckpointStore());
        using var _ = review;

        Assert.Equal(Loc.Instance[InspectorStrings.Keys.ChangesUncommitted], review.ScopeLabel);
        Assert.Equal(
            Loc.Instance[InspectorStrings.Keys.ChangesTabScoped]
                .Replace("{0}", ShellStrings.WorkbenchChanges, StringComparison.Ordinal)
                .Replace("{1}", Loc.Instance[InspectorStrings.Keys.ChangesUncommitted], StringComparison.Ordinal),
            review.TabTitle);

        // The tab is one tab showing different comparisons: its name follows the range, or it would name the wrong one.
        review.AllChangesCommand.Execute(null);
        Assert.Equal(ChangeScope.All, review.SelectedScope);
        Assert.EndsWith(Loc.Instance[InspectorStrings.Keys.ChangesAll], review.TabTitle, StringComparison.Ordinal);
    }

    /// <summary>A <c>ui_state</c> table held in memory, one entry per key.</summary>
    private sealed class RecordingUiState : IUiStateStore
    {
        public Dictionary<string, (int Version, string Json)> Entries { get; } = new(StringComparer.Ordinal);

        public Task<UiStateEntry?> GetAsync(string key, CancellationToken ct) =>
            Task.FromResult(Entries.TryGetValue(key, out var entry)
                ? new UiStateEntry(key, entry.Version, entry.Json, DateTimeOffset.UnixEpoch)
                : null);

        public Task PutAsync(string key, int version, string json, CancellationToken ct)
        {
            Entries[key] = (version, json);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(string key, CancellationToken ct) => Task.FromResult(Entries.Remove(key));
    }
}
