using System.Xml.Linq;
using Forge.App.Services;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The colour preprocessor between Mermaider and Svg.Skia. The regression these tests pin: a diagram with a
/// database-shaped node (the cylinder of <c>A[("…")]</c>) failed to render with "unknown variable --_line", because
/// Mermaider writes its fills as <c>color-mix()</c> over internal custom properties that exist only as declarations in
/// the SVG's own <c>&lt;style&gt;</c> block, which the resolver never read.
/// </summary>
public sealed class MermaidSvgColorsTests
{
    /// <summary>
    /// The palette Mermaider receives: the light theme's own WindowBackground / TextPrimary / BrandAction / TextMuted /
    /// SurfaceSubtle / Border / TextMuted tokens, spelled out so the expected hex values below are absolute rather than
    /// relative to whatever the palette happens to hold.
    /// </summary>
    private static MermaidPalette Palette => new("#FAFAFD", "#202020", "#0063C1", "#63646B", "#F0F0F3", "#E4E5E6", "#63646B");

    /// <summary>
    /// forge-app-tokens R1: the fallback a host without theme resources gets has to be the palette those tokens spell, or a
    /// diagram drawn before the tree is attached paints colours nothing else in the app has. Read out of the Light
    /// dictionary itself - comparing the fallback against a second literal copied into this file would pass while both drifted.
    /// </summary>
    // forge-app-tokens/R1
    [Fact]
    public void The_fallback_palette_is_the_light_theme_tokens()
    {
        var light = XDocument.Load(Path.Combine(RepositoryRoot, "src/Forge.App/Resources/Tokens.axaml"))
            .Descendants()
            .Where(static element => element.Name.LocalName == "ResourceDictionary.ThemeDictionaries")
            .Elements()
            .Single(static theme => (string?)theme.Attribute(XName.Get("Key", XamlNamespace)) == "Light");

        string Colour(string key) =>
            Assert.Single(light.Elements(), element => (string?)element.Attribute(XName.Get("Key", XamlNamespace)) == key)
                .Attribute("Color")?.Value ?? throw new InvalidOperationException("no Color on " + key);

        // The seven the palette reads, in MermaidPalette.FromTheme's order.
        Assert.Equal(
            new MermaidPalette(
                Colour("WindowBackgroundBrush"),
                Colour("TextPrimaryBrush"),
                Colour("BrandActionBrush"),
                Colour("TextMutedBrush"),
                Colour("SurfaceSubtleBrush"),
                Colour("BorderBrush"),
                Colour("TextMutedBrush")),
            MermaidPalette.Fallback);
    }

    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly string RepositoryRoot = FindRepositoryRoot();

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Forge.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("no Forge.slnx above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void Database_shape_mix_resolves_the_style_declared_line_variable()
    {
        var svg = """
            <svg xmlns="http://www.w3.org/2000/svg" style="--bg:#FAFAFD;--fg:#202020;--line:#63646B;--accent:#0063C1;--muted:#63646B;--surface:#F0F0F3;--border:#E4E5E6">
            <style>
              svg {
                --_line: var(--line, color-mix(in srgb, var(--fg) 50%, var(--bg)));
              }
            </style>
            <rect x="16" y="23" width="143" height="42" fill="color-mix(in srgb, var(--_line) 11%, var(--bg))" stroke="color-mix(in srgb, var(--_line) 74%, var(--fg))" />
            </svg>
            """;

        var ok = MermaidSvgColors.TryResolve(svg, Palette, out var resolved, out var problem);

        Assert.True(ok, problem);
        // #63646B (the palette's line) at 11% into #FAFAFD, and at 74% into #202020: the exact colours Svg.Skia
        // must paint, computed by hand from the CSS color-mix rules the evaluator implements.
        Assert.Contains("fill=\"#E9EAED\"", resolved);
        Assert.Contains("stroke=\"#525258\"", resolved);
        Assert.DoesNotContain("color-mix(", resolved);
    }

    [Fact]
    public void A_declaration_whose_value_is_a_mix_resolves_through_the_nested_mix()
    {
        var svg = """
            <svg xmlns="http://www.w3.org/2000/svg" style="--bg:#FAFAFD;--fg:#202020;--line:#63646B;--accent:#0063C1;--muted:#63646B;--surface:#F0F0F3;--border:#E4E5E6">
            <style>
              svg {
                --_line-soft: color-mix(in srgb, var(--fg) 14%, var(--bg));
              }
            </style>
            <rect x="16" y="23" width="143" height="42" fill="color-mix(in srgb, var(--_line-soft) 100%, var(--bg))" />
            </svg>
            """;

        var ok = MermaidSvgColors.TryResolve(svg, Palette, out var resolved, out var problem);

        Assert.True(ok, problem);
        // --_line-soft is #DBDBDE (fg at 14% into bg); carrying it at 100% through the outer mix keeps it unchanged.
        Assert.Contains("fill=\"#DBDBDE\"", resolved);
    }

    [Fact]
    public void A_cycle_of_style_declarations_is_cut_off_by_the_nesting_limit()
    {
        var svg = """
            <svg xmlns="http://www.w3.org/2000/svg" style="--bg:#FAFAFD;--fg:#202020;--line:#63646B;--accent:#0063C1;--muted:#63646B;--surface:#F0F0F3;--border:#E4E5E6">
            <style>
              svg {
                --a: var(--b);
                --b: var(--a);
              }
            </style>
            <rect x="16" y="23" width="143" height="42" fill="color-mix(in srgb, var(--a) 10%, var(--bg))" />
            </svg>
            """;

        var ok = MermaidSvgColors.TryResolve(svg, Palette, out _, out var problem);

        Assert.False(ok);
        Assert.Contains("nest too deep", problem);
    }
}
