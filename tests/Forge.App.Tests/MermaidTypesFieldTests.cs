using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.VisualTree;
using Forge.App.Preferences;
using Forge.App.Settings;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The chat page's Mermaid type field: the same tag field as the font chain, but a pick is a toggle - a chosen type shows as a
/// tag and its picker row wears the selected fill, and picking the same row again takes both away.
/// </summary>
[Collection("forge-app-ui")]
public sealed class MermaidTypesFieldTests
{
    [Fact]
    public Task Picking_a_type_shows_a_tag_and_picking_it_again_drops_it() => SharedUi.RunAsync(() =>
    {
        var preferences = new AppPreferences { ChatMermaidDiagramTypes = "flowchart" };
        var field = new TagField { DataContext = new MermaidTypesFieldViewModel(preferences) };
        var window = Pane(field);

        var frame = field.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("font-field"));
        var popup = field.GetLogicalDescendants().OfType<Popup>().Single();
        Click(window, frame);
        Assert.True(popup.IsOpen);

        var rows = ((Control)popup.Child!).GetVisualDescendants().OfType<MenuRow>().ToArray();
        var sequence = rows.Single(row => ((ITagItem)row.DataContext!).Name == "sequence");
        Assert.DoesNotContain("selected", sequence.Classes);
        Assert.NotSame(Resource(window, "SurfaceSelectedBrush"), sequence.Background);

        sequence.RaiseEvent(new RoutedEventArgs(MenuRow.ClickEvent));
        SharedUi.Settle(window);

        // A pick adds a tag, paints the row as chosen and rewrites the stored list in the table's order.
        Assert.Equal("flowchart,sequence", preferences.ChatMermaidDiagramTypes);
        Assert.Contains("selected", sequence.Classes);
        Assert.Same(Resource(window, "SurfaceSelectedBrush"), sequence.Background);
        Assert.Equal(["flowchart", "sequence"], TagNames(field));

        // The second pick on the same row is the removal: tag, row state and stored list all go back.
        sequence.RaiseEvent(new RoutedEventArgs(MenuRow.ClickEvent));
        SharedUi.Settle(window);
        Assert.Equal("flowchart", preferences.ChatMermaidDiagramTypes);
        Assert.DoesNotContain("selected", sequence.Classes);
        Assert.Equal(["flowchart"], TagNames(field));

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>The tags the field draws, in order: one tag border per chosen value.</summary>
    private static string[] TagNames(TagField field) =>
        [.. field.GetVisualDescendants().OfType<Border>()
            .Where(border => border.Classes.Contains("font-tag"))
            .Select(border => border.GetVisualDescendants().OfType<TextBlock>().First().Text!)];

    private static void Click(Window window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(centre);
        window.MouseDown(centre!.Value, MouseButton.Left);
        window.MouseUp(centre!.Value, MouseButton.Left);
    }

    private static Window Pane(Control content)
    {
        var window = new Window { Width = 900, Height = 700, Content = content };
        window.Styles.Add(new StyleInclude(new Uri("avares://Forge.App/"))
        {
            Source = new Uri("avares://Forge.App/Resources/ChromeStyles.axaml"),
        });
        window.Show();
        SharedUi.Settle(window);
        return window;
    }

    /// <summary>The named resource of the window's current theme; a missing key fails here instead of comparing two nulls.</summary>
    private static object Resource(Visual anchor, string key)
    {
        Assert.True(anchor.TryFindResource(key, anchor.ActualThemeVariant, out var value), "missing resource: " + key);
        return value!;
    }
}
