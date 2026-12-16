using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.Acp;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.Settings;
using Xunit;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Forge.App.Tests;

/// <summary>
/// The settings-page side of the ACP provider (forge-app-settings R7/R10): the shared editor turns into the ACP form for an
/// ACP provider (own fields shown, HTTP fields hidden), and a stored removed entry is shown as removed with its guidance.
/// </summary>
[Collection("forge-app-ui")]
public sealed class AcpUiTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-acp-ui-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        TempDirectories.Delete(root);
    }

    // forge-app-settings/R7
    [Fact]
    public Task The_editor_of_an_acp_provider_shows_its_own_fields_and_hides_the_http_ones() => SharedUi.RunAsync(() =>
    {
        var services = new ProviderServices(Path.Combine(root, "editor.json"), root, http);
        var definition = AcpDefinitions.New([], "Claude Code", "claude-acp") with
        {
            Acp = new AcpProviderConfig(
                "npx",
                ["--yes", "@agentclientprotocol/claude-agent-acp"],
                new Dictionary<string, string?>(),
                "/data/claude",
                AcpAgentIds.ClaudeCode,
                "1.2.3"),
        };
        using var editor = new ProviderEditorViewModel(services, definition);
        var window = new ProviderEditorWindow(editor);
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var boxes = window.GetVisualDescendants().OfType<TextBox>().ToArray();
            var command = boxes.Single(box => AutomationProperties.GetAutomationId(box) == "provider-editor-acp-command");
            Assert.True(command.IsEffectivelyVisible);
            Assert.Equal("npx", command.Text);
            var arguments = boxes.Single(box => AutomationProperties.GetAutomationId(box) == "provider-editor-acp-arguments");
            Assert.True(arguments.IsEffectivelyVisible);
            Assert.Equal("--yes @agentclientprotocol/claude-agent-acp", arguments.Text);
            Assert.True(boxes.Single(box => AutomationProperties.GetAutomationId(box) == "provider-editor-acp-environment").IsEffectivelyVisible);
            var dataDir = boxes.Single(box => AutomationProperties.GetAutomationId(box) == "provider-editor-acp-data-dir");
            Assert.True(dataDir.IsEffectivelyVisible);
            Assert.Equal("/data/claude", dataDir.Text);

            Assert.False(boxes.Single(box => AutomationProperties.GetAutomationId(box) == "provider-editor-baseurl").IsEffectivelyVisible);
            Assert.False(boxes.Single(box => AutomationProperties.GetAutomationId(box) == "provider-editor-secret").IsEffectivelyVisible);
            var protocol = window.GetVisualDescendants()
                .OfType<ComboBox>()
                .Single(combo => AutomationProperties.GetAutomationId(combo) == "provider-editor-protocol");
            Assert.False(protocol.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    // forge-app-settings/R10
    [Fact]
    public Task A_removed_claude_subscription_entry_renders_on_the_settings_page() => SharedUi.RunAsync(() =>
    {
        var settingsPath = Path.Combine(root, "removed.json");
        File.WriteAllText(
            settingsPath,
            """
            {
              "providers": {
                "version": 1,
                "items": [
                  {"id": "anthropic", "preset": "anthropic", "name": "Claude", "protocol": "anthropic",
                   "baseUrl": "https://api.anthropic.com", "auth": {"kind": "claude-subscription"}}
                ]
              }
            }
            """);
        var services = new ProviderServices(settingsPath, root, http);
        using var page = new ProvidersSettingsViewModel(services);
        page.Reload();
        var view = new ProvidersSettingsView { DataContext = page };
        var window = new Window { Width = 900, Height = 700, Content = view };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var section = window.GetVisualDescendants()
                .OfType<Control>()
                .Single(control => AutomationProperties.GetAutomationId(control) == "providers-removed");
            Assert.True(section.IsEffectivelyVisible);
            var texts = section.GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(static text => text.IsEffectivelyVisible)
                .Select(static text => text.Text ?? string.Empty)
                .ToArray();
            Assert.Contains("Claude", texts);
            Assert.Contains(ProviderStrings.ProvidersRemovedBadge, texts);
            Assert.Contains(ProviderStrings.ProvidersRemovedHint, texts);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    // forge-app-settings/R6/R7/R9: the ACP catalog window lists the registry with its state, keeps progress hidden until
    // an install runs, and drives probe (reporting a failed start) and remove for a connected provider
    [Fact]
    public Task The_acp_catalog_window_shows_registry_state_and_drives_probe_and_remove() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var dataRoot = Path.Combine(root, "catalog-window-data");
        Directory.CreateDirectory(Path.Combine(dataRoot, "acp"));
        await File.WriteAllTextAsync(
            Path.Combine(dataRoot, "acp", "registry.json"),
            """{"agents":[{"id":"claude-acp","name":"Claude Code","description":"Claude Code agent","version":"9.9.9","distribution":{"npx":{"package":"@agentclientprotocol/claude-agent-acp"}}}]}""",
            ct);
        var settingsPath = Path.Combine(root, "catalog-window.json");
        var services = new ProviderServices(settingsPath, dataRoot, http);
        var definition = AcpDefinitions.New([], "Claude Code", "claude-acp") with
        {
            Acp = new AcpProviderConfig(
                "forge-acp-absent-command",
                [],
                new Dictionary<string, string?>(),
                null,
                AcpAgentIds.ClaudeCode,
                "1.0.0"),
        };
        await services.SaveAsync([definition], null, services.Catalog.DefaultContextWindow, cancellationToken: ct);
        using var page = new ProvidersSettingsViewModel(services);
        page.Reload();
        using var window = new AcpCatalogWindow(page);
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var texts = Texts(window);
            Assert.Contains("Claude Code · 9.9.9", texts);
            Assert.Contains(texts, text => text.Contains(ProviderStrings.ProvidersAcpNotInstalled, StringComparison.Ordinal));
            Assert.Contains(texts, text => text.Contains(ProviderStrings.ProvidersAcpUnprobed, StringComparison.Ordinal));
            var buttons = window.GetVisualDescendants().OfType<Button>()
                .Select(static button => button.Content as string ?? string.Empty)
                .ToArray();
            Assert.Contains(ProviderStrings.ProvidersAcpInstall, buttons);
            Assert.Contains(ProviderStrings.ProvidersAcpTestRefresh, buttons);
            Assert.Contains(ProviderStrings.ProvidersAcpRemove, buttons);
            Assert.False(window.GetVisualDescendants().OfType<ProgressBar>().Single().IsVisible);

            // 「测试/刷新模型」 on a command that cannot start reports the reason in the status line.
            var beforeProbe = texts;
            ButtonOf(window, ProviderStrings.ProvidersAcpTestRefresh).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            SharedUi.Settle(window);
            var afterProbe = Texts(window);
            Assert.Contains(
                afterProbe,
                text => !beforeProbe.Contains(text) && text.Contains("forge-acp-absent-command", StringComparison.Ordinal));

            // 移除 drops the provider from settings.json and rebuilds the rows from the live catalogue.
            var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, EventArgs e) => saved.TrySetResult();
            services.Changed += OnChanged;
            try
            {
                ButtonOf(window, ProviderStrings.ProvidersAcpRemove).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await saved.Task;
            }
            finally
            {
                services.Changed -= OnChanged;
            }

            SharedUi.Settle(window);
            var afterRemove = Texts(window);
            Assert.DoesNotContain(afterRemove, text => text.Contains(ProviderStrings.ProvidersAcpUnprobed, StringComparison.Ordinal));
            Assert.Contains(ProviderStrings.ProvidersAcpConnectedEmpty, afterRemove);
            Assert.DoesNotContain("claude-acp", await File.ReadAllTextAsync(settingsPath, ct), StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }
    });

    private static string[] Texts(Window window) =>
        [.. window.GetVisualDescendants().OfType<TextBlock>().Select(static text => text.Text ?? string.Empty)];

    private static Button ButtonOf(Window window, string content) =>
        window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, content));
}
