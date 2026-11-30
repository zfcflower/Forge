using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The facility every pointer-driven UI test here stands on: a window shown inside the shared headless session turns a
/// simulated click into a routed <c>PointerPressed</c> on the control under the point. When that stops holding, the tests
/// above it fail as if the product had ignored the click, and nothing in their failure says the platform never delivered it.
/// </summary>
[Collection("forge-app-ui")]
public sealed class HeadlessPointerInputTests
{
    [Fact]
    public Task A_headless_window_hands_a_click_to_the_control_under_the_point() => SharedUi.RunAsync(() =>
    {
        var clicks = 0;
        var button = new Button { Width = 120, Height = 30, Content = "go" };
        button.Click += (_, _) => clicks++;
        var window = new Window { Width = 400, Height = 200, Content = button };
        window.Show();
        SharedUi.Settle(window);

        var middle = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        var hit = window.InputHitTest(middle);
        window.MouseDown(middle, MouseButton.Left);
        window.MouseUp(middle, MouseButton.Left);
        SharedUi.Settle(window);

        Assert.True(
            clicks == 1,
            $"the click at {middle} on a button of {button.Bounds} in a window of {window.ClientSize} "
            + $"(scaling {window.RenderScaling}, visible {window.IsVisible}) was hit by {hit?.GetType().Name ?? "nothing"} "
            + $"and reached the button {clicks} time(s); under the point: "
            + string.Join(" > ", window.GetVisualsAt(middle).Take(6).Select(visual => visual.GetType().Name)));

        window.Close();
        return Task.CompletedTask;
    });
}
