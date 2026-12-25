using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The project tree's scroll position belongs to the user's hand, like the file tree's: expanding or collapsing a row splices
/// that subtree into the flat list and nothing else. Avalonia's selecting controls scroll a list to its selected item whenever
/// the row set changes (the selection model's anchor index moves while <c>AutoScrollToSelectedItem</c> is on by default), and
/// this tree always holds a selection — the session on screen, or the row the user picked — so every expand, collapse and
/// refresh yanked the reader back to that row. The keyboard is the one scroll that stays: it moves the selection, so the row
/// it lands on has to come into view.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ProjectTreeScrollAnchorTests
{
    [Fact]
    public Task Expanding_a_row_leaves_the_tree_where_the_reader_scrolled_it() => SharedUi.RunAsync(async () =>
    {
        using var tree = await ShowTreeAsync();

        var (list, scroll) = ListOf(tree.View);
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height, $"the list has to overflow: extent {scroll.Extent}, viewport {scroll.Viewport}");

        // The shell moves to the oldest conversation, whose row is the last of the branch and sits far below the first
        // screen: the rows run newest created first. The reader then scrolls back to the top to look at the projects.
        tree.ViewModel.SetActiveSession(tree.Sessions[0].Id);
        SharedUi.Settle(tree.Window);
        scroll.Offset = default;
        SharedUi.Settle(tree.Window);
        Assert.Equal(0, scroll.Offset.Y);

        // Expanding a subtree splices its rows in behind its own row. The rows already on screen must stay put.
        var project = tree.ViewModel.Rows[0];
        Assert.True(project.IsExpanded, "the project row starts expanded");
        project.IsExpanded = false;
        SharedUi.Settle(tree.Window);
        Assert.Equal(0, scroll.Offset.Y);

        project.IsExpanded = true;
        SharedUi.Settle(tree.Window);
        Assert.True(tree.ViewModel.Rows.Count > 20, $"the expand put the subtree back: {tree.ViewModel.Rows.Count} rows");
        Assert.Equal(0, scroll.Offset.Y);

        Assert.NotNull(list.SelectedItem);
    });

    [Fact]
    public Task The_arrow_keys_still_bring_the_row_they_move_to_into_view() => SharedUi.RunAsync(async () =>
    {
        using var tree = await ShowTreeAsync();

        var (list, scroll) = ListOf(tree.View);

        // The session on screen is the first row (the newest created), so the cursor starts inside the viewport and the
        // presses below cross its edge.
        tree.ViewModel.SetActiveSession(tree.Sessions[^1].Id);
        list.Focus();
        SharedUi.Settle(tree.Window);
        var start = list.SelectedIndex;
        Assert.True(start >= 0, "the session on screen is the selected row");
        Assert.Equal(0, scroll.Offset.Y);

        for (var i = 0; i < 20; i++)
        {
            tree.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            SharedUi.Settle(tree.Window, 1);
        }

        Assert.True(list.SelectedIndex > start, $"the cursor moved: {start} -> {list.SelectedIndex}");
        Assert.True(scroll.Offset.Y > 0, "the list scrolled to follow it");

        // "Follows" means the row is in the viewport, not that some scroll happened to change the offset.
        var row = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(list.SelectedIndex));
        var top = row.TranslatePoint(default, list)!.Value.Y;
        Assert.InRange(top, 0, list.Bounds.Height - row.Bounds.Height);
    });

    /// <summary>The tree under test: one repository project whose root checkout holds 30 conversations, far more than one screen.</summary>
    private static async Task<TreeWindow> ShowTreeAsync()
    {
        var root = TempDirectories.Create("forge-tree-scroll-");
        var sessions = Enumerable.Range(0, 30).Select(index => ProjectTreeHarness.Session(root, index)).ToArray();
        var viewModel = await ProjectTreeHarness.CreateAsync(root, sessions);
        Assert.True(viewModel.Rows.Count > 20, $"the tree has to be longer than one screen, it has {viewModel.Rows.Count} rows");

        var view = new ProjectView { DataContext = viewModel };
        var window = new Window { Width = 336, Height = 240, Content = view };
        window.Show();
        SharedUi.Settle(window);
        return new TreeWindow(viewModel, sessions, view, window, root);
    }

    private static (ListBox List, ScrollViewer Scroll) ListOf(ProjectView view)
    {
        var list = view.GetVisualDescendants()
            .OfType<ListBox>()
            .Single(box => AutomationProperties.GetAutomationId(box) == "project-tree");
        return (list, list.GetVisualDescendants().OfType<ScrollViewer>().First());
    }

    private sealed record TreeWindow(
        ProjectTreeViewModel ViewModel,
        IReadOnlyList<SessionInfo> Sessions,
        ProjectView View,
        Window Window,
        string Root) : IDisposable
    {
        public void Dispose()
        {
            Window.Close();
            ViewModel.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }
}
