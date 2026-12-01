using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.App.Agents;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The resource window's two new shapes, rendered: a tool category really reveals its tools when its row is clicked, and
/// the prompt row's file is a working link rather than text that looks like one.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ResourceInspectorViewTests
{
    private sealed class FakeSource : IResourceInspectorSource
    {
        public ResourceUsage Usage { get; set; } = ResourceUsage.Empty;

        public bool PromptsStale => false;

        public PromptReloadState PromptReload => PromptReloadState.Unavailable;

        public event EventHandler? RunningResourcesChanged;

        public void CollectAutomationAgents(List<SubAgentViewModel> into)
        {
        }

        public ResourceUsage DescribeUsage() => Usage;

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

    /// <summary>A real pointer click at the control's centre, so the row must be hit-testable, visible and unclipped.</summary>
    private static void Click(Window window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
    }
}
