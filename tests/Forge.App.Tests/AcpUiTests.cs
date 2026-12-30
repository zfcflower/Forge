using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Registry;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.Settings;
using Xunit;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Forge.App.Tests;

/// <summary>
/// The settings-page side of the ACP provider: the shared editor turns into the ACP form for an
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

    // the ACP catalog window lists the registry with its state, keeps progress hidden until
    // an install runs, and drives probe (reporting a failed start) and remove for a connected provider
    [Fact]
    public Task The_acp_catalog_window_shows_registry_state_and_drives_probe_and_remove() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var dataRoot = Path.Combine(root, "catalog-window-data");
        Directory.CreateDirectory(Path.Combine(dataRoot, "acp"));
        await File.WriteAllTextAsync(
            Path.Combine(dataRoot, "acp", "registry.json"),
            """
            {"agents":[
              {"id":"claude-acp","name":"Claude Code","description":"Claude Code agent","version":"9.9.9","distribution":{"npx":{"package":"@agentclientprotocol/claude-agent-acp"}}},
              {"id":"codex-acp","name":"Codex CLI","description":"Codex agent","version":"1.5.0","distribution":{"npx":{"package":"@zed-industries/codex-acp"}}},
              {"id":"gemini","name":"Gemini CLI","description":"Gemini agent","version":"2.0.0","distribution":{"npx":{"package":"@google/gemini-cli"}}}
            ]}
            """,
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
            Assert.Contains("Codex CLI · 1.5.0", texts);
            Assert.DoesNotContain(texts, text => text.Contains("Gemini CLI", StringComparison.Ordinal));
            Assert.Contains(texts, text => text.Contains(ProviderStrings.ProvidersAcpNotInstalled, StringComparison.Ordinal));
            var updateState = ProviderStrings.ProvidersAcpUpdateAvailable("1.0.0", "9.9.9");
            Assert.Contains(texts, text => text.Contains(updateState, StringComparison.Ordinal));
            Assert.Contains(texts, text => text.Contains(ProviderStrings.ProvidersAcpUnprobed, StringComparison.Ordinal));
            Assert.Contains(texts, text => text.Contains(ProviderStrings.ProvidersAcpDistNpx, StringComparison.Ordinal));
            var buttons = window.GetVisualDescendants().OfType<Button>()
                .Select(static button => button.Content as string ?? string.Empty)
                .ToArray();
            Assert.Contains(ProviderStrings.ProvidersAcpInstall, buttons);
            Assert.Contains(ProviderStrings.ProvidersAcpUpdate, buttons);
            Assert.Contains(ProviderStrings.ProvidersAcpAddAnother, buttons);
            Assert.Contains(ProviderStrings.ProvidersAcpTestRefresh, buttons);
            Assert.Contains(ProviderStrings.ProvidersAcpRemove, buttons);
            Assert.True(ButtonOf(window, ProviderStrings.ProvidersAcpUpdateAll).IsEffectivelyVisible);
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
                await saved.Task.WaitAsync(ct);
            }
            finally
            {
                services.Changed -= OnChanged;
            }

            SharedUi.Settle(window);
            var afterRemove = Texts(window);
            Assert.DoesNotContain(afterRemove, text => text.Contains(ProviderStrings.ProvidersAcpUnprobed, StringComparison.Ordinal));
            Assert.Contains(ProviderStrings.ProvidersAcpConnectedEmpty, afterRemove);
            Assert.DoesNotContain(
                window.GetVisualDescendants().OfType<Button>().Where(static button => button.IsEffectivelyVisible),
                button => Equals(button.Content, ProviderStrings.ProvidersAcpUpdateAll));
            Assert.DoesNotContain("claude-acp", await File.ReadAllTextAsync(settingsPath, ct), StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task The_acp_catalog_window_requires_two_clicks_for_an_unverified_binary_install() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var dataRoot = Path.Combine(root, "unverified-window-data");
        Directory.CreateDirectory(Path.Combine(dataRoot, "acp"));
        var registry = """
            {"agents":[{"id":"unverified-bin","name":"Unverified Agent","description":"d","version":"1.0",
              "distribution":{"binary":{"__PLATFORM__":{"archive":"https://registry.invalid/unverified.tar.bz2","cmd":"./unverified"}}}}]}
            """.Replace("__PLATFORM__", AcpRegistryDocument.PlatformOf(), StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(dataRoot, "acp", "registry.json"), registry, ct);
        using var handler = new CountingHandler();
        using var testHttp = new HttpClient(handler);
        var services = new ProviderServices(Path.Combine(root, "unverified-window.json"), dataRoot, testHttp);
        using var page = new ProvidersSettingsViewModel(services);
        page.Reload();
        using var window = new AcpCatalogWindow(page);
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var caption = ProviderStrings.ProvidersAcpDistBinary + " · " + ProviderStrings.ProvidersAcpDistNoSha;
            Assert.Contains(caption, Texts(window));
            var install = ButtonOf(window, ProviderStrings.ProvidersAcpInstall);
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            SharedUi.Settle(window);
            Assert.Equal(ProviderStrings.ProvidersAcpConfirmUnverified, install.Content);
            Assert.Contains(ProviderStrings.ProvidersAcpConfirmUnverifiedHint("Unverified Agent"), Texts(window));
            Assert.Equal(0, handler.Requests);

            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            SharedUi.Settle(window);
            Assert.Contains(Texts(window), text => text.Contains("unsupported format", StringComparison.Ordinal));
            Assert.Equal(0, handler.Requests);
            Assert.Empty(services.Catalog.Providers);
            Assert.NotNull(ButtonOf(window, ProviderStrings.ProvidersAcpInstall));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task The_acp_catalog_window_filters_registry_by_search_and_keeps_the_query_across_refresh() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var dataRoot = Path.Combine(root, "search-window-data");
        Directory.CreateDirectory(Path.Combine(dataRoot, "acp"));
        await File.WriteAllTextAsync(
            Path.Combine(dataRoot, "acp", "registry.json"),
            """
            {"agents":[
              {"id":"alpha-agent","name":"Alpha Agent","description":"first thing","version":"1.0","distribution":{"npx":{"package":"alpha"}}},
              {"id":"beta-agent","name":"Beta Agent","description":"second thing","version":"2.0","distribution":{"npx":{"package":"beta"}}}
            ]}
            """,
            ct);
        var settingsPath = Path.Combine(root, "search-window.json");
        var services = new ProviderServices(settingsPath, dataRoot, http);
        var definition = AcpDefinitions.New([], "Connected", "connected") with
        {
            Acp = new AcpProviderConfig("forge-acp-absent-command", [], new Dictionary<string, string?>(), null, "alpha-agent", "1.0"),
        };
        await services.SaveAsync([definition], null, services.Catalog.DefaultContextWindow, cancellationToken: ct);
        using var page = new ProvidersSettingsViewModel(services);
        page.Reload();
        using var window = new AcpCatalogWindow(page);
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var search = window.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.PlaceholderText == ProviderStrings.ProvidersAcpSearchPlaceholder);
            var initial = Texts(window);
            Assert.Contains("Alpha Agent · 1.0", initial);
            Assert.Contains("Beta Agent · 2.0", initial);

            search.Text = "second thing";
            SharedUi.Settle(window);
            var byDescription = Texts(window);
            Assert.Contains("Beta Agent · 2.0", byDescription);
            Assert.DoesNotContain("Alpha Agent · 1.0", byDescription);

            search.Text = "Beta Agent";
            SharedUi.Settle(window);
            var byName = Texts(window);
            Assert.Contains("Beta Agent · 2.0", byName);
            Assert.DoesNotContain("Alpha Agent · 1.0", byName);

            search.Text = "alpha-agent";
            SharedUi.Settle(window);
            var byId = Texts(window);
            Assert.Contains("Alpha Agent · 1.0", byId);
            Assert.DoesNotContain("Beta Agent · 2.0", byId);

            search.Text = "no-such-agent";
            SharedUi.Settle(window);
            var noMatches = Texts(window);
            Assert.Contains(ProviderStrings.ProvidersAcpNoMatches, noMatches);
            Assert.DoesNotContain(ProviderStrings.ProvidersAcpEmpty, noMatches);

            search.Text = "first thing";
            SharedUi.Settle(window);
            var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, EventArgs e) => saved.TrySetResult();
            services.Changed += OnChanged;
            try
            {
                ButtonOf(window, ProviderStrings.ProvidersAcpRemove).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await saved.Task.WaitAsync(ct);
            }
            finally
            {
                services.Changed -= OnChanged;
            }

            SharedUi.Settle(window);
            Assert.Equal("first thing", search.Text);
            var afterRefresh = Texts(window);
            Assert.Contains("Alpha Agent · 1.0", afterRefresh);
            Assert.DoesNotContain("Beta Agent · 2.0", afterRefresh);
            Assert.Empty(services.Catalog.Providers);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Update_all_updates_verified_agents_and_skips_unverified_entries_needing_confirmation() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var platform = AcpRegistryDocument.PlatformOf();
        var bytes = CreateZipBytes(("bin/agent.sh", "#!/bin/sh\n"));
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var dataRoot = Path.Combine(root, "update-all-window-data");
        Directory.CreateDirectory(Path.Combine(dataRoot, "acp"));
        var registry = """
            {"agents":[
              {"id":"cursor","name":"Cursor","description":"d","version":"2.0.0","distribution":{"binary":{"__PLATFORM__":{"archive":"https://registry.invalid/cursor-v2.zip","sha256":"__SHA__","cmd":"bin/agent.sh","args":["--acp"]}}}},
              {"id":"unverified","name":"Unverified","description":"d","version":"2.0.0","distribution":{"binary":{"__PLATFORM__":{"archive":"https://registry.invalid/unverified-v2.zip","cmd":"./agent"}}}}
            ]}
            """.Replace("__PLATFORM__", platform, StringComparison.Ordinal).Replace("__SHA__", sha256, StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(dataRoot, "acp", "registry.json"), registry, ct);
        using var handler = new CountingHandler();
        handler.Add("https://registry.invalid/cursor-v2.zip", bytes);
        using var testHttp = new HttpClient(handler);
        var services = new ProviderServices(Path.Combine(root, "update-all-window.json"), dataRoot, testHttp);
        var cursorData = Path.Combine(root, "cursor-data");
        var unverifiedData = Path.Combine(root, "unverified-data");
        var first = AcpDefinitions.New([], "My Cursor", "cursor-source") with
        {
            Acp = new AcpProviderConfig("old-agent", [], new Dictionary<string, string?>(), cursorData, "cursor", "1.0.0"),
        };
        var second = AcpDefinitions.New([], "My Unverified", "unverified-source") with
        {
            Acp = new AcpProviderConfig("old-agent", [], new Dictionary<string, string?>(), unverifiedData, "unverified", "1.0.0"),
        };
        await services.SaveAsync([first, second], null, services.Catalog.DefaultContextWindow, cancellationToken: ct);
        using var page = new ProvidersSettingsViewModel(services);
        page.Reload();
        using var window = new AcpCatalogWindow(page);
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var updateAll = ButtonOf(window, ProviderStrings.ProvidersAcpUpdateAll);
            Assert.True(updateAll.IsEffectivelyVisible);
            var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, EventArgs e) => saved.TrySetResult();
            services.Changed += OnChanged;
            try
            {
                updateAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await saved.Task.WaitAsync(ct);
            }
            finally
            {
                services.Changed -= OnChanged;
            }

            SharedUi.Settle(window);
            var updated = services.Catalog.Find(first.Id)!.Definition;
            var unchanged = services.Catalog.Find(second.Id)!.Definition;
            var updatedConfig = updated.Acp!;
            var unchangedConfig = unchanged.Acp!;
            Assert.Equal(("My Cursor", "2.0.0", cursorData), (updated.DisplayName, updatedConfig.AgentVersion, updatedConfig.DataDirectory));
            Assert.Equal(["--acp"], updatedConfig.Arguments);
            Assert.True(File.Exists(updatedConfig.Command));
            Assert.Equal(("My Unverified", "1.0.0", unverifiedData), (unchanged.DisplayName, unchangedConfig.AgentVersion, unchangedConfig.DataDirectory));
            Assert.Equal("old-agent", unchangedConfig.Command);
            Assert.Equal(1, handler.Requests);
            Assert.Contains(ProviderStrings.ProvidersAcpUpdateAllSkipped(TextFormat.Number(1), "Unverified"), Texts(window));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Closing_the_catalog_cancels_an_inflight_install_without_throwing_from_the_disposed_window() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var dataRoot = Path.Combine(root, "closing-window-data");
        Directory.CreateDirectory(Path.Combine(dataRoot, "acp"));
        var registry = """
            {"agents":[{"id":"pending-agent","name":"Pending Agent","description":"d","version":"1.0",
              "distribution":{"binary":{"__PLATFORM__":{"archive":"https://registry.invalid/pending.zip","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","cmd":"bin/agent"}}}}]}
            """.Replace("__PLATFORM__", AcpRegistryDocument.PlatformOf(), StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(dataRoot, "acp", "registry.json"), registry, ct);
        using var handler = new PendingDownloadHandler();
        using var http = new HttpClient(handler);
        var services = new ProviderServices(Path.Combine(root, "closing-window.json"), dataRoot, http);
        using var page = new ProvidersSettingsViewModel(services);
        page.Reload();
        using var window = new AcpCatalogWindow(page);
        window.Show();
        SharedUi.Settle(window);

        ButtonOf(window, ProviderStrings.ProvidersAcpInstall).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await handler.Started.Task.WaitAsync(ct);
        window.Close();
        await handler.Cancelled.Task.WaitAsync(ct);
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(services.Catalog.Providers);
    });

    private static string[] Texts(Window window) =>
        [.. window.GetVisualDescendants().OfType<TextBlock>().Select(static text => text.Text ?? string.Empty)];

    private static Button ButtonOf(Window window, string content) =>
        window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, content));

    private static byte[] CreateZipBytes(params (string Name, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }

        return stream.ToArray();
    }

    private sealed class PendingDownloadHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelled.TrySetResult()))
            {
                await cancelled.Task;
            }

            Cancelled.TrySetResult();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The pending download must be cancelled, not answered.");
        }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> files = new(StringComparer.Ordinal);

        public int Requests { get; private set; }

        public void Add(string url, byte[] content) => files[url] = content;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var key = request.RequestUri?.ToString() ?? string.Empty;
            if (files.TryGetValue(key, out var content))
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
                response.Content.Headers.ContentLength = content.Length;
                return Task.FromResult(response);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
