using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The tree row surface is shared by the project tree and the changed-files tree, and the two use it for different marks:
/// the project tree paints the row the user picked, the changed-files tree paints the file the editor has open through
/// `active-row`. Dropping that class as "the second highlight of the project tree" takes the changed-files mark with it,
/// and nothing in the changed-files view says so — the row just stops being highlighted.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TreeRowHighlightTests
{
    [Fact]
    public Task A_changed_file_row_marks_the_file_the_editor_has_open() => SharedUi.RunAsync(() =>
    {
        var styles = Assert.IsAssignableFrom<Styles>(
            AvaloniaXamlLoader.Load(new Uri("avares://Forge.App/Resources/TreeStyles.axaml")));
        var open = new Border { Classes = { "tree-row-content", "active-row" } };
        var plain = new Border { Classes = { "tree-row-content" } };
        var window = new Window
        {
            Width = 320,
            Height = 160,
            Content = new StackPanel { Children = { open, plain } },
        };
        window.Styles.Add(styles);
        window.Show();
        SharedUi.Settle(window);

        // The mark is one row's fill, so it has to resolve to a real colour, not the transparent base the plain row keeps.
        var mark = Assert.IsAssignableFrom<ISolidColorBrush>(open.Background);
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(plain.Background).Color);
        Assert.NotEqual(Colors.Transparent, mark.Color);

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>
    /// The changed-files row that is BOTH open and picked: `FilesToolView` puts `active-row` and `picked` on one Border, so
    /// the row reads whichever of the two blocks <c>TreeStyles.axaml</c> declares last. That makes declaration order the
    /// contract - put `picked` above `active-row` and the dock's commit scope silently turns into the open-file fill. The
    /// strong step is what keeps a picked row distinguishable from a plain selection, so this pins the strong step, not just
    /// "a colour".
    /// </summary>
    // forge-app-tokens/R1
    [Fact]
    public Task A_row_that_is_both_open_and_picked_paints_the_strong_step() => SharedUi.RunAsync(() =>
    {
        var styles = Assert.IsAssignableFrom<Styles>(
            AvaloniaXamlLoader.Load(new Uri("avares://Forge.App/Resources/TreeStyles.axaml")));
        var both = new Border { Classes = { "tree-row-content", "active-row", "picked" } };
        var openOnly = new Border { Classes = { "tree-row-content", "active-row" } };
        var window = new Window
        {
            Width = 320,
            Height = 160,
            RequestedThemeVariant = ThemeVariant.Light,
            Content = new StackPanel { Children = { both, openOnly } },
        };
        window.Styles.Add(styles);
        window.Show();
        SharedUi.Settle(window);

        // Look the tokens up through the window like every other colour test does: the theme dictionaries resolve through
        // the Application, so reading them off this window's own Resources would find nothing.
        Assert.Equal(ColorOf("SurfaceSelectedStrongBrush", window, ThemeVariant.Light), ColorOf((IBrush)both.Background!));

        // And the open-only row is still the plain selection surface, so the two states remain two - which is the point:
        // the same Border carrying both classes must not paint the open-file fill.
        Assert.Equal(ColorOf("SurfaceSelectedBrush", window, ThemeVariant.Light), ColorOf((IBrush)openOnly.Background!));
        Assert.NotEqual(ColorOf((IBrush)both.Background!), ColorOf((IBrush)openOnly.Background!));

        window.Close();
        return Task.CompletedTask;
    });

    private static Color ColorOf(string key, Visual anchor, ThemeVariant variant)
    {
        Assert.True(anchor.TryFindResource(key, variant, out var value), "missing resource: " + key + " (" + variant + ")");
        return ColorOf(Assert.IsAssignableFrom<IBrush>(value));
    }

    private static Color ColorOf(IBrush brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
}
