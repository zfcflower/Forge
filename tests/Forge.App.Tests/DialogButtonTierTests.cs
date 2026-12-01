using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The two tiers a code-built prompt is allowed to show (see src/Forge.App/SPEC.md, 「控件形态 › 按钮」): one
/// borderless brand-filled action and the outlined light tier for cancel. The prompts of the shell are built in code —
/// <c>ConfirmAsync</c>, <c>PromptTextAsync</c>, the notice, the handover and the fork — and a window's styles stop at that
/// window's own tree, so the frame has to bring the sheet with it or the footer silently becomes Fluent's unclassed button.
/// </summary>
[Collection("forge-app-ui")]
public sealed class DialogButtonTierTests
{
    [Fact]
    public Task A_prompt_footer_shows_one_filled_action_and_an_outlined_cancel() => SharedUi.RunAsync(() =>
    {
        var confirm = DialogFrame.Action("confirm");
        var cancel = DialogFrame.Cancel("cancel");
        var window = DialogFrame.Create("prompt", 460, new StackPanel(), DialogFrame.Row(cancel, confirm));
        window.Show();
        SharedUi.Settle(window);

        Assert.True(confirm.IsDefault);
        Assert.True(cancel.IsCancel);
        Assert.Equal(new Thickness(1), cancel.BorderThickness);

        // The filled tier carries a 1 px edge of its own family (BrandFillEdge, one step deeper than the fill): without it the
        // face melts into a dark surface, and an edge as light as BrandSoft read as a second highlight rather than a rim.
        Assert.Equal(new Thickness(1), confirm.BorderThickness);

        var action = Face(confirm);
        var outline = Face(cancel);
        Assert.Equal(Color(Resource("BrandFillEdgeBrush", null)), Color(action.BorderBrush));
        Assert.Equal(Color(Resource("BrandFillBrush", null)), Color(action.Background));
        Assert.Equal(Color(Resource("CardBackgroundBrush", null)), Color(outline.Background));
        Assert.Equal(Color(Resource("BorderBrush", null)), Color(outline.BorderBrush));

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_filled_tier_paints_a_TextBlock_label_in_its_own_ink_in_both_themes() => SharedUi.RunAsync(() =>
    {
        var app = Application.Current!;
        var restore = app.RequestedThemeVariant;
        try
        {
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                app.RequestedThemeVariant = variant;

                // A label that is a TextBlock (an icon beside the word) is painted by the app's TextBlock style, not by the
                // button: on the brand fill that used to be the body ink - near-black type in the light theme.
                var primaryLabel = new TextBlock { Text = "confirm" };
                var tintedLabel = new TextBlock { Text = "discuss" };
                var primary = new Button { Classes = { "primary" }, Content = primaryLabel };
                var window = DialogFrame.Create("labels", 320, new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        primary,
                        new Button { Classes = { "tinted" }, Content = tintedLabel },
                    },
                });
                window.Show();
                SharedUi.Settle(window);

                Assert.Equal(Color(Resource("TextOnBrandFillBrush", variant)), Color(primaryLabel.Foreground));
                Assert.Equal(Color(Resource("BrandActionBrush", variant)), Color(tintedLabel.Foreground));

                // The filled tier's face is the fill that carries white type in this theme, not the action colour: on dark
                // the action colour is the light mint, and white on it would be unreadable (2.1:1).
                Assert.Equal(Color(Resource("BrandFillBrush", variant)), Color(Face(primary).Background));
                window.Close();
            }
        }
        finally
        {
            app.RequestedThemeVariant = restore;
        }

        return Task.CompletedTask;
    });

    private static ContentPresenter Face(Button button) =>
        button.GetVisualDescendants().OfType<ContentPresenter>().First(presenter => presenter.Name == "PART_Face");

    private static IBrush? Resource(string key, ThemeVariant? variant)
    {
        var app = Application.Current!;
        return app.TryFindResource(key, variant ?? app.ActualThemeVariant, out var found) ? found as IBrush : null;
    }

    private static Color? Color(IBrush? brush) => (brush as ISolidColorBrush)?.Color;
}
