using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The table's own two row states. Pressing a row and selecting it are the Tiffany accent the user asked for (a second
/// hue beside the brand mint: the mint says "ours", the blue says "the row you are acting on"), and the same pale tint marks
/// the editable cells of the model metadata table. The mapping is a set of resource aliases in
/// <c>Resources/Tokens.axaml</c>, so what this pins is that the framework's keys resolve to Forge's tokens <em>in the theme
/// they are read in</em> - a copied colour would pass a visual check and still drift, and a dark dictionary that copied the
/// light values instead of aliasing them would read as a white row.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TableStateColorTests
{
    [Theory]
    [InlineData("Light", "#bfe7f6f8", "#ffcfecf1", "#ffbfe5ec")]
    [InlineData("Dark", "#b3103036", "#ff14424a", "#ff1a5158")]
    public Task Row_press_and_selection_alias_the_tiffany_tokens(string theme, string tint, string selected, string strong) =>
        SharedUi.RunAsync(() =>
        {
            var window = new Window();
            var variant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
            IBrush Shared(string key) => Resource(window, key, variant);

            // Pressed (not selected) is the pale tint the editable cells wear; selection is the deeper step, and its
            // pointer-over / pressed variants step up together. Aliasing - not equal colours - is the point.
            Assert.Same(Shared("TiffanyTintBrush"), Shared("TableViewRowBackgroundPressed"));
            Assert.Same(Shared("TiffanySelectionBrush"), Shared("TableViewRowBackgroundSelected"));
            Assert.Same(Shared("TiffanySelectionStrongBrush"), Shared("TableViewRowBackgroundSelectedPointerOver"));
            Assert.Same(Shared("TiffanySelectionStrongBrush"), Shared("TableViewRowBackgroundSelectedPressed"));

            // And the three tokens themselves, in this theme's own dictionary.
            Assert.Equal(tint, Hex(Shared("TiffanyTintBrush")));
            Assert.Equal(selected, Hex(Shared("TiffanySelectionBrush")));
            Assert.Equal(strong, Hex(Shared("TiffanySelectionStrongBrush")));
            return Task.CompletedTask;
        });

    [Fact]
    public Task On_light_the_three_steps_go_from_palest_pressed_to_deepest_selected() => SharedUi.RunAsync(() =>
    {
        // The states are ordered rather than swapped: pressed is paler than selected, and selected+pointerover is deeper.
        // (On dark the same three steps are lighter than the panel body instead of darker, so their depth is theirs.)
        var window = new Window();
        var tint = ColorOf(window, "TiffanyTintBrush");
        var selected = ColorOf(window, "TiffanySelectionBrush");
        var strong = ColorOf(window, "TiffanySelectionStrongBrush");

        Assert.True(Luminance(tint) > Luminance(selected), "the pressed tint is paler than a selected row");
        Assert.True(Luminance(selected) > Luminance(strong), "selected+pointerover is deeper than selected");
        return Task.CompletedTask;
    });

    private static Color ColorOf(Visual anchor, string key) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(Resource(anchor, key, ThemeVariant.Light)).Color;

    private static IBrush Resource(Visual anchor, string key, ThemeVariant variant)
    {
        Assert.True(anchor.TryFindResource(key, variant, out var value), "missing resource: " + key + " (" + variant + ")");
        return Assert.IsAssignableFrom<IBrush>(value);
    }

    /// <summary>The brush's colour as Avalonia writes it: <c>#aarrggbb</c>, lower case.</summary>
    private static string Hex(IBrush brush) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color.ToString();

    private static double Luminance(Color color) => (0.2126 * color.R) + (0.7152 * color.G) + (0.0722 * color.B);
}
