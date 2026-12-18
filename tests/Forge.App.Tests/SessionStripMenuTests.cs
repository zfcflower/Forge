using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Forge.App.Tests;

/// <summary>
/// The composer strip's resource chip is a menu with the resource window entry, its stale dot and upward placement.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SessionStripMenuTests
{
    private static readonly SessionInfo Session = new("test-session", @"C:\nowhere", "Test", DateTimeOffset.UnixEpoch);

    private static SessionInstrumentsViewModel Strip() =>
        new(Session, EmptySessionInstrumentSources.Instance, static () => "test-model");

    [Fact]
    public Task A_strip_offers_only_the_resource_window() => SharedUi.RunAsync(() =>
    {
        using var strip = Strip();
        var menu = SessionView.ResourceMenu(strip);

        var item = Assert.Single(menu.Items.OfType<MenuItem>());
        Assert.Equal(InstrumentsStrings.SessionStripResourcesCurrent, item.Header);
        Assert.Equal("strip-resources-current", AutomationProperties.GetAutomationId(item));
        // The window's own command is what the entry runs, so its enabled state stays the overlay's business.
        Assert.Same(strip.OpenInspectorCommand, item.Command);
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_window_row_wears_the_change_dot_while_the_prompt_files_are_stale() => SharedUi.RunAsync(() =>
    {
        // The chip's amber dot is precedence-aware (a running automation or a failed server wins), but this row is the way
        // to the window that holds the reload: it says "the snapshot is out of date" whenever it is, beside its label.
        using var strip = Strip();
        strip.NotePromptsStale(true);
        var menu = SessionView.ResourceMenu(strip);

        var item = Assert.Single(menu.Items.OfType<MenuItem>());
        var header = Assert.IsType<StackPanel>(item.Header);
        Assert.Equal(
            [InstrumentsStrings.SessionStripResourcesCurrent],
            header.Children.OfType<TextBlock>().Select(text => text.Text));
        var dot = Assert.Single(header.Children.OfType<Ellipse>());
        Assert.Equal("strip-resources-current-stale", AutomationProperties.GetAutomationId(dot));
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_menu_opens_upward_off_the_windows_bottom_edge() => SharedUi.RunAsync(() =>
    {
        // The strip sits on top of the composer card, and the card sits on the window's bottom edge: a menu dropped downward
        // from the chip is cut by that edge, so the chip's menu has to grow up out of it, left edge on the chip - the same
        // direction the model and orchestration chips below already use.
        using var strip = Strip();
        var menu = SessionView.ResourceMenu(strip);

        Assert.Equal(PlacementMode.TopEdgeAlignedLeft, menu.Placement);
        return Task.CompletedTask;
    });
}
