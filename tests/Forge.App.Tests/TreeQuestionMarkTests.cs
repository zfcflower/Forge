using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.App.Workbench.Controls;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A session whose agent called <c>ask_user</c> carries a question mark in front of its name, in the brand colour: the card is
/// docked as a tab of the bottom group for the session on screen, so without the row a question waiting behind another tab is
/// invisible from the left column. The approval queue is the one owner of the fact; the row only draws it, and a rebuild must not
/// lose it.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TreeQuestionMarkTests
{
    // forge-app-editor/R9
    [Fact]
    public Task The_row_of_the_session_that_asked_carries_the_question_mark() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-tree-question-");
        try
        {
            var first = ProjectTreeHarness.Session(root, 0);
            var second = ProjectTreeHarness.Session(root, 1);
            using var tree = await ProjectTreeHarness.CreateAsync(root, [first, second]);
            var rows = SessionRows(tree);
            Assert.False(rows[first.Id].HasQuestion, "nothing was asked yet");

            tree.MarkQuestion(first.Id, isAsking: true);
            Assert.True(rows[first.Id].HasQuestion);
            Assert.False(rows[second.Id].HasQuestion, "only the session that asked carries the mark");

            // A rebuild re-reads the fact from the queue through the same seam the unread mark uses.
            tree.IsSessionQuestion = sessionId => sessionId == second.Id;
            await tree.RefreshAsync(TestContext.Current.CancellationToken);
            rows = SessionRows(tree);
            Assert.False(rows[first.Id].HasQuestion, "the rebuild applied the queue, not the row's old value");
            Assert.True(rows[second.Id].HasQuestion);

            tree.MarkQuestion(second.Id, isAsking: false);
            Assert.False(rows[second.Id].HasQuestion, "an answered question clears the mark");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    });

    // forge-app-editor/R9
    [Fact]
    public Task The_mark_is_drawn_before_the_name_in_the_brand_colour() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-tree-question-draw-");
        try
        {
            var asking = ProjectTreeHarness.Session(root, 0);
            var quiet = ProjectTreeHarness.Session(root, 1);
            using var tree = await ProjectTreeHarness.CreateAsync(root, [asking, quiet]);
            tree.MarkQuestion(asking.Id, isAsking: true);

            var view = new ProjectView { DataContext = tree };
            var window = new Window { Width = 336, Height = 320, Content = view, RequestedThemeVariant = ThemeVariant.Light };
            window.Show();
            SharedUi.Settle(window);
            try
            {
                var list = view.GetVisualDescendants()
                    .OfType<ListBox>()
                    .Single(box => AutomationProperties.GetAutomationId(box) == "project-tree");
                var askingRow = ContainerOf(list, tree, asking.Id);
                var askingIcon = QuestionIconOf(askingRow);
                var quietIcon = QuestionIconOf(ContainerOf(list, tree, quiet.Id));

                Assert.True(askingIcon.IsEffectivelyVisible, "the asking session shows the mark");
                Assert.False(quietIcon.IsEffectivelyVisible, "a session that asked nothing shows none");
                Assert.Equal(BrandColor(window), Assert.IsAssignableFrom<ISolidColorBrush>(askingIcon.Foreground).Color);

                // In front of the name, which is the mark's whole job: the icon's left edge leads the row's title.
                var title = Assert.Single(
                    askingRow.GetVisualDescendants().OfType<TextBlock>(),
                    block => block.Text == SessionRows(tree)[asking.Id].Title
                             && Grid.GetColumn(block) == 1
                             && block.IsEffectivelyVisible);
                var iconRight = askingIcon.TranslatePoint(new Point(askingIcon.Bounds.Width, 0), list)!.Value.X;
                var titleLeft = title.TranslatePoint(default, list)!.Value.X;
                Assert.True(iconRight <= titleLeft, $"the mark ends at {iconRight} and the name starts at {titleLeft}");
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

    /// <summary>The row containers of the tree's session rows, keyed by session id.</summary>
    private static Dictionary<string, TreeNodeViewModel> SessionRows(ProjectTreeViewModel tree)
    {
        var rows = new Dictionary<string, TreeNodeViewModel>(StringComparer.Ordinal);
        var pending = new Stack<TreeNodeViewModel>(tree.Sections);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node.Kind == TreeNodeKind.Session)
            {
                rows[node.SessionId] = node;
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        return rows;
    }

    /// <summary>One session row's container, as the list realized it.</summary>
    private static Control ContainerOf(ListBox list, ProjectTreeViewModel tree, string sessionId)
    {
        var row = SessionRows(tree)[sessionId];
        return Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(tree.Rows.IndexOf(row)));
    }

    /// <summary>The question mark of one session's row, as the row template drew it.</summary>
    private static FluentIcon QuestionIconOf(Control container) =>
        Assert.Single(
            container.GetVisualDescendants().OfType<FluentIcon>(),
            icon => AutomationProperties.GetAutomationId(icon) == "tree-row-question");

    /// <summary>The brand action colour the mark has to wear, resolved through the window like every other colour test does.</summary>
    private static Color BrandColor(Window window)
    {
        Assert.True(window.TryFindResource("BrandActionBrush", ThemeVariant.Light, out var resource), "the brand brush is a token");
        return Assert.IsAssignableFrom<ISolidColorBrush>(resource).Color;
    }
}
