using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A parent session's child sessions hang on one corner connector, so a row under a session reads as that session's child
/// instead of as another row at the same indent. The tree hands every row its piece of the line - the session's stem
/// leaving its expand chevron, each child's run and elbow, the last child ending it - and the view paints that piece
/// over the row, which is why the connector must neither move a column nor take a click.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ProjectTreeChildConnectorTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 25, 20, 0, 0, TimeSpan.FromHours(8));

    /// <summary>A tree row's pitch (Border.tree-row's 26 px): the connector is anchored to it, so an overlay that pushed the row taller would show here.</summary>
    private const double RowHeight = 26;

    [Fact]
    public Task Child_sessions_hang_on_a_connector_that_ends_at_the_last_one() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-tree-connector-");
        try
        {
            var parent = RootSession(root, "parent", At);
            var solo = RootSession(root, "solo", At.AddMinutes(10));
            var quiet = RootSession(root, "quiet", At.AddMinutes(20));
            using var tree = await TreeAsync(root,
            [
                parent,
                solo,
                quiet,
                ChildSession(root, parent.Id, "child-a", At.AddMinutes(1)),
                ChildSession(root, parent.Id, "child-b", At.AddMinutes(2)),
                ChildSession(root, solo.Id, "child-only", At.AddMinutes(11)),
                ChildSession(root, "child-a", "grandchild", At.AddMinutes(3)),
            ]);

            var parentRow = SessionRow(tree, parent.Id);
            Assert.Equal(TreeConnector.ParentStem, parentRow.Connector);
            Assert.Equal(
                [TreeConnector.ChildContinue, TreeConnector.ChildLast],
                Connectors(parentRow));

            // One child is the last child: its row ends the run. A session without children draws no stem at all.
            var soloRow = SessionRow(tree, solo.Id);
            Assert.Equal(TreeConnector.ParentStem, soloRow.Connector);
            Assert.Equal([TreeConnector.ChildLast], Connectors(soloRow));
            var quietRow = SessionRow(tree, quiet.Id);
            Assert.Equal(TreeConnector.None, quietRow.Connector);
            Assert.Empty(quietRow.Children);

            // Forge has no grandchild sessions: a child row never hands the connector down, so a stored child of a child
            // session wears none.
            Assert.Equal(TreeConnector.None, SubAgentRow(tree, "grandchild").Connector);

            // The rows above a session - the project and its branch - carry no connector of their own.
            var projectRow = tree.Sections[0];
            var branch = Assert.Single(projectRow.Children);
            Assert.Equal(TreeConnector.None, projectRow.Connector);
            Assert.Equal(TreeConnector.None, branch.Connector);

            // Collapsing the session hides the children the stem pointed at, so the stem goes with them; expanding it again
            // brings both back.
            parentRow.IsExpanded = false;
            Assert.Equal(TreeConnector.None, parentRow.Connector);
            Assert.DoesNotContain(parentRow.Children[0], tree.Rows);
            parentRow.IsExpanded = true;
            Assert.Equal(TreeConnector.ParentStem, parentRow.Connector);
            Assert.Contains(parentRow.Children[0], tree.Rows);
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    });

    [Fact]
    public Task A_sub_agent_that_starts_under_an_open_session_gets_the_connector_without_a_full_refresh() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-tree-connector-agents-");
        try
        {
            var parent = RootSession(root, "parent", At);
            using var tree = await TreeAsync(root, [parent]);
            var parentRow = SessionRow(tree, parent.Id);
            Assert.Empty(parentRow.Children);
            Assert.Equal(TreeConnector.None, parentRow.Connector);

            // The first sub-agents start: the live roster arrives through RefreshAgentTrees, which merges the children
            // without a catalog read, so the connector is re-derived on that path too.
            tree.AgentTrees = _ =>
            [
                new AgentNodeSnapshot("main", null, "主 Agent", "运行中", IsLive: true, IsMain: true),
                new AgentNodeSnapshot("sub-a", "main", "子会话一", "运行中", IsLive: true, IsMain: false),
                new AgentNodeSnapshot("sub-b", "main", "子会话二", "完成", IsLive: false, IsMain: false),
            ];
            tree.RefreshAgentTrees();
            Assert.Equal(TreeConnector.ParentStem, parentRow.Connector);
            Assert.Equal([TreeConnector.ChildContinue, TreeConnector.ChildLast], Connectors(parentRow));

            // Every sub-agent ended: the rows go, and the stem goes with them.
            tree.AgentTrees = _ => [new AgentNodeSnapshot("main", null, "主 Agent", "完成", IsLive: false, IsMain: true)];
            tree.RefreshAgentTrees();
            Assert.Empty(parentRow.Children);
            Assert.Equal(TreeConnector.None, parentRow.Connector);
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    });

    [Fact]
    public Task The_view_draws_each_row_connector_over_the_row_and_never_lets_it_take_a_click() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-tree-connector-view-");
        try
        {
            var parent = RootSession(root, "parent", At);
            using var tree = await TreeAsync(root,
            [
                parent,
                ChildSession(root, parent.Id, "child-a", At.AddMinutes(1)),
                ChildSession(root, parent.Id, "child-b", At.AddMinutes(2)),
            ]);

            var view = new ProjectView { DataContext = tree };
            var window = new Window { Width = 336, Height = 320, Content = view, RequestedThemeVariant = ThemeVariant.Light };
            window.Show();
            SharedUi.Settle(window);
            try
            {
                var list = view.GetVisualDescendants()
                    .OfType<ListBox>()
                    .Single(box => AutomationProperties.GetAutomationId(box) == "project-tree");
                var parentRow = SessionRow(tree, parent.Id);

                // The session row paints the stem; the two child rows paint the run and its end, in row order.
                var stem = ConnectorOf(list, tree, parentRow);
                Assert.Equal(TreeConnector.ParentStem, stem.Connector);
                Assert.Equal(parentRow.Depth, stem.Depth);

                var children = parentRow.Children.ToList();
                var childConnectors = children.Select(child => ConnectorOf(list, tree, child)).ToArray();
                Assert.Equal(
                    [TreeConnector.ChildContinue, TreeConnector.ChildLast],
                    childConnectors.Select(static connector => connector.Connector).ToArray());

                // Nothing else in the tree wears one, and the connector never moves the row it is drawn on.
                Assert.Equal(TreeConnector.None, ConnectorOf(list, tree, tree.Sections[0]).Connector);
                foreach (var child in children)
                {
                    var connector = ConnectorOf(list, tree, child);
                    var row = RowControlOf(list, tree, child);
                    Assert.False(connector.IsHitTestVisible);
                    Assert.Equal(RowHeight, row.Bounds.Height);
                    Assert.Equal(row.Bounds.Width, connector.Bounds.Width);
                    Assert.Equal(row.Bounds.Height, connector.Bounds.Height);
                }
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    });

    private static async Task<ProjectTreeViewModel> TreeAsync(string root, IReadOnlyList<SessionInfo> sessions)
    {
        var tree = await ProjectTreeHarness.CreateAsync(root, sessions);
        Assert.True(string.IsNullOrEmpty(tree.StatusText), $"the tree failed to refresh: {tree.StatusText}");
        return tree;
    }

    private static SessionInfo RootSession(string root, string id, DateTimeOffset at) =>
        new(id, root, id, at)
        {
            ProjectId = "project",
            LastActiveAt = at,
        };

    private static SessionInfo ChildSession(string root, string parentId, string id, DateTimeOffset at) =>
        new(id, root, id, at)
        {
            ProjectId = "project",
            ParentSessionId = parentId,
            AgentKind = "Explore",
            Task = "task " + id,
            LastActiveAt = at,
        };

    private static TreeNodeViewModel SessionRow(ProjectTreeViewModel tree, string sessionId)
    {
        var pending = new Stack<TreeNodeViewModel>(tree.Sections);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node.Kind == TreeNodeKind.Session && node.SessionId == sessionId)
            {
                return node;
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        throw new InvalidOperationException($"no session row for {sessionId}");
    }

    private static TreeNodeViewModel SubAgentRow(ProjectTreeViewModel tree, string agentId)
    {
        var pending = new Stack<TreeNodeViewModel>(tree.Sections);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node.Kind == TreeNodeKind.SubAgent && node.AgentId == agentId)
            {
                return node;
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        throw new InvalidOperationException($"no sub-agent row for {agentId}");
    }

    private static TreeConnector[] Connectors(TreeNodeViewModel row) =>
        [.. row.Children.Select(static child => child.Connector)];

    private static Control RowControlOf(ListBox list, ProjectTreeViewModel tree, TreeNodeViewModel row)
    {
        var container = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(tree.Rows.IndexOf(row)));
        var border = container.GetVisualDescendants()
            .OfType<Border>()
            .Single(control => control.Classes.Contains("tree-row"));
        return border;
    }

    private static SessionConnectorControl ConnectorOf(ListBox list, ProjectTreeViewModel tree, TreeNodeViewModel row) =>
        RowControlOf(list, tree, row).GetVisualDescendants().OfType<SessionConnectorControl>().Single();
}
