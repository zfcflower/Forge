using System.Text.RegularExpressions;
using Forge.App.Services;
using MermaidKinds = Mermaider.Models.DiagramTypes;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Mermaider writes its four text steps as <c>rem</c> unless it is told a size, and Svg.Skia cannot convert a <c>rem</c> value at
/// all: it drops the <c>font-size</c> and draws every label at its own default, a warning per label in the log. The render asks
/// for pixels instead, and the preprocessor hands those pixel values to Skia inlined on each label rather than as CSS
/// custom properties in a dropped style block. This pins the SVG that actually reaches Skia. (forge-app-sessions/R8)
/// </summary>
public sealed class MermaidFontSizeTests
{
    [Fact]
    public async Task The_svg_handed_to_skia_carries_pixel_font_sizes()
    {
        var service = new MermaidRenderService();
        var request = new MermaidRenderRequest(
            "graph TD\n  A --> B",
            MermaidPalette.Fallback,
            MermaidKinds.Flowchart,
            TimeSpan.FromSeconds(10));

        var rendered = await service.RenderAsync(request, TestContext.Current.CancellationToken);

        var svg = Assert.IsType<MermaidPicture>(rendered.Picture).Svg;
        Assert.NotNull(svg);
        Assert.DoesNotContain("rem", svg, StringComparison.Ordinal);
        Assert.Equal(
            ["14px"],
            Regex.Matches(svg, "font-size=\"([^\"]+)\"").Select(static match => match.Groups[1].Value).Distinct());
    }
}
