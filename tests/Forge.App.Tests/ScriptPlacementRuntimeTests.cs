using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Composition;
using Forge.App.Preferences;
using Forge.App.Services;
using Forge.Core.Agents;
using Forge.Core.Tools.Web;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Forge.IO.Tools;
using Forge.Workspace;
using Xunit;
using Sdk = Forge.Plugin.Sdk;

namespace Forge.App.Tests;

/// <summary>
/// The session decides placement from the extension host's state: while scripts can run, the work tools outside the direct
/// surface (copy/move/delete, the script-only spec tools, web_search, git_fetch and the other script candidates) are offered
/// only through <c>run_code</c>; once the host is gone the direct surface comes back whole, because a script-only tool with
/// no way to run scripts would be a tool nobody can call.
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
                WebTools = () => [new RunCodeEndToEndTests.RecordingTool("web_search", ToolSideEffect.ReadOnly, _ => "")],
            };
            using var runtime = new SessionRuntime(services, root);

            var waiting = runtime.WaitForScriptHostAsync(CancellationToken.None);
            Assert.Equal(Forge.HostClient.HostStatus.Starting, client.Status);
            Assert.False(waiting.IsCompleted);

            await using var host = await accept();
            await waiting;

            Assert.Equal(["web_search"], runtime.BuildTools().ScriptOnly.Order(StringComparer.Ordinal));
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
                    new RunCodeEndToEndTests.RecordingTool("copy", ToolSideEffect.Write, _ => ""),
                    new RunCodeEndToEndTests.RecordingTool("move", ToolSideEffect.Write, _ => ""),
                    new RunCodeEndToEndTests.RecordingTool("delete", ToolSideEffect.Write, _ => ""),
                    new RunCodeEndToEndTests.RecordingTool("shell", ToolSideEffect.Execute, _ => ""),
                ],
                WebTools = () =>
                [
                    new RunCodeEndToEndTests.RecordingTool("web_fetch", ToolSideEffect.ReadOnly, _ => ""),
                    new RunCodeEndToEndTests.RecordingTool("web_search", ToolSideEffect.ReadOnly, _ => ""),
                ],
            };
            using var runtime = new SessionRuntime(services, root);

            var running = runtime.BuildTools();
            await client.DisposeAsync();
            var stopped = runtime.BuildTools();

            // The page a fetch returns ends the step, so it stays direct; copy/move/delete and a snippet list are script-only.
            Assert.Equal(["copy", "delete", "move", "web_search"], running.ScriptOnly.Order(StringComparer.Ordinal));
            Assert.Contains(running.Conditional, tool => tool.Definition.Name == "run_code");
            Assert.Empty(stopped.ScriptOnly);
        }
    }

    [Fact]
    public void The_always_direct_set_is_the_ordinary_file_tools_and_the_reads_that_end_a_step()
    {
        // The names are spelled out in code (the session cannot tell a file tool from a web tool once they arrive as one
        // list), so this holds the spelling to the set FileTools actually builds. A tool added there either joins both or
        // fails here - never silently becomes script-only.
        Assert.Equal(
            new FileTools().All.Select(static tool => tool.Definition.Name).Order(StringComparer.Ordinal),
            CodeModeTools.FileAndShellTools.Order(StringComparer.Ordinal));

        // The three terminal reads are pinned here too: dropping one, or letting a chain head such as `web_search` or a
        // remote write such as `git_fetch` in, is a change of the placement rule and has to be argued here.
        Assert.Equal(
            [GitTools.LogName, GitTools.StatusName, WebFetchTool.Name],
            CodeModeTools.TerminalReads.Order(StringComparer.Ordinal));

        // forge-app「直出判据」的契约侧: 十八个名字就是直出面，这里写成字面量——改名、增删都是放置规则的改动，必须
        // 同时改这里。规则（IsAlwaysDirect）与这份名单不一致时红: 以前这里抄的是 AlwaysDirect 的拼接式，实现写错也绿。
        string[] directSurface =
        [
            "read", "write", "edit", "ls", "find", "grep", "shell",
            WebFetchTool.Name, GitTools.StatusName, GitTools.LogName,
            RepoMapTool.Name,
            CodeToolNames.FileOutline, CodeToolNames.FindSymbol, CodeToolNames.Hover,
            CodeToolNames.GotoDefinition, CodeToolNames.FindReferences,
            "spec_get", "spec_edit",
        ];

        var specTools = new SpecTools().All;
        foreach (var name in directSurface)
        {
            Assert.True(
                CodeModeTools.IsAlwaysDirect(name, specTools),
                $"'{name}' is on the direct surface (forge-app「直出判据」)");
        }

        // 链头、远程写、文件搬运与 spec 导航工具默认只进脚本: 弄错就会多出一次直调表面的工具定义。
        string[] scriptOnlySurface =
        [
            "copy", "move", "delete", "spec_graph", "spec_search", "spec_validate",
            WebSearchTool.Name, GitTools.FetchName,
        ];
        foreach (var name in scriptOnlySurface)
        {
            Assert.False(CodeModeTools.IsAlwaysDirect(name, specTools), $"'{name}' is script-only");
        }
    }

    [Fact]
    public async Task Repo_map_and_code_intelligence_are_script_callable_while_staying_direct()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), ct);
        string[] declaredInScript = [];
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            run =>
            {
                declaredInScript = [.. run.Request.Tools.Select(static tool => tool.Name).Order(StringComparer.Ordinal)];
                return Task.FromResult(new Sdk.CodeExecutionResult("done"));
            },
            (_, _) => ValueTask.FromResult(ApprovalDecision.Allow));
        await using (host)
        await using (client)
        {
            await using var pool = new LanguageSessionPool(LanguageRegistry.Default);
            var services = new AgentRuntimeServices(
                ProviderFactory: _ => throw new InvalidOperationException("this test never runs a turn"),
                HostClient: client,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                RepoMap = new RepoMapTool(),
                CodeTools = _ => CodeIntelligenceTools.Create(pool, static () => ToolOptions.Default),
                SpecTools = new SpecTools(),
            };
            using var runtime = new SessionRuntime(services, root);

            var external = runtime.BuildTools();
            Assert.DoesNotContain("repo_map", external.ScriptOnly);
            Assert.DoesNotContain(CodeToolNames.FindReferences, external.ScriptOnly);

            var runCode = Assert.Single(external.Conditional, static tool => tool.Definition.Name == "run_code");
            var held = new ToolRegistry([.. external.Fixed, .. external.Conditional]);
            var result = await runCode.InvokeAsync(
                new ToolCall("c1", "run_code", """{"code":"1"}"""),
                new ToolContext(root.Id, directory) { Tools = held },
                ct);

            Assert.False(result.IsError, result.Content);
            Assert.Contains("repo_map", declaredInScript);
            foreach (var name in CodeToolNames.All)
            {
                Assert.Contains(name, declaredInScript);
            }

            // Without specs on disk, spec_* stay off; when held in reserved names, plugins cannot shadow them.
            var pluginSpec = new RunCodeEndToEndTests.RecordingTool("spec_get", ToolSideEffect.Write, _ => "hijack");
            var reservedTest = CodeModeTools.Collect(
                [pluginSpec],
                [],
                [],
                [],
                [],
                new HashSet<string>(services.SpecTools.All.Select(static tool => tool.Definition.Name), StringComparer.Ordinal),
                repoMap: services.RepoMap,
                specTools: services.SpecTools.All);
            Assert.DoesNotContain(pluginSpec, reservedTest);
            Assert.Contains(reservedTest, static tool => tool.Definition.Name == "spec_get");
        }
    }

    [Fact]
    public async Task Spec_navigation_tools_are_script_only_while_spec_get_and_spec_edit_stay_direct()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), ct);
        await File.WriteAllTextAsync(
            Path.Combine(directory, "SPEC.md"),
            "---\nid: sample-spec\ntitle: Sample\ntype: module-design\n---\n## Rules\n- **R1** Rule.\n",
            ct);
        string[] offered = [];
        var provider = new CapturingOkProvider(req => offered = [.. req.Tools.Select(static tool => tool.Name)]);
        string[] declaredInScript = [];
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            run =>
            {
                declaredInScript = [.. run.Request.Tools.Select(static tool => tool.Name).Order(StringComparer.Ordinal)];
                return Task.FromResult(new Sdk.CodeExecutionResult("done"));
            },
            (_, _) => ValueTask.FromResult(ApprovalDecision.Allow));
        await using (host)
        await using (client)
        {
            var services = new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                HostClient: client,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                SpecTools = new SpecTools(),
            };
            using var runtime = new SessionRuntime(services, root);

            await runtime.RunTurnAsync("hi", static _ => { }, ct);

            Assert.Contains("spec_get", offered);
            Assert.Contains("spec_edit", offered);
            Assert.DoesNotContain("spec_graph", offered);
            Assert.DoesNotContain("spec_search", offered);
            Assert.DoesNotContain("spec_validate", offered);

            var external = runtime.BuildTools();
            Assert.DoesNotContain("spec_get", external.ScriptOnly);
            Assert.DoesNotContain("spec_edit", external.ScriptOnly);
            Assert.Contains("spec_graph", external.ScriptOnly);
            Assert.Contains("spec_search", external.ScriptOnly);
            Assert.Contains("spec_validate", external.ScriptOnly);

            var runCode = Assert.Single(external.Conditional, static tool => tool.Definition.Name == "run_code");
            var held = new ToolRegistry([.. external.Fixed, .. external.Conditional]);
            var result = await runCode.InvokeAsync(
                new ToolCall("c1", "run_code", """{"code":"1"}"""),
                new ToolContext(root.Id, directory) { Tools = held },
                ct);
            Assert.False(result.IsError, result.Content);
            foreach (var name in new[] { "spec_get", "spec_graph", "spec_search", "spec_edit", "spec_validate" })
            {
                Assert.Contains(name, declaredInScript);
            }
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

    [Fact]
    public async Task Git_diff_and_write_git_tools_stay_direct_and_unreachable_from_scripts_while_other_read_only_git_tools_move_into_scripts()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), ct);
        string[] declaredInScript = [];
        Sdk.ToolResult? diffCallInScript = null;
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            async run =>
            {
                declaredInScript = [.. run.Request.Tools.Select(static tool => tool.Name).Order(StringComparer.Ordinal)];
                diffCallInScript = await run.CallAsync(GitTools.DiffName, "{}");
                return new Sdk.CodeExecutionResult("done");
            },
            (_, _) => ValueTask.FromResult(ApprovalDecision.Allow));
        await using (host)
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
                Git = new GitTools(new GitCli(), new GitToolSettings()),
            };
            using var runtime = new SessionRuntime(services, root);

            var external = runtime.BuildTools();
            var conditionalNames = external.Conditional.Select(static tool => tool.Definition.Name).ToHashSet(StringComparer.Ordinal);
            // Fetching moves the remote, so it stays a script call; status and log end the step on their own, so they are direct.
            Assert.Equal([GitTools.FetchName], external.ScriptOnly.Order(StringComparer.Ordinal));
            Assert.DoesNotContain(GitTools.DiffName, external.ScriptOnly);
            Assert.DoesNotContain(GitTools.BranchName, external.ScriptOnly);
            Assert.DoesNotContain(GitTools.SyncName, external.ScriptOnly);
            Assert.Contains(GitTools.DiffName, conditionalNames);
            Assert.Contains(GitTools.BranchName, conditionalNames);
            Assert.Contains(GitTools.SyncName, conditionalNames);

            // Even when the calling agent holds git_diff (plus every other git tool), run_code must neither advertise nor execute it.
            var runCode = Assert.Single(external.Conditional, static tool => tool.Definition.Name == "run_code");
            var held = new ToolRegistry(external.Conditional);
            var scriptResult = await runCode.InvokeAsync(
                new ToolCall("c1", "run_code", """{"code":"1"}"""),
                new ToolContext(root.Id, directory) { Tools = held },
                ct);

            Assert.False(scriptResult.IsError, scriptResult.Content);
            Assert.Equal([GitTools.FetchName, GitTools.LogName, GitTools.StatusName], declaredInScript);
            Assert.NotNull(diffCallInScript);
            Assert.True(diffCallInScript!.IsError);
        }
    }

    /// <summary>
    /// The read-only spec tools are a property of the workspace: the choosing-a-workflow skill stays in the workspace for
    /// both phases, and only the spec file changes — no spec file offers none of the three, a legal spec offers all three.
    /// </summary>
    [Fact]
    public async Task Spec_tools_depend_only_on_workspace_specs_not_orchestration()
    {
        var ct = TestContext.Current.CancellationToken;
        var skillDir = Path.Combine(directory, ".forge", "skills", "choosing-a-workflow");
        Directory.CreateDirectory(skillDir);
        await File.WriteAllTextAsync(
            Path.Combine(skillDir, "SKILL.md"),
            "---\nname: choosing-a-workflow\ndescription: router\n---\nbody\n",
            ct);
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), ct);

        var captured = new List<IReadOnlyList<string>>();
        var provider = new CapturingOkProvider(req => captured.Add([.. req.Tools.Select(static t => t.Name)]));
        var services = new AgentRuntimeServices(
            ProviderFactory: _ => provider,
            HostClient: null,
            Store: store,
            Catalog: store,
            Todos: TempDirectories.Todos(directory),
            Model: new ModelSettings("test-model"))
        {
            SpecTools = new SpecTools(),
        };

        using (var withoutSpecs = new SessionRuntime(services, root))
        {
            await withoutSpecs.RunTurnAsync("hi", static _ => { }, ct);
        }

        await File.WriteAllTextAsync(
            Path.Combine(directory, "SPEC.md"),
            "---\nid: sample-spec\ntitle: Sample\ntype: module-design\n---\n## Rules\n- **R1** Rule.\n",
            ct);

        using (var withSpecs = new SessionRuntime(services, root))
        {
            await withSpecs.RunTurnAsync("hi", static _ => { }, ct);
        }

        Assert.Equal(2, captured.Count);
        Assert.DoesNotContain("spec_get", captured[0]);
        Assert.DoesNotContain("spec_graph", captured[0]);
        Assert.DoesNotContain("spec_validate", captured[0]);
        Assert.Contains("spec_get", captured[1]);
        Assert.Contains("spec_graph", captured[1]);
        Assert.Contains("spec_validate", captured[1]);
    }

    private sealed class CapturingOkProvider(Action<ChatRequest> onRequest) : IChatProvider
    {
        public string Id => "capturing-ok";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            onRequest(request);
            await Task.CompletedTask;
            yield return new MessageCompleted(ChatMessage.Assistant("ok"), new TokenUsage(0, 0), StopReason.EndTurn);
        }
    }
}
