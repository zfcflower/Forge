using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The table's own two row states. A pressed row wears the brand tint and a selected one the selection surface - the same
/// pale tint the editable cells of the model metadata table wear, so one family says "this is the row / cell you are acting
/// on" and there is no second hue for it. The mapping is a set of resource aliases in
/// <c>Resources/Tokens.axaml</c>, so what this pins is that the framework's keys resolve to Forge's tokens <em>in the theme
/// they are read in</em> - a copied colour would pass a visual check and still drift, and a dark dictionary that copied the
/// light values instead of aliasing them would read as a white row.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TableStateColorTests
{
    [Theory]
    [InlineData("Light", "#ffedf4fb", "#ffe5f0fa", "#ffd9e8fa")]
    [InlineData("Dark", "#ff16262e", "#ff1e2c33", "#ff24363f")]
    public Task Row_press_and_selection_alias_the_selection_tokens(string theme, string tint, string selected, string strong) =>
        SharedUi.RunAsync(() =>
        {
            var window = new Window();
            var variant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
            IBrush Shared(string key) => Resource(window, key, variant);

            // Pressed (not selected) is the pale tint the editable cells wear; selection is the deeper step, and its
            // pointer-over / pressed variants step up together to the strong selection step. Aliasing - not equal colours -
            // is the point.
            Assert.Same(Shared("BrandTintBrush"), Shared("TableViewRowBackgroundPressed"));
            Assert.Same(Shared("SurfaceSelectedBrush"), Shared("TableViewRowBackgroundSelected"));
            Assert.Same(Shared("SurfaceSelectedStrongBrush"), Shared("TableViewRowBackgroundSelectedPointerOver"));
            Assert.Same(Shared("SurfaceSelectedStrongBrush"), Shared("TableViewRowBackgroundSelectedPressed"));

            // And the three tokens themselves, in this theme's own dictionary.
            Assert.Equal(tint, Hex(Shared("BrandTintBrush")));
            Assert.Equal(selected, Hex(Shared("SurfaceSelectedBrush")));
            Assert.Equal(strong, Hex(Shared("SurfaceSelectedStrongBrush")));
            return Task.CompletedTask;
        });

    private static IBrush Resource(Visual anchor, string key, ThemeVariant variant)
    {
        Assert.True(anchor.TryFindResource(key, variant, out var value), "missing resource: " + key + " (" + variant + ")");
        return Assert.IsAssignableFrom<IBrush>(value);
    }

    /// <summary>The brush's colour as Avalonia writes it: <c>#aarrggbb</c>, lower case.</summary>
    private static string Hex(IBrush brush) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color.ToString();
}
