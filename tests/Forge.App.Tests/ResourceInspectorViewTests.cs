using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.Agents;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The resource window's three shapes, rendered: a tool category and the skill index each reveal their contents by
/// clicking anywhere on their row, and the prompt row's file is a working link rather than text that looks like one.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ResourceInspectorViewTests
{
    private sealed class FakeSource : IResourceInspectorSource
    {
        public ResourceUsage Usage { get; set; } = ResourceUsage.Empty;

        public bool PromptsStale { get; set; }

        public PromptReloadState PromptReload => PromptReloadState.Unavailable;

        public event EventHandler? RunningResourcesChanged;

        public void CollectAutomationAgents(List<SubAgentViewModel> into)
        {
        }

        public ResourceUsage DescribeUsage() => Usage;

        public ProviderUsageView? ProviderUsage { get; set; }

        public AntigravityUsageView? AntigravityUsage { get; set; }

        public ProviderUsageView? DescribeProviderUsage() => ProviderUsage;

        public AntigravityUsageView? DescribeAntigravityUsage() => AntigravityUsage;

        public void RequestAntigravityQuotaRefresh()
        {
        }

        public void OpenAgent(SubAgentViewModel agent)
        {
        }

        public void Raise() => RunningResourcesChanged?.Invoke(this, EventArgs.Empty);
    }

    [Fact]
    public Task A_tool_category_reveals_its_tools_and_a_prompt_file_opens_from_its_link() => SharedUi.RunAsync(() =>
    {
        var opened = new List<string>();
        var source = new FakeSource
        {
            Usage = new ResourceUsage(
                [
                    new ToolUsageRow(
                        "files",
                        [new ToolUsageEntry("edit", new UsageSize(40, 10)), new ToolUsageEntry("read", new UsageSize(40, 10))],
                        new UsageSize(80, 20)),
                    new ToolUsageRow("web", [new ToolUsageEntry("web_fetch", new UsageSize(40, 10))], new UsageSize(40, 10)),
                ],
                [],
                [new PromptUsageRow(PromptUsageKind.WorkspaceAgents, new UsageSize(30, 8), new PromptFile("/ws/AGENTS.md", "AGENTS.md"))]),
        };
        using var model = new ResourceInspectorViewModel(source, mcp: null, openFile: opened.Add, post: action => action());
        model.Start();

        var window = new Window { Width = 760, Height = 680, Content = new ResourceInspectorView { DataContext = model } };
        window.Show();
        SharedUi.Settle(window);

        var groups = window.GetVisualDescendants().OfType<Button>()
            .Where(button => AutomationProperties.GetAutomationId(button) == "inspector-tool-group")
            .ToArray();
        Assert.Equal(2, groups.Length);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "read" && text.IsEffectivelyVisible);

        Click(window, groups[0]);
        SharedUi.Settle(window);

        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "read" && text.IsEffectivelyVisible);

        var link = Assert.Single(
            window.GetVisualDescendants().OfType<Button>(),
            button => AutomationProperties.GetAutomationId(button) == "inspector-open-prompt");
        Assert.True(link.IsEffectivelyVisible);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "AGENTS.md");

        Click(window, link);
        SharedUi.Settle(window);
        Assert.Equal(["/ws/AGENTS.md"], opened);

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>
    /// The skill index row is one whole toggle, exactly like a tool category: its far right is inside the hit target, the
    /// pointer paints the row on the same two greys, and letting go reveals the skills behind it.
    /// </summary>
    [Fact]
    public Task The_skill_index_row_toggles_and_paints_from_anywhere_on_it() => SharedUi.RunAsync(() =>
    {
        var source = new FakeSource
        {
            Usage = new ResourceUsage(
                [],
                [],
                [
                    new PromptUsageRow(
                        PromptUsageKind.Skills,
                        new UsageSize(90, 23),
                        Parts:
                        [
                            new PromptPartUsage(PromptPartKind.Framework, "Routing", new UsageSize(30, 8), null),
                            new PromptPartUsage(
                                PromptPartKind.Skill,
                                "brainstorming",
                                new UsageSize(60, 15),
                                new PromptFile("/ws/.forge/skills/brainstorming/SKILL.md", ".forge/skills/brainstorming/SKILL.md")),
                        ]),
                ]),
        };
        using var model = new ResourceInspectorViewModel(source, mcp: null, openFile: _ => { }, post: action => action());
        model.Start();

        var window = new Window { Width = 760, Height = 680, Content = new ResourceInspectorView { DataContext = model } };
        window.Show();
        SharedUi.Settle(window);

        var toggle = Assert.Single(
            window.GetVisualDescendants().OfType<Button>(),
            button => AutomationProperties.GetAutomationId(button) == "inspector-skill-index");
        var row = toggle.GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("res-row"));
        var farRight = row.TranslatePoint(new Point(row.Bounds.Width - 12, row.Bounds.Height / 2), window)!.Value;

        // 1. The far right of the row - the ≈token column, far from the chevron - is inside the toggle.
        var hit = window.InputHitTest(farRight);
        Assert.True(
            hit is Visual visual && (visual == toggle || visual.GetVisualAncestors().Contains(toggle)),
            $"the row's right edge at {farRight} is not part of its toggle but {hit?.GetType().Name ?? "nothing"}");

        // 2. The pointer paints the row on a tool category's two greys.
        var surface = toggle.GetVisualDescendants().OfType<ContentPresenter>()
            .First(presenter => presenter.Name == "PART_ContentPresenter");
        window.MouseMove(farRight);
        SharedUi.Settle(window);
        Assert.Equal(Colour(window, "SurfaceHoverBrush"), ColourOf(surface.Background));

        window.MouseDown(farRight, MouseButton.Left);
        SharedUi.Settle(window);
        Assert.Equal(Colour(window, "SurfaceSelectedBrush"), ColourOf(surface.Background));

        // 3. A held row must not shrink: Fluent's :pressed scales a button to 0.98, which pulls a long row's tint in
        //    from both ends while the button is down.
        Assert.Equal(Matrix.Identity, toggle.RenderTransform?.Value ?? Matrix.Identity);

        window.MouseUp(farRight, MouseButton.Left);
        SharedUi.Settle(window);

        // 4. Letting go reveals the skills behind the row.
        Assert.Contains(
            window.GetVisualDescendants().OfType<TextBlock>(),
            text => text.Text == "brainstorming" && text.IsEffectivelyVisible);

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>
    /// The reload button wears the same amber dot as the composer's chip while the snapshot is out of date: the window is
    /// where the reload lives now, so the cue that it is worth opening belongs on the button itself.
    /// </summary>
    [Fact]
    public Task The_reload_button_carries_the_change_dot_while_the_snapshot_is_stale() => SharedUi.RunAsync(() =>
    {
        var source = new FakeSource { PromptsStale = true };
        using var model = new ResourceInspectorViewModel(source, mcp: null, openFile: _ => { }, post: action => action());
        model.Start();

        var window = new Window { Width = 760, Height = 680, Content = new ResourceInspectorView { DataContext = model } };
        window.Show();
        SharedUi.Settle(window);

        Assert.True(Dot(window).IsEffectivelyVisible);

        // A reload clears the flag, and the dot leaves with it.
        source.PromptsStale = false;
        source.Raise();
        SharedUi.Settle(window);
        Assert.False(Dot(window).IsEffectivelyVisible);

        window.Close();
        return Task.CompletedTask;

        static Ellipse Dot(Window window) => window.GetVisualDescendants()
            .OfType<Ellipse>()
            .Single(shape => AutomationProperties.GetAutomationId(shape) == "inspector-reload-prompts-stale");
    });

    private static Color Colour(Control context, string key) =>
        ColourOf(context.TryFindResource(key, context.ActualThemeVariant, out var value) && value is not null
            ? value
            : throw new InvalidOperationException("no resource " + key));

    private static Color ColourOf(object? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    /// <summary>A real pointer click at the control's centre, so the row must be hit-testable, visible and unclipped.</summary>
    private static void Click(Window window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
    }
}
