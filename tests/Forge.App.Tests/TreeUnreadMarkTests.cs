using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// "A whole turn of this session ended while you were looking elsewhere" is a purple dot in front of the tree row's name: the
/// mark used to be a "● " prefix inside the label, which wore the label's own colour (grey-black) and so read as part of the
/// title instead of as a mark. Only a turn's end raises it — a sub-agent finishing, or a receipt landing mid-turn, is one part of
/// a turn and must not light the row while the work it reports on is still running.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TreeUnreadMarkTests
{
    // forge-app-editor/R10
    [Fact]
    public Task The_unread_mark_is_a_dot_of_its_own_and_not_part_of_the_name() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-tree-unread-");
        try
        {
            var session = ProjectTreeHarness.Session(root, 0);
            using var tree = await ProjectTreeHarness.CreateAsync(root, [session]);
            var row = SessionRow(tree, session.Id);
            Assert.False(row.IsUnread);

            tree.MarkSessionUnread(session.Id, unread: true);
            Assert.True(row.IsUnread);
            Assert.Equal("conversation 0", row.Title);

            // The mark is view state, so a rebuild has to re-read it from the shell's own record - not from the row's old value.
            tree.IsSessionUnread = _ => false;
            await tree.RefreshAsync(TestContext.Current.CancellationToken);
            Assert.False(SessionRow(tree, session.Id).IsUnread);

            tree.IsSessionUnread = _ => true;
            await tree.RefreshAsync(TestContext.Current.CancellationToken);
            Assert.True(SessionRow(tree, session.Id).IsUnread);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    });

    // forge-app-editor/R10
    [Fact]
    public Task A_row_that_ended_its_turn_off_screen_draws_the_purple_dot_before_its_name() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-tree-unread-draw-");
        try
        {
            var unread = ProjectTreeHarness.Session(root, 0);
            var seen = ProjectTreeHarness.Session(root, 1);
            using var tree = await ProjectTreeHarness.CreateAsync(root, [unread, seen]);
            tree.MarkSessionUnread(unread.Id, unread: true);

            var view = new ProjectView { DataContext = tree };
            var window = new Window { Width = 336, Height = 320, Content = view, RequestedThemeVariant = ThemeVariant.Light };
            window.Show();
            SharedUi.Settle(window);
            try
            {
                var list = view.GetVisualDescendants()
                    .OfType<ListBox>()
                    .Single(box => AutomationProperties.GetAutomationId(box) == "project-tree");
                var row = ContainerOf(list, tree, unread.Id);
                var dot = Assert.Single(
                    row.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>(),
                    ellipsis => ellipsis.IsEffectivelyVisible && ellipsis.Classes.Contains("unread"));
                Assert.Equal(UnreadColor(window), Assert.IsAssignableFrom<ISolidColorBrush>(dot.Fill).Color);

                // The mark leads the name and the name itself stays plain: the old "● " prefix is what this replaces.
                var title = Assert.Single(
                    row.GetVisualDescendants().OfType<TextBlock>(),
                    block => block.Text == "conversation 0" && Grid.GetColumn(block) == 2 && block.IsEffectivelyVisible);
                var dotRight = dot.TranslatePoint(new Point(dot.Bounds.Width, 0), list)!.Value.X;
                var titleLeft = title.TranslatePoint(default, list)!.Value.X;
                Assert.True(dotRight <= titleLeft, $"the dot ends at {dotRight} and the name starts at {titleLeft}");

                // The other session's row has no unread dot at all.
                var quiet = ContainerOf(list, tree, seen.Id);
                Assert.DoesNotContain(
                    quiet.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>(),
                    ellipsis => ellipsis.IsEffectivelyVisible && ellipsis.Classes.Contains("unread"));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    });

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

    private static Control ContainerOf(ListBox list, ProjectTreeViewModel tree, string sessionId)
    {
        var row = SessionRow(tree, sessionId);
        return Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(tree.Rows.IndexOf(row)));
    }

    /// <summary>The unread colour the dot has to wear, resolved through the window like every other colour test does.</summary>
    private static Color UnreadColor(Window window)
    {
        Assert.True(window.TryFindResource("StatusUnreadBrush", ThemeVariant.Light, out var resource), "the unread brush is a token");
        return Assert.IsAssignableFrom<ISolidColorBrush>(resource).Color;
    }
}
