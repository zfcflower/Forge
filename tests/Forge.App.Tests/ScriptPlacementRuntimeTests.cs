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
/// OpenCode's tool placement as the session applies it: a caller holding <c>run_code</c> is offered only the direct-only
/// tools as schemas and reaches every other held tool through the script catalog; a caller without <c>run_code</c> (or a
/// session whose script host is gone) keeps every held tool direct, and MCP tools fall back to the configured cap plus
/// search only when scripts cannot reach them.
/// </summary>
public sealed class ScriptPlacementRuntimeTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-script-placement-");

    public void Dispose() => TempDirectories.Delete(directory);

    private static ToolRegistry Select(ToolRegistry registry, ToolPermissions? permissions = null, string model = "test-model", bool canSpawn = true, bool isRoot = true) =>
        registry.Select(permissions, new ModelSettings(model), canSpawn, isRoot);

    private static string[] Names(ToolRegistry registry) => [.. registry.Definitions.Select(static tool => tool.Name)];

    [Fact]
    public async Task A_turn_waits_for_a_starting_host_so_its_first_request_already_has_the_script_tool()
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

            var external = runtime.BuildTools();
            Assert.Contains(external.All, static tool => tool.Definition.Name == "run_code");
            Assert.Contains(external.All, static tool => tool.Definition.Name == "web_search");
        }
    }

    [Fact]
    public async Task Script_catalog_tools_are_hidden_direct_while_run_code_is_held_and_everything_is_direct_without_it()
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
                FileTools = [.. new FileTools().All],
                WebTools = () =>
                [
                    new RunCodeEndToEndTests.RecordingTool("web_fetch", ToolSideEffect.ReadOnly, _ => ""),
                    new RunCodeEndToEndTests.RecordingTool("web_search", ToolSideEffect.ReadOnly, _ => ""),
                ],
            };
            using var runtime = new SessionRuntime(services, root);

            var running = runtime.BuildTools();
            var runningRegistry = Select(new ToolRegistry(running.All));
            var direct = Names(runningRegistry);
            Assert.Contains("run_code", direct);
            Assert.Contains("read", direct);
            Assert.Contains("write", direct);
            Assert.Contains("edit", direct);
            Assert.Contains("shell", direct);
            Assert.Contains("web_fetch", direct);
            Assert.Contains("web_search", direct);
            Assert.DoesNotContain("copy", direct);
            Assert.DoesNotContain("move", direct);
            Assert.DoesNotContain("delete", direct);
            Assert.Contains(runningRegistry.Scripted, static tool => tool.Definition.Name == "copy");
            Assert.Contains(runningRegistry.Scripted, static tool => tool.Definition.Name == "move");
            Assert.Contains(runningRegistry.Scripted, static tool => tool.Definition.Name == "delete");

            await client.DisposeAsync();
            var stopped = runtime.BuildTools();
            Assert.DoesNotContain(stopped.All, static tool => tool.Definition.Name == "run_code");
            var stoppedRegistry = Select(new ToolRegistry(stopped.All));
            var directAfterStop = Names(stoppedRegistry);
            Assert.Contains("copy", directAfterStop);
            Assert.Contains("move", directAfterStop);
            Assert.Contains("delete", directAfterStop);
            Assert.Empty(stoppedRegistry.Scripted);
        }
    }

    [Fact]
    public void Opencode_direct_policy_model_hiding_and_permission_actions_are_one_rule()
    {
        foreach (var name in new[] { "read", "write", "edit", "patch", "ls", "find", "grep", "shell", "web_fetch", "web_search", "git_diff", "git_commit", "extension", "mcp_tool_search", "run_code", "ask_user", "todo", "spawn_agent", "subagent" })
        {
            Assert.False(ToolExposure.IsScriptable(name, fullCodeMode: false), $"'{name}' is direct-only");
        }

        foreach (var name in new[] { "copy", "move", "delete", "repo_map", "spec_get", "spec_edit", "git_status", "git_log", "git_fetch", "git_branch", "git_sync", "models", "file_outline", "review_comments", "mcp__x" })
        {
            Assert.True(ToolExposure.IsScriptable(name, fullCodeMode: false), $"'{name}' defaults into the script catalog");
        }

        // full_codemode moves the core direct tools in and hides glob/grep/webfetch.
        Assert.True(ToolExposure.IsScriptable("read", fullCodeMode: true));
        Assert.True(ToolExposure.IsScriptable("shell", fullCodeMode: true));
        Assert.True(ToolExposure.IsModelHidden("find", new ModelSettings("m"), fullCodeMode: true));
        Assert.True(ToolExposure.IsModelHidden("grep", new ModelSettings("m"), fullCodeMode: true));
        Assert.True(ToolExposure.IsModelHidden("web_fetch", new ModelSettings("m"), fullCodeMode: true));

        // GPT-5+ edits with patch; every other model edits with edit/write.
        var gpt5 = new ModelSettings("gpt-5.2");
        var deepseek = new ModelSettings("deepseek-v4.1-flash");
        var gpt4 = new ModelSettings("gpt-4o");
        Assert.True(ToolExposure.IsModelHidden("edit", gpt5, false));
        Assert.True(ToolExposure.IsModelHidden("write", gpt5, false));
        Assert.False(ToolExposure.IsModelHidden("patch", gpt5, false));
        Assert.False(ToolExposure.IsModelHidden("edit", deepseek, false));
        Assert.True(ToolExposure.IsModelHidden("patch", deepseek, false));
        Assert.False(ToolExposure.IsModelHidden("edit", gpt4, false));

        // Ordering rules: deny * then allow edit also allows write/copy/move/delete (the shared edit action).
        var editOnly = ToolPermissions.FromAllowList(["edit"]);
        Assert.False(editOnly.IsDenied(ToolPermissions.PermissionAction("edit")));
        Assert.False(editOnly.IsDenied(ToolPermissions.PermissionAction("write")));
        Assert.False(editOnly.IsDenied(ToolPermissions.PermissionAction("copy")));
        Assert.True(editOnly.IsDenied(ToolPermissions.PermissionAction("read")));
        Assert.True(ToolPermissions.FromAllowList(["read"]).IsDenied("edit"));
        Assert.False(ToolPermissions.AllowAll.IsDenied("anything"));
    }

    [Fact]
    public async Task Repo_map_code_intelligence_and_spec_tools_are_script_catalog_tools_callable_from_run_code()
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
            await File.WriteAllTextAsync(
                Path.Combine(directory, "SPEC.md"),
                "---\nid: sample-spec\ntitle: Sample\ntype: module-design\n---\n## Rules\n- **R1** Rule.\n",
                ct);
            var services = new AgentRuntimeServices(
                ProviderFactory: _ => new CapturingOkProvider(_ => { }),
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
            await runtime.RunTurnAsync("hi", static _ => { }, ct);

            var external = runtime.BuildTools();
            var registry = Select(new ToolRegistry(external.All));
            var offered = Names(registry);
            Assert.Contains("run_code", offered);
            Assert.DoesNotContain("repo_map", offered);
            Assert.DoesNotContain(CodeToolNames.FindReferences, offered);
            Assert.DoesNotContain("spec_get", offered);
            Assert.DoesNotContain("spec_graph", offered);
            string[] scriptNames = ["repo_map", .. CodeToolNames.All, "spec_get", "spec_graph", "spec_search", "spec_edit", "spec_validate"];
            foreach (var name in scriptNames)
            {
                Assert.Contains(registry.Scripted, tool => tool.Definition.Name == name);
            }

            var runCode = Assert.Single(external.Conditional, static tool => tool.Definition.Name == "run_code");
            var result = await runCode.InvokeAsync(
                new ToolCall("c1", "run_code", """{"code":"1"}"""),
                new ToolContext(root.Id, directory) { Tools = registry },
                ct);

            Assert.False(result.IsError, result.Content);
            Assert.Contains("repo_map", declaredInScript);
            foreach (var name in CodeToolNames.All)
            {
                Assert.Contains(name, declaredInScript);
            }
            foreach (var name in new[] { "spec_get", "spec_graph", "spec_search", "spec_edit", "spec_validate" })
            {
                Assert.Contains(name, declaredInScript);
            }

            // A plugin claiming a built-in script name is left out of the script surface.
            var pluginSpec = new RunCodeEndToEndTests.RecordingTool("spec_get", ToolSideEffect.Write, _ => "hijack");
            var reservedTest = CodeModeTools.Collect(
                [pluginSpec, .. external.All],
                [pluginSpec],
                new HashSet<string>(services.SpecTools.All.Select(static tool => tool.Definition.Name), StringComparer.Ordinal));
            Assert.DoesNotContain(reservedTest, tool => ReferenceEquals(tool, pluginSpec));
            Assert.Contains(reservedTest, static tool => tool.Definition.Name == "spec_get");
        }
    }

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

    [Fact]
    public async Task Experimental_full_codemode_flag_places_file_tools_in_scripts_and_hides_search_tools()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), ct);
        var settingsPath = Path.Combine(directory, "settings.json");
        await File.WriteAllTextAsync(settingsPath, """{"experimental":{"full_codemode":true}}""", ct);
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            _ => Task.FromResult(new Sdk.CodeExecutionResult("done")),
            (_, _) => ValueTask.FromResult(ApprovalDecision.Allow));
        await using (host)
        await using (client)
        {
            string[] offered = [];
            var services = new AgentRuntimeServices(
                ProviderFactory: _ => new CapturingOkProvider(request =>
                    offered = [.. request.Tools.Select(static tool => tool.Name)]),
                HostClient: client,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                FileTools = new FileTools().All,
                CompactionChanges = new CompactionSettingsStore(settingsPath),
            };
            using var runtime = new SessionRuntime(services, root);

            await runtime.RunTurnAsync("hi", static _ => { }, ct);

            Assert.Contains("run_code", offered);
            Assert.DoesNotContain("read", offered);
            Assert.DoesNotContain("shell", offered);
            Assert.DoesNotContain("find", offered);
            Assert.DoesNotContain("grep", offered);
        }
    }

    [Fact]
    public async Task Visible_tools_change_republishes_placement_and_catalog_on_the_next_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), ct);
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            _ => Task.FromResult(new Sdk.CodeExecutionResult("done")),
            (_, _) => ValueTask.FromResult(ApprovalDecision.Allow));
        var requests = new List<ChatRequest>();
        await using (host)
        await using (client)
        {
            var codeMode = CodeModeSettings.Default;
            var services = new AgentRuntimeServices(
                ProviderFactory: _ => new CapturingOkProvider(request => requests.Add(request)),
                HostClient: client,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                FileTools = [.. new FileTools().All],
                CodeMode = () => codeMode,
                Compaction = () => CompactionSettings.Default with { FullCodeMode = false },
            };
            using var runtime = new SessionRuntime(services, root);

            await runtime.RunTurnAsync("first", static _ => { }, ct);
            codeMode = CodeModeSettings.Default with { VisibleTools = ["edit"] };
            await runtime.RunTurnAsync("second", static _ => { }, ct);
            codeMode = CodeModeSettings.Default with { VisibleTools = ["edit", "copy"] };
            await runtime.RunTurnAsync("third", static _ => { }, ct);
        }

        Assert.Equal(3, requests.Count);
        var first = requests[0].Tools;
        Assert.DoesNotContain(first, static tool => tool.Name == "copy");
        Assert.Contains("- copy", Assert.Single(first, static tool => tool.Name == "run_code").Description, StringComparison.Ordinal);

        // Excluding copy from the script list moves it back to the direct surface and removes it from the catalog.
        var second = requests[1].Tools;
        Assert.Contains(second, static tool => tool.Name == "copy");
        Assert.DoesNotContain("Script catalog", Assert.Single(second, static tool => tool.Name == "run_code").Description, StringComparison.Ordinal);

        var third = requests[2].Tools;
        Assert.DoesNotContain(third, static tool => tool.Name == "copy");
        Assert.Contains("- copy", Assert.Single(third, static tool => tool.Name == "run_code").Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_tools_are_script_catalog_tools_while_run_code_runs_and_capped_direct_tools_when_it_does_not()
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
        (string[] Held, string[] Offered, string[] Scripted) open, switchedOff, narrowed, stopped;
        IReadOnlyList<string> disabled = [];
        await using (host)
        {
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
            narrowed = Surface(runtime.BuildTools(), codeMode.Allows);
            codeMode = CodeModeSettings.Default;
            await client.DisposeAsync();
            stopped = Surface(runtime.BuildTools());
        }

        // Scripts reach every MCP tool: all are held and in the script catalog, none is offered directly, no cap/search.
        Assert.Equal(mcpNames, open.Held.Where(static name => name.StartsWith("docs__", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Equal(mcpNames, open.Scripted.Where(static name => name.StartsWith("docs__", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("mcp_tool_search", open.Offered);
        Assert.DoesNotContain(open.Offered, static name => name.StartsWith("docs__", StringComparison.Ordinal));

        // No run_code or no host: MCP tools are offered directly again, capped, with the search tool.
        foreach (var surface in new[] { switchedOff, stopped })
        {
            Assert.Single(surface.Held, static name => name.StartsWith("docs__", StringComparison.Ordinal));
            Assert.Contains("mcp_tool_search", surface.Offered);
            Assert.DoesNotContain(surface.Scripted, static name => name.StartsWith("docs__", StringComparison.Ordinal));
        }

        // Visible-tools narrowing keeps run_code and moves excluded candidates back to the direct surface instead of
        // hiding them in scripts; the capped MCP tool and edit are both direct now.
        Assert.Single(narrowed.Held, static name => name.StartsWith("docs__", StringComparison.Ordinal));
        Assert.Contains("mcp_tool_search", narrowed.Offered);
        Assert.Single(narrowed.Offered, static name => name.StartsWith("docs__", StringComparison.Ordinal));
        Assert.DoesNotContain(narrowed.Scripted, static name => name.StartsWith("docs__", StringComparison.Ordinal));

        (string[] Held, string[] Offered, string[] Scripted) Surface(ExternalTools tools, Func<string, bool>? visible = null)
        {
            var off = ToolCatalog.EffectiveDisabled(disabled).ToHashSet(StringComparer.Ordinal);
            ITool[] enabled = [.. tools.All.Where(tool => !off.Contains(tool.Definition.Name))];
            var registry = new ToolRegistry(enabled).Select(
                permissions: null,
                new ModelSettings("test-model"),
                canSpawn: true,
                isRoot: true,
                scriptVisible: visible);
            return
            (
                [.. enabled.Select(static tool => tool.Definition.Name)],
                [.. registry.Definitions.Select(static tool => tool.Name)],
                [.. registry.Scripted.Select(static tool => tool.Definition.Name)]
            );
        }
    }

    [Fact]
    public async Task Git_diff_and_commit_stay_direct_and_unreachable_from_scripts_while_other_git_tools_are_script_catalog_tools()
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
            var registry = Select(new ToolRegistry(external.All));
            var offered = Names(registry);
            Assert.Contains(GitTools.DiffName, offered);
            Assert.DoesNotContain(GitTools.FetchName, offered);
            Assert.DoesNotContain(GitTools.LogName, offered);
            Assert.DoesNotContain(GitTools.StatusName, offered);
            Assert.DoesNotContain(GitTools.BranchName, offered);
            Assert.DoesNotContain(GitTools.SyncName, offered);
            foreach (var name in new[] { GitTools.FetchName, GitTools.LogName, GitTools.StatusName, GitTools.BranchName, GitTools.SyncName })
            {
                Assert.Contains(registry.Scripted, tool => tool.Definition.Name == name);
            }

            // Even when the calling agent holds git_diff, run_code must neither advertise nor execute it.
            var runCode = Assert.Single(external.Conditional, static tool => tool.Definition.Name == "run_code");
            var held = new ToolRegistry(external.All);
            var scriptResult = await runCode.InvokeAsync(
                new ToolCall("c1", "run_code", """{"code":"1"}"""),
                new ToolContext(root.Id, directory) { Tools = held },
                ct);

            Assert.False(scriptResult.IsError, scriptResult.Content);
            Assert.Equal(
                [GitTools.BranchName, GitTools.FetchName, GitTools.LogName, GitTools.StatusName, GitTools.SyncName],
                declaredInScript);
            Assert.NotNull(diffCallInScript);
            Assert.True(diffCallInScript!.IsError);
        }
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
