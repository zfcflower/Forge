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
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.App.Workbench.Controls;
using Forge.Mcp;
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

        public ProviderUsageView? DescribeProviderUsage() => ProviderUsage;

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

    /// <summary>
    /// The MCP row has one action button - the status column itself - and it shows the stop icon while the server runs and
    /// the connect icon while it is stopped; a click on it stops the server, a second click connects it again. The old row
    /// carried a status dot with text plus a 150 px action strip of text buttons, so the row's own text and button sets are
    /// asserted as a whole.
    /// </summary>
    [Fact]
    public Task The_mcp_row_swaps_its_single_state_icon_button_between_stop_and_connect() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = TempDirectories.Create("resource-inspector-mcp");
        try
        {
            var config = System.IO.Path.Combine(directory, "mcp.json");
            await File.WriteAllTextAsync(config, """{"mcpServers":{"docs":{"command":"docs-server"}}}""", ct);
            await using var preferences = new PreferencesStore(System.IO.Path.Combine(directory, "settings.json"));
            await using var mcp = McpServices.Create(
                new McpConfigStore(config, null),
                preferences,
                transportFactory: _ => new FakeMcpServer("""[{"name":"search","inputSchema":{"type":"object"}}]"""));
            await mcp.StartAsync();

            var source = new FakeSource
            {
                Usage = new ResourceUsage([], [new McpUsageRow("docs", 1, new UsageSize(40, 10))], []),
            };
            using var model = new ResourceInspectorViewModel(source, mcp, openFile: _ => { });
            model.Start();

            var window = new Window { Width = 760, Height = 680, Content = new ResourceInspectorView { DataContext = model } };
            window.Show();
            SharedUi.Settle(window);

            var toggle = Assert.Single(
                window.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetAutomationId(button) == "inspector-mcp-toggle");
            var row = toggle.GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("res-row"));
            var stopIcon = Icon(window, "IconStop");
            var plugIcon = Icon(window, "IconPlug");

            var ready = Assert.Single(mcp.States);
            Assert.Equal(McpServerStatus.Ready, ready.Status);
            Assert.Equal([toggle], row.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible));
            Assert.Equal(["docs", "1", "40", "≈ 10"], RowTexts(row));
            Assert.True(stopIcon.IsEffectivelyVisible);
            Assert.False(plugIcon.IsEffectivelyVisible);
            Assert.Equal(ResourceInspectorStrings.ResourcesMcpStop, AutomationProperties.GetName(toggle));
            Assert.Equal(McpSettingsStrings.StatusOf(ready), ToolTip.GetTip(toggle));

            // Clicking the stop icon stops the server; the same button turns into the connect icon with the new status.
            var stoppedTask = ExpectState(mcp.Manager, McpServerStatus.Stopped);
            Click(window, toggle);
            await stoppedTask.WaitAsync(ct);
            SharedUi.Settle(window);
            var stopped = Assert.Single(mcp.States);
            Assert.Equal(McpServerStatus.Stopped, stopped.Status);
            Assert.Equal([toggle], row.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible));
            Assert.False(stopIcon.IsEffectivelyVisible);
            Assert.True(plugIcon.IsEffectivelyVisible);
            Assert.Equal(ResourceInspectorStrings.ResourcesMcpConnect, AutomationProperties.GetName(toggle));
            Assert.Equal(McpSettingsStrings.StatusOf(stopped), ToolTip.GetTip(toggle));

            // Clicking the connect icon starts it again.
            var readyTask = ExpectState(mcp.Manager, McpServerStatus.Ready);
            Click(window, toggle);
            await readyTask.WaitAsync(ct);
            SharedUi.Settle(window);
            Assert.Equal(McpServerStatus.Ready, Assert.Single(mcp.States).Status);
            Assert.True(stopIcon.IsEffectivelyVisible);
            Assert.False(plugIcon.IsEffectivelyVisible);
            Assert.Equal(ResourceInspectorStrings.ResourcesMcpStop, AutomationProperties.GetName(toggle));

            window.Close();
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    });

    /// <summary>
    /// A server that failed while asking for sign-in keeps the sign-in text button beside the connect icon (the connect
    /// icon reconnects; sign-in is still its own action), and the tooltip names both the failed state and the reason.
    /// </summary>
    [Fact]
    public Task A_sign_in_required_mcp_row_keeps_the_sign_in_button_and_reconnects_from_the_connect_icon() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = TempDirectories.Create("resource-inspector-mcp-auth");
        try
        {
            var config = System.IO.Path.Combine(directory, "mcp.json");
            await File.WriteAllTextAsync(config, """{"mcpServers":{"docs":{"url":"https://docs.example/mcp"}}}""", ct);
            var transport = new SignInRequiredTransport();
            await using var preferences = new PreferencesStore(System.IO.Path.Combine(directory, "settings.json"));
            await using var mcp = McpServices.Create(
                new McpConfigStore(config, null),
                preferences,
                transportFactory: _ => transport,
                tokenStore: new EmptyTokenStore(),
                oauthUi: new SilentOAuthUi());
            await mcp.StartAsync();

            var source = new FakeSource
            {
                Usage = new ResourceUsage([], [new McpUsageRow("docs", 0, default)], []),
            };
            using var model = new ResourceInspectorViewModel(source, mcp, openFile: _ => { });
            model.Start();

            var window = new Window { Width = 760, Height = 680, Content = new ResourceInspectorView { DataContext = model } };
            window.Show();
            SharedUi.Settle(window);

            var toggle = Assert.Single(
                window.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetAutomationId(button) == "inspector-mcp-toggle");
            var row = toggle.GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("res-row"));
            var stopIcon = Icon(window, "IconStop");
            var plugIcon = Icon(window, "IconPlug");

            var failed = Assert.Single(mcp.States);
            Assert.Equal(McpServerStatus.Failed, failed.Status);
            Assert.True(failed.NeedsSignIn);
            var buttons = row.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible).ToArray();
            Assert.Equal(2, buttons.Length);
            Assert.Same(toggle, buttons[0]);
            Assert.Equal(ResourceInspectorStrings.ResourcesMcpSignIn, buttons[1].Content);
            Assert.False(stopIcon.IsEffectivelyVisible);
            Assert.True(plugIcon.IsEffectivelyVisible);
            Assert.Equal(ResourceInspectorStrings.ResourcesMcpConnect, AutomationProperties.GetName(toggle));
            var tooltip = $"{McpSettingsStrings.StatusOf(failed)} · {McpServerManager.SignInRequiredMessage}";
            Assert.Equal(tooltip, ToolTip.GetTip(toggle));

            // The connect icon reconnects the failed server; the sign-in button stays beside it.
            Click(window, toggle);
            await transport.Reconnected.Task.WaitAsync(ct);
            SharedUi.Settle(window);
            Assert.Equal(2, transport.Starts);
            Assert.Equal(McpServerStatus.Failed, Assert.Single(mcp.States).Status);
            buttons = [.. row.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible)];
            Assert.Equal(2, buttons.Length);
            Assert.Equal(ResourceInspectorStrings.ResourcesMcpSignIn, buttons[1].Content);
            Assert.Equal(tooltip, ToolTip.GetTip(toggle));

            window.Close();
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    });

    /// <summary>The icon whose geometry is the named resource: the row draws the stop and the connect glyphs as one pair.</summary>
    private static FluentIcon Icon(Window window, string key)
    {
        var geometry = window.TryFindResource(key, window.ActualThemeVariant, out var value) && value is Geometry found
            ? found
            : throw new InvalidOperationException("no geometry " + key);
        return Assert.Single(
            window.GetVisualDescendants().OfType<FluentIcon>(),
            icon => ReferenceEquals(icon.Data, geometry));
    }

    private static string[] RowTexts(Border row) =>
        [.. row.GetVisualDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible).Select(block => block.Text ?? string.Empty)];

    /// <summary>
    /// Arms a one-shot wait for the manager to report <paramref name="status"/>: subscribed before the click that causes it,
    /// and unsubscribed by the report itself.
    /// </summary>
    private static Task ExpectState(McpServerManager manager, McpServerStatus status)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnState(McpServerState state)
        {
            if (state.Status != status)
            {
                return;
            }

            manager.StateChanged -= OnState;
            reached.TrySetResult();
        }

        manager.StateChanged += OnState;
        return reached.Task;
    }

    /// <summary>A server whose every connect attempt ends in an OAuth 401: the manager records it as needing sign-in.</summary>
    private sealed class SignInRequiredTransport : IMcpTransport
    {
        private int starts;

        public string Name => "fake";

        public bool IsConnected => false;

        public int Starts => Volatile.Read(ref starts);

        public TaskCompletionSource Reconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<ReadOnlyMemory<byte>>? MessageReceived
        {
            add { }
            remove { }
        }

        public event Action<Exception?>? Closed
        {
            add { }
            remove { }
        }

        public Task StartAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref starts) >= 2)
            {
                Reconnected.TrySetResult();
            }

            throw new McpOAuthRequiredException("MCP endpoint 'https://docs.example/mcp' requires OAuth sign-in.");
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct, long? requestId = null) => ValueTask.CompletedTask;

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EmptyTokenStore : IMcpTokenStore
    {
        public ValueTask<McpTokenSet?> LoadAsync(string serverKey, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<McpTokenSet?>(null);

        public ValueTask SaveAsync(string serverKey, McpTokenSet tokens, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DeleteAsync(string serverKey, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class SilentOAuthUi : IMcpOAuthUi
    {
        public void OpenBrowser(Uri authorizationUri)
        {
        }
    }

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
