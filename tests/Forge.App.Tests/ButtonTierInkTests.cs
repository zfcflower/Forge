using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Forge.App.Views;
using Forge.App.Workbench.Controls;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// One ink per tier, in every state (see src/Forge.App/SPEC.md, 「控件形态 › 按钮」: 状态只换底色与边框). Fluent's own
/// <c>:pointerover</c>/<c>:pressed</c>/<c>:disabled</c> rules repaint the content presenter's fill, edge <em>and ink</em> on top
/// of the template binding, so a tier that names only the fill in those states hands the label — and every icon inside it,
/// which inherits from the presenter — back to Fluent's body ink. That is what a brand button used to show on hover: white
/// words beside a near-black glyph, or dark words on the brand fill.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ButtonTierInkTests
{
    private static readonly string[] PseudoStates = ["", ":pointerover", ":pressed"];

    /// <summary>Each tier of the one button system and the ink it keeps in all three states.</summary>
    private static readonly (string Tier, string Ink)[] Tiers =
    [
        ("primary", "TextOnBrandFillBrush"),
        ("tinted", "BrandActionBrush"),
        ("ghost", "TextPrimaryBrush"),
        ("outline", "TextPrimaryBrush"),
        ("flat", "TextSecondaryBrush"),
        ("icon", "TextPrimaryBrush"),
        ("link", "BrandActionBrush"),
    ];

    [Fact]
    public Task Every_tier_keeps_its_ink_on_hover_and_press_in_both_themes() => SharedUi.RunAsync(() =>
    {
        var app = Application.Current!;
        var restore = app.RequestedThemeVariant;
        var failures = new List<string>();
        try
        {
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                app.RequestedThemeVariant = variant;
                foreach (var (tier, ink) in Tiers)
                {
                    // A label that is a TextBlock and a glyph beside it: the two shapes that do not take their colour from the
                    // presenter directly (the TextBlock from the app's own text style, the glyph from inheritance).
                    var label = new TextBlock { Text = "label" };
                    var icon = new FluentIcon();
                    var button = new Button
                    {
                        Classes = { tier },
                        Content = new StackPanel
                        {
                            Orientation = Avalonia.Layout.Orientation.Horizontal,
                            Children = { icon, label },
                        },
                    };
                    var window = DialogFrame.Create("tiers", 320, new StackPanel { Children = { button } });
                    window.Show();
                    SharedUi.Settle(window);

                    var presenter = Face(button);
                    var expected = Color(Resource(ink, variant));

                    foreach (var state in PseudoStates)
                    {
                        ((IPseudoClasses)button.Classes).Set(":pointerover", state == ":pointerover");
                        ((IPseudoClasses)button.Classes).Set(":pressed", state == ":pressed");
                        SharedUi.Settle(window);

                        Check(failures, $"{variant} {tier}{state} presenter", expected, Color(presenter.Foreground));
                        Check(failures, $"{variant} {tier}{state} label", expected, Color(label.Foreground));
                        Check(failures, $"{variant} {tier}{state} icon", expected, Color(icon.Foreground));
                    }

                    window.Close();
                }
            }
        }
        finally
        {
            app.RequestedThemeVariant = restore;
        }

        Assert.Empty(failures);
        return Task.CompletedTask;
    });

    /// <summary>
    /// A toggle wears a tier (a <c>ToggleButton</c> matches the <c>Button</c> selectors) and says what "on" looks like: the
    /// brand tint and edge the app already uses for a chosen segment — never Fluent's toggle chrome.
    /// </summary>
    [Fact]
    public Task A_toggle_wears_a_tier_and_its_on_state_is_the_brand_tint() => SharedUi.RunAsync(() =>
    {
        var app = Application.Current!;
        var restore = app.RequestedThemeVariant;
        try
        {
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                app.RequestedThemeVariant = variant;
                var toggle = new ToggleButton { Classes = { "outline" }, Content = "Aa" };
                var window = DialogFrame.Create("toggle", 320, new StackPanel { Children = { toggle } });
                window.Show();
                SharedUi.Settle(window);

                var presenter = Face(toggle);
                Assert.Equal(Color(Resource("CardBackgroundBrush", variant)), Color(presenter.Background));
                // The outlined tier's frame, in both states: a thickness of 0 leaves the border colours above and below
                // painted but invisible, which is what the collection chips wore before the theme named its width.
                Assert.Equal(new Thickness(1), presenter.BorderThickness);
                Assert.Equal(Color(Resource("BorderBrush", variant)), Color(presenter.BorderBrush));

                toggle.IsChecked = true;
                SharedUi.Settle(window);
                Assert.Equal(Color(Resource("BrandTintBrush", variant)), Color(presenter.Background));
                Assert.Equal(Color(Resource("BrandInteractiveBrush", variant)), Color(presenter.BorderBrush));
                Assert.Equal(new Thickness(1), presenter.BorderThickness);

                window.Close();
            }
        }
        finally
        {
            app.RequestedThemeVariant = restore;
        }

        return Task.CompletedTask;
    });

    /// <summary>
    /// A toggle must wear a class a <c>ToggleButton</c> alias answers. Avalonia's type selector matches derived types, so a
    /// <c>ToggleButton</c> carrying <c>ghost</c>/<c>icon</c> is handed the Button theme and silently loses its checked state —
    /// "on" and "off" then look identical. Only <c>outline</c> has a <c>ToggleButton</c> alias (ForgeToggleButton).
    /// </summary>
    [Fact]
    public void A_toggle_never_wears_a_button_only_tier()
    {
        var root = FindRepositoryRoot();
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.axaml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (Match match in Regex.Matches(text, @"<ToggleButton\s([^>]*?)/?>", RegexOptions.Singleline))
            {
                var classes = System.Text.RegularExpressions.Regex.Match(match.Groups[1].Value, "Classes=\"([^\"]*)\"");
                if (!classes.Success)
                {
                    continue;
                }

                var worn = classes.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (worn.Intersect(["primary", "ghost", "icon", "tinted", "flat"], StringComparer.Ordinal).Any())
                {
                    var line = text[..match.Index].Count(character => character == '\n') + 1;
                    offenders.Add($"{Path.GetRelativePath(root, file)}:{line} {string.Join(' ', worn)}");
                }
            }
        }

        Assert.Empty(offenders);
    }

    /// <summary>
    /// The same rule as the runtime test above, checked without a window: any button style that paints the face in a
    /// hover/press state has to name the ink of that state too, because otherwise Fluent's own state rule supplies it. Rows and
    /// menu entries are covered by the same rule — their ink is body ink in all three states.
    /// </summary>
    [Fact]
    public void A_button_state_that_paints_the_face_also_names_its_ink()
    {
        var root = FindRepositoryRoot();
        var offenders = new List<string>();
        foreach (var (path, selector, body, theme) in Styles(root))
        {
            if (!selector.Contains(":pointerover", StringComparison.Ordinal) && !selector.Contains(":pressed", StringComparison.Ordinal))
            {
                continue;
            }

            // Two shapes carry a button state: a class style on a Button (`Button.primary:pointerover`) and the nested style
            // of a button ControlTheme (`^:pointerover /template/ ...`; TextBox and spinner themes have their own `^` rules and
            // are none of this test's business).
            var isTierState = selector.StartsWith('^', StringComparison.Ordinal) && theme is "Button" or "ToggleButton" or "RepeatButton";
            if (!isTierState && !Regex.IsMatch(selector, @"(^|[ ,>])(Button|ToggleButton|RepeatButton)([.:]|$)"))
            {
                continue;
            }

            if (!body.Contains("Property=\"Background\"", StringComparison.Ordinal) &&
                !body.Contains("Property=\"BorderBrush\"", StringComparison.Ordinal))
            {
                continue;
            }

            if (!body.Contains("Property=\"Foreground\"", StringComparison.Ordinal))
            {
                offenders.Add($"{path}: {selector}");
            }
        }

        Assert.Empty(offenders);
    }

    /// <summary>
    /// No button in a view falls back to Fluent's own chrome (SPEC, 「控件形态 › 按钮」: 界面上不留没挂档位的 Fluent 默认按钮).
    /// A <c>&lt;Button.Flyout&gt;</c> property element is not a button, so only a tag that ends right after its name counts.
    /// </summary>
    [Fact]
    public void Every_button_in_a_view_carries_a_class()
    {
        var root = FindRepositoryRoot();
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.axaml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (Match match in Regex.Matches(text, "<(Button|ToggleButton)[\\s>]"))
            {
                var end = text.IndexOf('>', match.Index);
                if (end < 0 || text[match.Index..(end + 1)].Contains("Classes=", StringComparison.Ordinal))
                {
                    continue;
                }

                var line = text[..match.Index].Count(character => character == '\n') + 1;
                offenders.Add($"{Path.GetRelativePath(root, file)}:{line}");
            }
        }

        Assert.Empty(offenders);
    }

    /// <summary>
    /// The disabled state has the same problem as hover and press: Fluent paints its own disabled fill, edge and ink onto the
    /// presenter, so a tier that fades itself to 45 % has to name those three again — otherwise the fade fades a grey Fluent
    /// box. Checked per theme (a ControlTheme's <c>^:disabled</c> and its <c>^:disabled /template/</c> rule) and per class for
    /// the row/menu buttons that still live in class-based styles.
    /// </summary>
    [Fact]
    public void A_disabled_button_names_its_own_fill_and_ink()
    {
        var root = FindRepositoryRoot();
        var offenders = new List<string>();
        foreach (var (path, selector, body, theme) in Styles(root))
        {
            var faded = selector.Contains(":disabled", StringComparison.Ordinal) && !selector.Contains("/template/", StringComparison.Ordinal);
            if (!faded || !body.Contains("Property=\"Opacity\"", StringComparison.Ordinal))
            {
                continue;
            }

            // A ControlTheme's own template is ours (PART_Face), so Fluent cannot repaint its presenter: Opacity alone is the
            // whole disabled look there. A class-based tier still wears Fluent's template, so it must name the presenter.
            if (theme is not null)
            {
                continue;
            }

            // The presenter rule that must exist beside it: same root (a theme's `^` or a class), same state, the part.
            var root0 = selector.StartsWith('^', StringComparison.Ordinal)
                ? "^"
                : Regex.Match(selector, @"(?:Button|ToggleButton|RepeatButton)\.[\w.-]+").Value;
            var expected = root0 + ":disabled /template/ ContentPresenter";
            if (!Styles(root).Any(style => style.Selector.StartsWith(expected, StringComparison.Ordinal) && style.Theme == theme))
            {
                offenders.Add($"{path}: {selector}");
            }
        }

        Assert.Empty(offenders);
    }

    /// <summary>
    /// The tiers' one template may only name its own part: a <c>PART_ContentPresenter</c> in there would hand the states back
    /// to Fluent's <c>Button:pointerover /template/ ContentPresenter#PART_ContentPresenter</c> rules.
    /// </summary>
    [Fact]
    public void The_button_template_uses_its_own_part_name()
    {
        var root = FindRepositoryRoot();
        var sheet = File.ReadAllText(Path.Combine(root, "src", "Forge.App", "Resources", "Buttons.axaml"));
        Assert.Contains("x:Name=\"PART_Face\"", sheet, StringComparison.Ordinal);
        Assert.DoesNotContain("PART_ContentPresenter", sheet, StringComparison.Ordinal);
    }

    private static IEnumerable<(string Path, string Selector, string Body, string? Theme)> Styles(string root)
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.axaml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            var relative = Path.GetRelativePath(root, file);

            // A ControlTheme's nested styles belong to that theme: `^` is rooted at its TargetType.
            foreach (Match theme in Regex.Matches(text, "<ControlTheme[^>]*TargetType=\"(?<target>[^\"]+)\"[^>]*>(?<body>.*?)</ControlTheme>", RegexOptions.Singleline))
            {
                var target = theme.Groups["target"].Value;
                foreach (Match nested in Regex.Matches(theme.Groups["body"].Value, "<Style Selector=\"(?<selector>[^\"]+)\">(?<body>.*?)</Style>", RegexOptions.Singleline))
                {
                    yield return (relative, nested.Groups["selector"].Value, nested.Groups["body"].Value, target);
                }
            }

            // Everything else is a flat style; the `^` ones were yielded with their theme above.
            foreach (Match match in Regex.Matches(text, "<Style Selector=\"(?<selector>[^\"]+)\">(?<body>.*?)</Style>", RegexOptions.Singleline))
            {
                if (!match.Groups["selector"].Value.StartsWith('^', StringComparison.Ordinal))
                {
                    yield return (relative, match.Groups["selector"].Value, match.Groups["body"].Value, null);
                }
            }
        }
    }

    /// <summary>The painted face: a tier's own <c>PART_Face</c>, or Fluent's presenter for the two class-styled non-tiers.</summary>
    private static ContentPresenter Face(Button button) =>
        button.GetVisualDescendants().OfType<ContentPresenter>()
            .First(candidate => candidate.Name is "PART_Face" or "PART_ContentPresenter");

    private static void Check(List<string> failures, string what, Color? expected, Color? actual)
    {
        if (expected != actual)
        {
            failures.Add($"{what}: expected {expected}, got {actual}");
        }
    }

    private static IBrush? Resource(string key, ThemeVariant variant)
    {
        var app = Application.Current!;
        return app.TryFindResource(key, variant, out var found) ? found as IBrush : null;
    }

    private static Color? Color(IBrush? brush) => (brush as ISolidColorBrush)?.Color;

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Forge.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Forge.slnx above {AppContext.BaseDirectory}.");
    }
}
