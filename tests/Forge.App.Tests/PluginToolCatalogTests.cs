using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.PluginRuntime;
using Forge.Worker.Contracts;
using Forge.WorkerHost;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The app-side plugin tool surface over a real <see cref="PluginRuntimeService"/> and CLR worker: a runnable plugin's
/// declared tool is listed in deterministic order, its host callback is resolved through the session's tool scope and
/// approved through the session's handler, the inventory counts installed plugins/commands, and a disable empties the
/// catalog through a refresh.
/// </summary>
public sealed class PluginToolCatalogTests : IDisposable
{
    private const string Source =
        """
        using System.Text.Json;
        using System.Threading;
        using System.Threading.Tasks;
        using Forge.Plugin.Sdk;

        public sealed record RelayArgs([property: PluginParameter("Text to relay")] string Text);

        [Plugin]
        public sealed class RelayPlugin
        {
            [PluginTool("echo", "Echoes through the host", SideEffect = ToolSideEffect.ReadOnly)]
            public async Task<PluginToolResult> Echo(RelayArgs args, PluginToolContext context, CancellationToken ct)
            {
                var answer = await context.Host.CallToolAsync(
                    "host_relay",
                    JsonSerializer.SerializeToElement(new { path = "a.txt", text = args.Text }),
                    ct);
                return new PluginToolResult("plugin:" + answer.Content, answer.IsError);
            }

            [PluginCommand("ping", "Pings")]
            public Task<PluginCommandResult> Ping(string arguments, PluginToolContext context, CancellationToken ct) =>
                Task.FromResult(new PluginCommandResult("pong"));
        }
        """;

    private readonly string workspace = TempDirectories.Create("forge-plugin-catalog");

    public void Dispose() => TempDirectories.Delete(workspace);

    [Fact]
    public async Task A_plugin_tool_is_listed_invokes_through_the_session_scope_and_disappears_when_disabled()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = Path.Combine(workspace, "runtime");
        var plugins = Path.Combine(data, "plugins");
        Directory.CreateDirectory(plugins);
        await using var runtime = new PluginRuntimeService(new PluginRuntimeOptions
        {
            PluginsDirectory = plugins,
            DataDirectory = data,
            WorkerExecutablePath = WorkerHostOptions.Locate(),
        });
        var staged = await runtime.StageSourceAsync(
            new PluginStageRequest { PluginId = "relay.plugin", Version = "1.0.0", Source = Source },
            ct);
        Assert.True(staged.Success, staged.ErrorText ?? string.Join("\n", staged.Diagnostics));
        var draft = Assert.IsType<StagedPlugin>(staged.Staged);
        await runtime.CommitAsync(
            new PluginCommitRequest
            {
                PluginId = draft.PluginId,
                Version = draft.Version,
                SourceHash = draft.SourceHash,
                AssemblySha256 = draft.AssemblySha256,
                DependencyHash = draft.DependencyHash,
                SdkVersion = draft.SdkVersion,
            },
            ct);

        var router = new SessionToolCallRouter();
        var relay = new RelayTool();
        var handler = new AllowingHandler();
        router.Register("session-1", new Scope(relay, handler));
        using var catalog = new PluginToolCatalog(runtime, router, static () => OutputBudget.DefaultInlineBytes);
        await catalog.WaitForReadyAsync(ct);

        var tool = Assert.Single(catalog.Tools);
        Assert.Equal(("echo", ToolSideEffect.ReadOnly), (tool.Definition.Name, tool.SideEffect));
        var context = new ToolContext("session-1", workspace) { Tools = new Registry(relay) };
        var result = await tool.InvokeAsync(
            new ToolCall("c1", "echo", """{"text":"hi"}"""),
            context,
            ct);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("plugin:relayed:a.txt:hi", result.Content);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("host_relay", request.ToolName);

        var guard = new DenyingGuard("blocked by verification guard");
        using var guardedCatalog = new PluginToolCatalog(runtime, router, static () => OutputBudget.DefaultInlineBytes, guard);
        await guardedCatalog.WaitForReadyAsync(ct);
        var guardedTool = Assert.Single(guardedCatalog.Tools);
        var guarded = await guardedTool.InvokeAsync(
            new ToolCall("c2", "echo", """{"text":"blocked"}"""),
            context,
            ct);

        Assert.True(guarded.IsError);
        Assert.Contains("blocked by verification guard", guarded.Content, StringComparison.Ordinal);
        Assert.Equal(1, relay.Calls);
        Assert.Single(handler.Requests);
        var guardedRequest = Assert.Single(guard.Requests);
        Assert.Equal(("host_relay", workspace), (guardedRequest.ToolName, guardedRequest.WorkingDirectory));

        var inventory = await catalog.ReadInventoryAsync(ct);
        Assert.Equal(new ExtensionInventory(1, 1, 1), inventory);

        var changed = 0;
        catalog.Changed += () => changed++;
        await runtime.DisablePluginAsync("relay.plugin", ct);
        await catalog.RefreshAsync(ct);
        Assert.Empty(catalog.Tools);
        Assert.Equal(1, changed);
    }

    private sealed class RelayTool : ITool
    {
        public int Calls { get; private set; }

        public ToolDefinition Definition { get; } = new("host_relay", "relays", """{"type":"object"}""");

        public ToolSideEffect SideEffect => ToolSideEffect.Write;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Calls++;
            using var document = System.Text.Json.JsonDocument.Parse(call.ArgumentsJson);
            var text = document.RootElement.GetProperty("text").GetString();
            var path = document.RootElement.GetProperty("path").GetString();
            return ValueTask.FromResult(new ToolResult($"relayed:{path}:{text}"));
        }
    }

    private sealed class DenyingGuard(string reason) : IToolGuard
    {
        public List<ToolGuardRequest> Requests { get; } = [];

        public ValueTask<ToolGuardDecision> BeforeCallAsync(ToolGuardRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return ValueTask.FromResult(ToolGuardDecision.Deny(reason));
        }

        public ValueTask<ToolGuardDecision> AfterCallAsync(ToolGuardRequest request, CancellationToken ct = default) =>
            ValueTask.FromResult(ToolGuardDecision.Allowed);
    }

    private sealed class Registry(ITool tool) : IToolRegistry
    {
        public IReadOnlyList<ITool> Tools { get; } = [tool];

        public bool TryGet(string name, out ITool found)
        {
            found = name == tool.Definition.Name ? tool : null!;
            return found is not null;
        }
    }

    private sealed class Scope(ITool tool, IApprovalHandler handler) : ISessionToolScope
    {
        public IApprovalPolicy Policy { get; } = new AskPolicy();

        public IApprovalHandler? ApprovalHandler => handler;

        public ITool? FindTool(string toolName) => toolName == tool.Definition.Name ? tool : null;
    }

    private sealed class AskPolicy : IApprovalPolicy
    {
        public ApprovalMode Evaluate(ApprovalRequest request) => ApprovalMode.Ask;
    }

    private sealed class AllowingHandler : IApprovalHandler
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct)
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            return ValueTask.FromResult(ApprovalDecision.Allow);
        }
    }
}
