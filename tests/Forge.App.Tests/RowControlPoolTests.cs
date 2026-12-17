using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.VisualTree;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

// Reuse is what keeps a drag cheap: a row that scrolls out hands its control to the row that scrolls in, instead of
// building a new control. Every expectation here is about identity, data, and the state a reused control must not carry over.
[Collection("forge-app-ui")]
public sealed class RowControlPoolTests
{
    private sealed record Row(string Text);

    [Fact]
    public Task The_next_row_of_a_type_takes_the_control_the_last_one_left() => SharedUi.RunAsync(() =>
    {
        TranscriptPanel.PoolEnabled = true;
        var window = new Window { Width = 400, Height = 300 };
        try
        {
            var host = Host(Text());
            window.Content = host;
            window.Show();

            host.ItemsSource = new[] { new Row("one"), new Row("two") };
            SharedUi.Settle(window);
            var first = host.GetRealizedContainers().ToList();
            Assert.Equal(["one", "two"], first.ConvertAll(control => ((TextBlock)control).Text));

            host.ItemsSource = new[] { new Row("three"), new Row("four") };
            SharedUi.Settle(window);
            var second = host.GetRealizedContainers().ToList();

            Assert.Equal(["three", "four"], second.ConvertAll(control => ((TextBlock)control).Text));
            Assert.All(second, control => Assert.Contains(control, first));
        }
        finally
        {
            TranscriptPanel.PoolEnabled = true;
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task A_control_waiting_in_the_cache_carries_no_data() => SharedUi.RunAsync(() =>
    {
        TranscriptPanel.PoolEnabled = true;
        var window = new Window { Width = 400, Height = 300 };
        try
        {
            var row = new Row("kept");
            var host = Host(Text());
            window.Content = host;
            window.Show();

            host.ItemsSource = new[] { row };
            SharedUi.Settle(window);
            var control = Assert.Single(host.GetRealizedContainers());
            Assert.Same(row, control.DataContext);

            host.ItemsSource = Array.Empty<Row>();
            SharedUi.Settle(window);
            Assert.Null(control.DataContext);
            Assert.Equal(0, host.Panel.WaitingWithData);
        }
        finally
        {
            TranscriptPanel.PoolEnabled = true;
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task A_pooled_control_inherits_no_data_context_from_its_host() => SharedUi.RunAsync(() =>
    {
        TranscriptPanel.PoolEnabled = true;
        var window = new Window { Width = 400, Height = 300 };
        try
        {
            var row = new Row("kept");
            var host = Host(Text());
            // The panel's ancestor carries a view model of its own (in the app: the session workspace). A pooled row
            // that merely cleared its DataContext would inherit that view model and re-bind every template against it.
            host.DataContext = new object();
            window.Content = host;
            window.Show();

            host.ItemsSource = new[] { row };
            SharedUi.Settle(window);
            var control = Assert.Single(host.GetRealizedContainers());
            Assert.Same(row, control.DataContext);

            host.ItemsSource = Array.Empty<Row>();
            SharedUi.Settle(window);
            Assert.Null(control.DataContext);
            Assert.Equal(0, host.Panel.WaitingWithData);

            // Changing the ancestor's view model must not reach the pooled control either.
            host.DataContext = new object();
            SharedUi.Settle(window);
            Assert.Null(control.DataContext);
            Assert.Equal(0, host.Panel.WaitingWithData);
        }
        finally
        {
            TranscriptPanel.PoolEnabled = true;
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task A_reused_control_starts_at_the_top_of_its_inner_viewer_with_nothing_selected() => SharedUi.RunAsync(() =>
    {
        TranscriptPanel.PoolEnabled = true;
        var window = new Window { Width = 400, Height = 300 };
        try
        {
            var host = Host(new FuncDataTemplate<Row>((_, _) => new StackPanel
            {
                Children =
                {
                    new ScrollViewer { MaxHeight = 40, Content = new Border { Height = 900 } },
                    new SelectableTextBlock { [!TextBlock.TextProperty] = new Binding(nameof(Row.Text)) },
                },
            }));
            window.Content = host;
            window.Show();

            host.ItemsSource = new[] { new Row("first row") };
            SharedUi.Settle(window);
            var control = Assert.Single(host.GetRealizedContainers());
            var viewer = control.GetVisualDescendants().OfType<ScrollViewer>().Single();
            var text = Assert.Single(control.GetVisualDescendants().OfType<SelectableTextBlock>());
            viewer.Offset = new Vector(0, 200);
            text.SelectionStart = 0;
            text.SelectionEnd = 3;
            SharedUi.Settle(window);
            Assert.True(viewer.Offset.Y > 0);
            Assert.True(text.SelectionEnd > 0);

            host.ItemsSource = Array.Empty<Row>();
            SharedUi.Settle(window);
            Assert.Null(control.DataContext);

            host.ItemsSource = new[] { new Row("second row") };
            SharedUi.Settle(window);
            var reused = Assert.Single(host.GetRealizedContainers());
            Assert.Same(control, reused);
            var again = Assert.Single(reused.GetVisualDescendants().OfType<SelectableTextBlock>());
            Assert.Equal(new Vector(0, 0), reused.GetVisualDescendants().OfType<ScrollViewer>().Single().Offset);
            Assert.True(
                again.SelectionStart == 0 && again.SelectionEnd == 0,
                $"selection came back as {again.SelectionStart}..{again.SelectionEnd} after reuse");
            Assert.Equal("second row", again.Text);
        }
        finally
        {
            TranscriptPanel.PoolEnabled = true;
            window.Close();
        }

        return Task.CompletedTask;
    });

    private static TranscriptListView Host(IDataTemplate template) => new() { ItemTemplate = template };

    private static FuncDataTemplate<Row> Text() =>
        new((_, _) => new TextBlock { [!TextBlock.TextProperty] = new Binding(nameof(Row.Text)) });
}
