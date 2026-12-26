using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.Workbench.Controls;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The window title row is one cluster of icon buttons - one box, one gap - from the microphone button to the close button.
/// The defects this pins: the row used to carry two gaps (18 px for search / prompt reload / plan, 2 px for
/// terminal / settings / the caption buttons) and two box widths (30 and 34), so the same row read as two rows with
/// different rhythms (SPEC 控件形态「一行里的图标按钮是一个簇」); the CLR worker readout used to sit inside that cluster,
/// between the plan button and the terminal, which made a background state read as one of the window's own tools. The plan
/// button left the row for the TODO panel's input row (forge-app-editor「TODO 与计划面板」) and the prompt-reload button left
/// it for the resource window (forge-app-sessions「提示词重载」), so the cluster used to start at search; the microphone
/// has since joined its head.<para>
/// What it measures is the row as drawn - the buttons ordered by where they sit and the gaps between them - rather than
/// which panel nests which button: a wrapper that keeps the same boxes and the same 2 px rhythm is a refactor, and this
/// case has no business going red on it.</para>
/// </summary>
[Collection("forge-app-ui")]
public sealed class TitleBarIconSpacingTests
{
    private static readonly string[] TitleBarIconIds = ["speech-mic", "shell-search", "terminal-open"];

    /// <summary>The status entries the title row carries after the logo lockup, left to right.</summary>
    private static readonly string[] LeadingEntries =
    [
        "host-state",
        "environment-chip",
        "verification-badge",
        "automations-open",
    ];

    /// <summary>The title row, left to right.</summary>
    private static readonly string[] Row =
    [
        "speech-mic",
        "shell-search",
        "terminal-open",
        "open-settings",
        "window-minimize",
        "window-maximize",
        "window-close",
    ];

    [Fact]
    public Task The_title_row_is_one_cluster_with_one_box_and_one_gap() => SharedUi.RunAsync(() =>
    {
        var window = new MainWindow();
        window.Show();
        SharedUi.Settle(window);

        double X(Visual visual) => visual.TranslatePoint(default, window)!.Value.X;

        // Left to right: the app's own tools, then the terminal, settings and the caption buttons - one cluster, not two
        // groups with their own rhythms. Ordered by where they sit, so nesting cannot change the answer.
        var buttons = Row
            .Select(id => window.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == id))
            .ToArray();
        Assert.Equal(Row, buttons.OrderBy(X).Select(button => AutomationProperties.GetAutomationId(button)));

        foreach (var button in buttons)
        {
            // The caption buttons are not wider targets: one box for the whole row.
            Assert.Equal(30, button.Bounds.Width);
            Assert.Equal(26, button.Bounds.Height);
        }

        // One hairline splits the window controls off from the app's own tools: 1 px wide, part of the same rhythm.
        var separator = Assert.IsType<Border>(window.GetVisualDescendants()
            .OfType<Border>()
            .Single(border => AutomationProperties.GetAutomationId(border) == "window-controls-separator"));

        // Everything in the row is spaced alike - the separator included: 2 px between one element and the next.
        var row = buttons.Cast<Visual>().Append(separator).OrderBy(X).ToArray();
        for (var index = 1; index < row.Length; index++)
        {
            var gap = X(row[index]) - (X(row[index - 1]) + ((Control)row[index - 1]).Bounds.Width);
            Assert.True(
                Math.Abs(gap - 2) < 0.01,
                $"gap before '{AutomationProperties.GetAutomationId(row[index])}' is {gap}, expected 2");
        }

        // The glyph tiers of the title row: the app's own tools 15 px, the window controls 13 and the close 12.
        Assert.Equal(15, Glyph(Button(window, "terminal-open")).Bounds.Width);
        Assert.Equal(new Size(13, 13), Glyph(Button(window, "window-minimize")).Bounds.Size);
        Assert.Equal(new Size(12, 12), Glyph(Button(window, "window-close")).Bounds.Size);

        // One ink for the row's tools: the three quiet verbs used to name `TextMutedBrush` while the terminal and settings
        // took the icon button's own colour, so the same cluster drew two greys. Settings is the reference: it never named
        // a colour of its own.
        var settingsInk = Glyph(Button(window, "open-settings")).Foreground;
        Assert.NotNull(settingsInk);
        foreach (var id in TitleBarIconIds)
        {
            var ink = Glyph(Button(window, id)).Foreground;
            Assert.True(
                ink is ISolidColorBrush actual && settingsInk is ISolidColorBrush expected && actual.Color == expected.Color,
                $"'{id}' draws its glyph in another ink than the settings button");
        }

        // As tall as the caption glyph plus a pixel above and below, on the row's own centre line, in the dividers' colour.
        var minimize = Button(window, "window-minimize");
        Assert.Equal(1, separator.Bounds.Width);
        Assert.Equal(Glyph(minimize).Bounds.Height + 2, separator.Bounds.Height);
        // Layout rounds to whole device pixels - a 15 px line in a 26 px box starts at 6, not 5.5 - so the row's centre
        // line is matched within half a pixel rather than exactly.
        Assert.True(
            Math.Abs(minimize.Bounds.Center.Y - separator.Bounds.Center.Y) <= 0.5,
            $"separator centre is {separator.Bounds.Center.Y}, the caption buttons' is {minimize.Bounds.Center.Y}");
        Assert.True(window.TryFindResource("BorderBrush", window.ActualThemeVariant, out var divider), "missing resource: BorderBrush");
        Assert.Same(divider, separator.Background);

        // The host readout sits on the left, before the automations entry, so a background state reads beside the thing that
        // reports it instead of among the window's own tools.
        var automations = Button(window, "automations-open");
        var readout = Assert.IsType<StackPanel>(window.GetVisualDescendants()
            .OfType<StackPanel>()
            .Single(panel => AutomationProperties.GetAutomationId(panel) == "host-state"));
        Assert.True(readout.Children.OfType<Ellipse>().Any(), "the readout lost its state dot");
        Assert.True(
            X(readout) + readout.Bounds.Width <= X(automations),
            "the host readout sits before the automations entry, not inside the title row");
        Assert.Contains(
            window.GetVisualDescendants().OfType<TextBlock>(),
            text => text.Text == "FORGE");

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_status_entries_after_the_lockup_keep_the_icon_clusters_gap() => SharedUi.RunAsync(() =>
    {
        var window = new MainWindow();
        window.Show();
        SharedUi.Settle(window);

        double X(Visual visual) => visual.TranslatePoint(default, window)!.Value.X;

        // The entries the title row carries after the logo lockup, left to right: the host readout and the buttons the removed
        // status bar left there. They are read as drawn - ordered by where they sit - so whatever wraps them, the boxes keep
        // one rhythm with the icon cluster on the right.
        var entries = LeadingEntries
            .Select(id => window.GetVisualDescendants()
                .OfType<Control>()
                .Single(control => AutomationProperties.GetAutomationId(control) == id))
            .Where(control => control.IsVisible)
            .OrderBy(X)
            .ToArray();
        Assert.Equal(LeadingEntries, entries.Select(control => AutomationProperties.GetAutomationId(control)));

        // The entries sit 16 px off the wordmark: the row's own 6 px plus the cluster's 10 px leading margin.
        var wordmark = window.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "FORGE");
        var lockupGap = X(entries[0]) - (X(wordmark) + wordmark.Bounds.Width);
        Assert.True(
            Math.Abs(lockupGap - 16) < 0.01,
            $"gap between the wordmark and the first status entry is {lockupGap}, expected 16");

        var cluster = Row.Select(id => Button(window, id)).OrderBy(X).ToArray();
        var clusterGap = X(cluster[1]) - (X(cluster[0]) + cluster[0].Bounds.Width);
        Assert.True(
            Math.Abs(clusterGap - 2) < 0.01,
            $"the icon cluster's gap is {clusterGap}, expected 2");

        for (var index = 1; index < entries.Length; index++)
        {
            var gap = X(entries[index]) - (X(entries[index - 1]) + entries[index - 1].Bounds.Width);
            Assert.True(
                Math.Abs(gap - clusterGap) < 0.01,
                $"gap before '{AutomationProperties.GetAutomationId(entries[index])}' is {gap}, the icon cluster's is {clusterGap}");
        }

        // The verification badge leads with the same shield-check glyph its settings section carries; the text follows.
        var badge = Button(window, "verification-badge");
        var badgeContent = Assert.IsType<StackPanel>(badge.Content);
        var shield = Assert.Single(badgeContent.Children.OfType<FluentIcon>());
        Assert.True(window.TryFindResource("IconShieldCheck", window.ActualThemeVariant, out var shieldGlyph), "missing resource: IconShieldCheck");
        Assert.Same(shieldGlyph, shield.Data);
        Assert.Equal(14, shield.Width);
        Assert.Equal(14, shield.Height);
        Assert.Same(shield, badgeContent.Children[0]);
        Assert.IsType<TextBlock>(badgeContent.Children[1]);

        window.Close();
        return Task.CompletedTask;
    });

    private static Button Button(Visual root, string id) =>
        root.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == id);

    private static PathIcon Glyph(Button button) => button.GetVisualDescendants().OfType<PathIcon>().First();
}
