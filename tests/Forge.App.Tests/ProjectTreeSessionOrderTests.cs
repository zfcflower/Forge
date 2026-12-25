using Forge.Abstractions;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A branch's session rows are ordered by creation, newest first, and nothing a session does moves them: the catalog hands
/// the rows over by last activity, so the tree used to re-sort a branch whenever one of its sessions was clicked or ran a
/// turn - the row the user just opened jumped above its neighbours. The branch rows themselves are held to the same rule.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ProjectTreeSessionOrderTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 25, 20, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public Task A_branch_keeps_its_creation_order_when_a_session_becomes_the_most_recent_activity() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-tree-order-");
        try
        {
            var older = BranchSession(root, "older", created: At, active: At);
            var newer = BranchSession(root, "newer", created: At.AddHours(1), active: At.AddHours(1));
            var sessions = new List<SessionInfo> { older, newer };
            using var tree = await TreeAsync(root, sessions);
            var branch = Assert.Single(tree.Sections[0].Children);

            Assert.Equal([newer.Id, older.Id], SessionIds(branch));

            // Clicking or running the older session makes it the newest activity in the branch: its row stays where it was.
            sessions[0] = older with { LastActiveAt = At.AddHours(2) };
            await tree.RefreshAsync(TestContext.Current.CancellationToken);

            Assert.Equal([newer.Id, older.Id], SessionIds(tree.Sections[0].Children[0]));
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    });

    [Fact]
    public Task A_branch_row_does_not_climb_the_project_when_its_session_becomes_the_most_recent_activity() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-tree-branch-order-");
        try
        {
            var older = BranchSession(root, "older", created: At, active: At, branch: "feature-old");
            var newer = BranchSession(root, "newer", created: At.AddHours(1), active: At.AddHours(1), branch: "feature-new");
            var sessions = new List<SessionInfo> { older, newer };
            using var tree = await TreeAsync(root, sessions);

            Assert.Equal(["feature-new", "feature-old"], tree.Sections[0].Children.Select(static row => row.Title));

            sessions[0] = older with { LastActiveAt = At.AddHours(2) };
            await tree.RefreshAsync(TestContext.Current.CancellationToken);

            Assert.Equal(["feature-new", "feature-old"], tree.Sections[0].Children.Select(static row => row.Title));
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    });

    [Fact]
    public Task Active_sessions_lead_history_and_removed_sessions_stay_last() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-tree-history-order-");
        try
        {
            // The removed session is the newest created and the archived one the oldest: creation order alone would put the
            // removed row first, so the history group leading with the active row and ending on the removed one is the rule
            // being kept, not the sort order showing through.
            var removed = BranchSession(root, "removed", created: At.AddHours(2), active: At.AddHours(4)) with
            {
                Status = SessionStatus.Deleted,
            };
            var archived = BranchSession(root, "archived", created: At, active: At.AddHours(3)) with
            {
                Status = SessionStatus.Archived,
            };
            var active = BranchSession(root, "active", created: At.AddHours(1), active: At);
            using var tree = await TreeAsync(root, [archived, removed, active]);

            var branch = Assert.Single(tree.Sections[0].Children);
            Assert.Equal([active.Id], SessionIds(branch));

            var history = Assert.Single(branch.Children, static row => row.Kind == TreeNodeKind.History);
            Assert.Equal([archived.Id, removed.Id], SessionIds(history));
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    });

    /// <summary>
    /// The tree over <paramref name="sessions"/> with the refresh's own status asserted clean, so a read that failed can
    /// never read as a passing order assertion.
    /// </summary>
    private static async Task<ProjectTreeViewModel> TreeAsync(string root, IReadOnlyList<SessionInfo> sessions)
    {
        var tree = await ProjectTreeHarness.CreateAsync(root, sessions);
        Assert.True(string.IsNullOrEmpty(tree.StatusText), $"the tree failed to refresh: {tree.StatusText}");
        return tree;
    }

    private static IReadOnlyList<string> SessionIds(TreeNodeViewModel node) =>
        [.. node.Children.Where(static row => row.Kind == TreeNodeKind.Session).Select(static row => row.SessionId)];

    private static SessionInfo BranchSession(
        string root,
        string id,
        DateTimeOffset created,
        DateTimeOffset active,
        string branch = "feature") =>
        new(id, root, id, created)
        {
            ProjectId = "project",
            WorktreePath = Path.Combine(root, branch),
            Branch = branch,
            LastActiveAt = active,
        };
}
