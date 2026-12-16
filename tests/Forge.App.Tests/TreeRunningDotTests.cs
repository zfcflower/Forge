using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.VisualTree;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.App.Workbench.Controls;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The tree's trailing running dot is a session-row mark: it says "this conversation still runs" — its own turn, or any agent
/// under it at any depth. The rows that only group sessions (the project name row and the branch/worktree rows) never draw it.
/// An agent that finished its own part still waits for the children it spawned, so its check gives way to the dot.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TreeRunningDotTests
{
    // forge-app-editor/R8
    [Fact]
    public Task A_running_sub_agent_lights_the_running_dot_of_its_agent_and_session_rows_only() => SharedUi.RunAsync(async () =>
    {
        using var tree = await ShowTreeAsync();

        var project = tree.ViewModel.Sections[0];
        var worktree = Assert.Single(project.Children);
        var sessionRow = Assert.Single(worktree.Children);
        var finishedParent = Assert.Single(sessionRow.Children);
        var runningChild = Assert.Single(finishedParent.Children);
        Assert.Equal(TreeNodeKind.Session, sessionRow.Kind);
        Assert.Equal("Worker-1", finishedParent.Title);
        Assert.Equal("Worker-1-1", runningChild.Title);

        // The running child carries the dot itself, and so does the session it belongs to - the finished agent in between
        // included: its own part is over, its child's is not. The heading rows over them name a branch and a project, not a
        // running conversation, so they stay clear.
        Assert.True(runningChild.ShowsRunningDot, "the running agent's own row");
        Assert.True(finishedParent.ShowsRunningDot, "its parent finished its own part but still waits for it");
        Assert.True(sessionRow.ShowsRunningDot, "the session the whole tree of agents belongs to");
        Assert.False(worktree.ShowsRunningDot, "the branch row over it names a branch, not a running session");
        Assert.False(project.ShowsRunningDot, "and the project name row over that");

        // Every agent ended: nothing under any row runs, so no row may claim one does.
        tree.ViewModel.AgentTrees = _ => IdleAgents();
        tree.ViewModel.RefreshAgentTrees();

        Assert.All(Nodes(tree.ViewModel), row => Assert.False(row.ShowsRunningDot, $"{row.Title} still claims a run"));
    });

    /// <summary>
    /// The same fact where the reader sees it: the finished agent's row must draw the running dot and lose its green check.
    /// A row that keeps the check while its child runs tells the reader the branch is done when it is not.
    /// </summary>
    // forge-app-editor/R8
    [Fact]
    public Task A_finished_agent_row_wears_the_running_dot_instead_of_its_check() => SharedUi.RunAsync(async () =>
    {
        using var tree = await ShowTreeAsync();
        var finishedParent = tree.ViewModel.Sections[0].Children[0].Children[0].Children[0];
        finishedParent.IsExpanded = true;
        SharedUi.Settle(tree.Window);

        var list = tree.View.GetVisualDescendants()
            .OfType<ListBox>()
            .Single(box => AutomationProperties.GetAutomationId(box) == "project-tree");
        var row = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(tree.ViewModel.Rows.IndexOf(finishedParent)));
        Assert.True(row.IsVisible, "the finished agent's row is on screen");

        // The row template also carries the session-only running slot, laid out at zero while this row is an agent.
        var dot = Assert.Single(row.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>(), ellipsis => ellipsis.IsEffectivelyVisible);
        Assert.Contains("agent-running", dot.Classes);
        Assert.DoesNotContain("agent-completed", dot.Classes);

        var check = Assert.Single(row.GetVisualDescendants().OfType<FluentIcon>(), icon => icon.Classes.Contains("status-check"));
        Assert.False(check.IsVisible, "the finished check gives way to the run below it");
    });

    // forge-app-editor/R8
    [Fact]
    public Task A_session_starting_its_turn_lights_its_own_row_and_stopping_dims_it() => SharedUi.RunAsync(async () =>
    {
        using var tree = await ShowTreeAsync();
        var project = tree.ViewModel.Sections[0];
        var worktree = Assert.Single(project.Children);
        var sessionRow = Assert.Single(worktree.Children);
        tree.ViewModel.AgentTrees = _ => IdleAgents();
        tree.ViewModel.RefreshAgentTrees();
        Assert.False(sessionRow.ShowsRunningDot, "an idle tree draws no running dot");

        // The shell says the session's own turn began: its row says so, the rows that only group it do not.
        tree.ViewModel.MarkRunning(sessionRow.SessionId, isRunning: true);
        Assert.True(sessionRow.ShowsRunningDot);
        Assert.False(worktree.ShowsRunningDot);
        Assert.False(project.ShowsRunningDot);

        tree.ViewModel.MarkRunning(sessionRow.SessionId, isRunning: false);
        Assert.False(sessionRow.ShowsRunningDot);
        Assert.False(worktree.ShowsRunningDot);
        Assert.False(project.ShowsRunningDot);
    });

    /// <summary>
    /// The drawn side of the same fact: with a session running, the view paints the dot in the session row's right-hand slot and
    /// nowhere on the branch and project name rows above it.
    /// </summary>
    // forge-app-editor/R8
    [Fact]
    public Task Only_the_session_row_renders_the_running_dot_not_the_branch_and_project_rows() => SharedUi.RunAsync(async () =>
    {
        using var tree = await ShowTreeAsync();
        var project = tree.ViewModel.Sections[0];
        var worktree = Assert.Single(project.Children);
        var sessionRow = Assert.Single(worktree.Children);
        SharedUi.Settle(tree.Window);

        var list = tree.View.GetVisualDescendants()
            .OfType<ListBox>()
            .Single(box => AutomationProperties.GetAutomationId(box) == "project-tree");

        Control RowOf(TreeNodeViewModel node)
        {
            var index = tree.ViewModel.Rows.IndexOf(node);
            Assert.True(index >= 0, $"row {node.Title} is laid out in the flat list");
            return Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(index));
        }

        static IReadOnlyList<Ellipse> VisibleRunningDots(Control row) =>
            row.GetVisualDescendants()
                .OfType<Ellipse>()
                .Where(dot => dot.Classes.Contains("running") && dot.IsEffectivelyVisible)
                .ToArray();

        Assert.Empty(VisibleRunningDots(RowOf(project)));
        Assert.Empty(VisibleRunningDots(RowOf(worktree)));
        Assert.Single(VisibleRunningDots(RowOf(sessionRow)));
    });

    /// <summary>One repository project whose root checkout holds one conversation, with Worker-1 → Worker-1-1 under it.</summary>
    private static async Task<TreeWindow> ShowTreeAsync()
    {
        var root = TempDirectories.Create("forge-tree-running-dot-");
        // The main agent is the session row itself, and its own run is not what these cases are about: the grandchild is.
        var session = ProjectTreeHarness.Session(root, 0);
        var tree = await ProjectTreeHarness.CreateAsync(root, [session], _ => RunningAgents());
        var view = new ProjectView { DataContext = tree };
        var window = new Window { Width = 336, Height = 320, Content = view };
        window.Show();
        SharedUi.Settle(window);
        return new TreeWindow(tree, view, window, root);
    }

    /// <summary>Worker-1 finished its own part; its child is still running.</summary>
    private static IReadOnlyList<AgentNodeSnapshot> RunningAgents() =>
    [
        new("root", null, "root", string.Empty, IsLive: false, IsMain: true),
        new("Worker-1", "root", "Worker-1", SessionStrings.SubagentCompleted, IsLive: false, IsMain: false),
        new("Worker-1-1", "Worker-1", "Worker-1-1", SessionStrings.SubagentRunning, IsLive: true, IsMain: false),
    ];

    /// <summary>The same agents, all finished.</summary>
    private static IReadOnlyList<AgentNodeSnapshot> IdleAgents() =>
    [
        new("root", null, "root", string.Empty, IsLive: false, IsMain: true),
        new("Worker-1", "root", "Worker-1", SessionStrings.SubagentCompleted, IsLive: false, IsMain: false),
        new("Worker-1-1", "Worker-1", "Worker-1-1", SessionStrings.SubagentCompleted, IsLive: false, IsMain: false),
    ];

    /// <summary>Every row of the merged tree, however deep - what the flat list would show with every chevron open.</summary>
    private static IEnumerable<TreeNodeViewModel> Nodes(ProjectTreeViewModel tree)
    {
        var pending = new Stack<TreeNodeViewModel>(tree.Sections);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            yield return node;
            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }
    }

    private sealed record TreeWindow(ProjectTreeViewModel ViewModel, ProjectView View, Window Window, string Root) : IDisposable
    {
        public void Dispose()
        {
            Window.Close();
            ViewModel.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }
}
