using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.Workspace;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A band row (<c>Border.band</c>) is the inspector's one horizontal chrome row, and the changes view's top bar is the same
/// row. Everything a band holds is a 24 px box centred in it, so the bands read at one margin: the same <c>Button.tab</c>
/// used to be stretched to the full 28 px by two bands' grids and centred at 24 px by the third one's stack panel, and the
/// three rows then had no margin in common (SPEC, 「控件形态 › 带行」).
/// </summary>
[Collection("forge-app-ui")]
public sealed class BandRowGeometryTests
{
    [Fact]
    public Task Every_band_holds_its_controls_at_one_24px_box_with_equal_margins() => SharedUi.RunAsync(() =>
    {
        using var panel = new FilesPanelViewModel(new GitCli(), _ => { }, _ => { }, _ => { });
        var files = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
        files.Show();
        SharedUi.Settle(files);

        var review = new ChangesViewModel(new GitCli(), new FakeTurnCheckpointStore());
        var changes = new Window { Width = 1200, Height = 600, Content = new ChangesView { DataContext = review } };
        changes.Show();
        SharedUi.Settle(changes);

        var bands = 0;
        var boxes = 0;
        foreach (var window in new[] { files, changes })
        {
            foreach (var band in window.GetVisualDescendants().OfType<Border>()
                         .Where(border => border.Classes.Contains("band") && border.IsVisible))
            {
                bands++;
                Assert.Equal(28, band.Bounds.Height);
                foreach (var box in BoxesOf(band).Where(box => box.IsEffectivelyVisible))
                {
                    boxes++;
                    Assert.Equal(24, box.Bounds.Height);
                    var top = box.TranslatePoint(default, band)!.Value.Y;
                    var bottom = band.Bounds.Height - (top + box.Bounds.Height);
                    Assert.Equal(top, bottom, 1);
                }
            }
        }

        // Both rows really drew: the files panel's scope row and the changes view's top bar.
        Assert.True(bands >= 2, $"expected at least the two bands, found {bands}");
        Assert.True(boxes >= 6, $"expected the bands' tabs, icons and pickers, found {boxes}");

        files.Close();
        changes.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_changes_view_top_bar_is_the_band_and_its_footer_wears_the_same_fill() => SharedUi.RunAsync(() =>
    {
        var review = new ChangesViewModel(new GitCli(), new FakeTurnCheckpointStore());
        var window = new Window { Width = 1200, Height = 600, Content = new ChangesView { DataContext = review } };
        window.Show();
        SharedUi.Settle(window);

        var band = Assert.Single(
            window.GetVisualDescendants().OfType<Border>(),
            border => border.Classes.Contains("band"));
        Assert.Equal(28, band.Bounds.Height);
        Assert.Equal(Color(Resource(window, "PanelBandBrush")), Color(band.Background));

        // The footer keeps its own height (it carries 28 px buttons) but sits on the same band.
        var footer = Assert.Single(
            window.GetVisualDescendants().OfType<Border>(),
            border => border.Classes.Contains("changes-bar"));
        Assert.Equal(Color(Resource(window, "PanelBandBrush")), Color(footer.Background));

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>The controls a band lays out: its tabs, its icon boxes, its toggle and its pickers.</summary>
    private static IEnumerable<Control> BoxesOf(Border band) =>
        band.GetVisualDescendants().OfType<Control>().Where(control =>
            control.Classes.Contains("tab")
            || control.Classes.Contains("band-icon")
            || control.Classes.Contains("band-toggle")
            || control.Classes.Contains("change-picker"));

    private static ISolidColorBrush Resource(Control context, string key) =>
        context.TryFindResource(key, context.ActualThemeVariant, out var value) && value is ISolidColorBrush brush
            ? brush
            : throw new InvalidOperationException("no resource " + key);

    private static Color Color(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
}
