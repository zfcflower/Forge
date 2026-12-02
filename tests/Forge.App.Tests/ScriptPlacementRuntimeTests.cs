using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Composition;
using Forge.App.Preferences;
using Forge.App.Services;
using Forge.Core.Agents;
using Xunit;
using Sdk = Forge.Plugin.Sdk;

namespace Forge.App.Tests;

/// <summary>
/// The session decides placement from the extension host's state: while scripts can run, every work tool except
/// <c>read</c> is offered only through <c>run_code</c>; once the host is gone the direct surface comes back whole, because
/// a script-only tool with no way to run scripts would be a tool nobody can call.
/// </summary>
public sealed class ScriptPlacementRuntimeTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-script-placement-");

    public void Dispose() => TempDirectories.Delete(directory);

    [Fact]
    public async Task A_turn_waits_for_a_starting_host_so_its_first_request_already_has_the_script_surface()
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        var (client, accept) = FakeExtensionHost.StartPending(_ => Task.FromResult(new Sdk.CodeExecutionResult("done")));
        await using (client)
        {
            var services = new AgentRuntimeServices(
                ProviderFactory: _ => throw new InvalidOperationException("this test never runs a turn"),
                HostClient: client,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                FileTools = [new RunCodeEndToEndTests.RecordingTool("edit", ToolSideEffect.Write, _ => "")],
            };
            using var runtime = new SessionRuntime(services, root);

            var waiting = runtime.WaitForScriptHostAsync(CancellationToken.None);
            Assert.Equal(Forge.HostClient.HostStatus.Starting, client.Status);
            Assert.False(waiting.IsCompleted);

            await using var host = await accept();
            await waiting;

            Assert.Equal(["edit"], runtime.BuildTools().ScriptOnly);
        }
    }

    [Fact]
    public async Task Work_tools_move_into_scripts_while_the_host_runs_and_back_when_it_stops()
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            _ => Task.FromResult(new Sdk.CodeExecutionResult("done")),
            (_, _) => ValueTask.FromResult(ApprovalDecision.Allow));
        await using (host)
        {
            var services = new AgentRuntimeServices(
                ProviderFactory: _ => throw new InvalidOperationException("this test never runs a turn"),
                HostClient: client,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                FileTools =
                [
                    new RunCodeEndToEndTests.RecordingTool("read", ToolSideEffect.ReadOnly, _ => ""),
                    new RunCodeEndToEndTests.RecordingTool("edit", ToolSideEffect.Write, _ => ""),
                    new RunCodeEndToEndTests.RecordingTool("bash", ToolSideEffect.Execute, _ => ""),
                ],
            };
            using var runtime = new SessionRuntime(services, root);

            var running = runtime.BuildTools();
            await client.DisposeAsync();
            var stopped = runtime.BuildTools();

            Assert.Equal(["bash", "edit"], running.ScriptOnly.Order(StringComparer.Ordinal));
            Assert.Contains(running.Conditional, tool => tool.Definition.Name == "run_code");
            Assert.Empty(stopped.ScriptOnly);
        }
    }

    [Fact]
    public async Task Mcp_tools_are_reached_only_through_scripts_and_uncapped_exactly_while_scripts_reach_every_one_of_them()
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        var settings = Path.Combine(directory, "settings.json");
        var config = Path.Combine(directory, "mcp.json");
        await File.WriteAllTextAsync(settings, """{"preferences":{"mcpToolSearchLimit":1}}""", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(config, """{"mcpServers":{"docs":{"command":"docs-server"}}}""", TestContext.Current.CancellationToken);
        await using var preferences = new PreferencesStore(settings);
        await preferences.LoadAsync(TestContext.Current.CancellationToken);
        await using var mcp = McpServices.Create(
            new McpConfigStore(config, null),
            preferences,
            transportFactory: _ => new FakeMcpServer("""
                [{"name":"a","inputSchema":{"type":"object"}},{"name":"b","inputSchema":{"type":"object"}},{"name":"c","inputSchema":{"type":"object"}}]
                """));
        await mcp.StartAsync();
        string[] mcpNames = ["docs__a", "docs__b", "docs__c"];

        var (host, client) = await FakeExtensionHost.ConnectAsync(
            _ => Task.FromResult(new Sdk.CodeExecutionResult("done")),
            (_, _) => ValueTask.FromResult(ApprovalDecision.Allow));
        (string[] Held, string[] ScriptOnly) open, switchedOff, narrowed, stopped;
        await using (host)
        {
            IReadOnlyList<string> disabled = [];
            var codeMode = CodeModeSettings.Default;
            var services = new AgentRuntimeServices(
                ProviderFactory: _ => throw new InvalidOperationException("this test never runs a turn"),
                HostClient: client,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                FileTools = [new RunCodeEndToEndTests.RecordingTool("edit", ToolSideEffect.Write, _ => "")],
                Mcp = mcp,
                DisabledTools = () => disabled,
                CodeMode = () => codeMode,
            };
            using var runtime = new SessionRuntime(services, root);

            open = Surface(runtime.BuildTools());
            disabled = ["run_code"];
            switchedOff = Surface(runtime.BuildTools());
            disabled = [];
            codeMode = CodeModeSettings.Default with { VisibleTools = ["edit"] };
            narrowed = Surface(runtime.BuildTools());
            codeMode = CodeModeSettings.Default;
            await client.DisposeAsync();
            stopped = Surface(runtime.BuildTools());
        }

        // Scripts reach every MCP tool: all of them are held, none is offered directly, no cap and no search tool.
        Assert.Equal(mcpNames, open.Held.Where(static name => name.StartsWith("docs__", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Equal(mcpNames, open.ScriptOnly.Where(static name => name.StartsWith("docs__", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("mcp_tool_search", open.Held);

        // run_code switched off, a visible-tool list, or no host: MCP tools are offered directly again, capped, with search.
        foreach (var surface in new[] { switchedOff, narrowed, stopped })
        {
            Assert.Single(surface.Held, static name => name.StartsWith("docs__", StringComparison.Ordinal));
            Assert.Contains("mcp_tool_search", surface.Held);
            Assert.DoesNotContain(surface.ScriptOnly, static name => name.StartsWith("docs__", StringComparison.Ordinal));
        }

        static (string[] Held, string[] ScriptOnly) Surface(ExternalTools tools) =>
        (
            [.. tools.Fixed.Concat(tools.Conditional).Concat(tools.Outside).Select(static tool => tool.Definition.Name)],
            [.. tools.ScriptOnly]
        );
    }
}
