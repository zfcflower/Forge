using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Agents;
using Forge.IO.Tools;
using Forge.PluginRuntime;
using Forge.RunCodeHost;
using Forge.Worker.Contracts;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// <c>run_code</c> through the real <see cref="RunCodeService"/> and real CLR script worker: the inner calls a script makes
/// come back to the main program and are resolved, held-checked and approved there, so what the script can reach is decided
/// by the host and not by what the worker asks for.
/// </summary>
public sealed class RunCodeEndToEndTests : IDisposable
{
    private const string PluginSource =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Forge.Plugin.Sdk;

        public sealed record EchoArgs([property: PluginParameter("Text to echo")] string Text);

        [Plugin]
        public sealed class EchoPlugin
        {
            [PluginTool("echo", "Echoes through the host", SideEffect = ToolSideEffect.ReadOnly)]
            public async Task<PluginToolResult> Echo(EchoArgs args, PluginToolContext context, CancellationToken ct)
            {
                var answer = await context.Host.CallToolAsync(
                    "relay",
                    System.Text.Json.JsonSerializer.SerializeToElement(new { text = args.Text }),
                    ct);
                return new PluginToolResult(answer.Content, answer.IsError);
            }
        }
        """;

    private readonly string workspace = TempDirectories.Create("runcode-e2e");

    public void Dispose() => TempDirectories.Delete(workspace);

    [Fact]
    public async Task A_scripts_inner_call_reaches_the_held_tool_and_its_answer_returns()
    {
        var echo = new RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
        var registry = new Registry(echo);
        await using var host = new RunCodeTestHost(workspace);

        var result = await InvokeAsync(host, registry, registry, """
            var answer = await Tools.CallExternalAsync("echo", new { text = "hi" });
            return "done";
            """);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\ndone", result.Content);
        Assert.Equal("[--- calls 1 total ---]\n#1 echo \u00b7 ok", result.Footer);
        Assert.Equal(["""{"text":"hi"}"""], echo.Calls);
    }

    [Fact]
    public async Task A_sub_agents_script_call_is_approved_by_the_session_that_owns_its_agent_tree()
    {
        // A sub-agent (Reviewer and the like) runs on its own session id, so the app's tool router - which registers the
        // session that owns the tree - only knows the owning session. A script's inner call asking for the child session
        // found no scope at all and was denied before the policy was ever read: a read-only git_diff included.
        var echo = new RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
        var registry = new Registry(echo);
        var router = new ForgeSessionToolRouter();
        router.Register("root-session", new RegisteredScope(new DefaultApprovalPolicy(), echo));
        await using var host = new RunCodeTestHost(
            workspace,
            (sessionId, request, ct) => router.ApproveAsync(sessionId, request, ct));
        var tool = host.CreateTool(registry);
        var context = new ToolContext("child-session", host.Workspace)
        {
            OwnerSessionId = "root-session",
            Tools = registry,
        };

        var result = await tool.InvokeAsync(
            new ToolCall("call-1", "run_code", """{"code":"return (await Tools.CallExternalAsync(\"echo\")).ValueOrThrow();"}"""),
            context,
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\necho:{}", result.Content);
        Assert.Equal("[--- calls 1 total ---]\n#1 echo \u00b7 ok", result.Footer);
        Assert.Equal(["{}"], echo.Calls);
    }

    [Fact]
    public async Task A_script_call_to_a_tool_the_agent_does_not_hold_never_runs()
    {
        var write = new RecordingTool("write", ToolSideEffect.Write, _ => "written");
        var surface = new Registry(write);
        await using var host = new RunCodeTestHost(workspace);

        var result = await InvokeAsync(
            host,
            surface,
            held: new Registry(),
            """
            var answer = await Tools.CallExternalAsync("write", new { path = "a.txt" });
            return answer.Error;
            """);

        Assert.Empty(write.Calls);
        Assert.False(result.IsError, result.Content);
        Assert.Contains("Tool 'write' is not available to this agent.", result.Content, StringComparison.Ordinal);
        Assert.Null(result.Footer);
    }

    [Fact]
    public async Task A_failed_script_still_names_every_call_it_made_and_how_each_ended()
    {
        var write = new RecordingTool("write", ToolSideEffect.Write, _ => "written");
        var registry = new Registry(write);
        await using var host = new RunCodeTestHost(
            workspace,
            (sessionId, request, ct) => ValueTask.FromResult(
                request.ArgumentsJson.Contains("secret", StringComparison.Ordinal)
                    ? ApprovalDecision.Deny
                    : ApprovalDecision.Allow));
        var reported = new List<InnerToolCall>();

        var result = await InvokeAsync(
            host,
            registry,
            registry,
            """
            await Tools.CallExternalAsync("write", new { path = "a.txt" });
            await Tools.CallExternalAsync("write", new { path = "secret.txt" });
            throw new InvalidOperationException("boom");
            """,
            inner: reported.Add);

        Assert.True(result.IsError);
        Assert.Contains("boom", result.Content, StringComparison.Ordinal);
        Assert.Equal(
            "[--- calls 2 total \u00b7 1 denied ---]\n"
            + "#2 write \u00b7 denied \u00b7 secret.txt \u2014 The main program denied 'write'.\n"
            + "#1 write \u00b7 ok \u00b7 a.txt",
            result.Footer);
        Assert.Equal(
            [InnerCallOutcome.Ok, InnerCallOutcome.Denied],
            reported.Select(call => call.Outcome));
        Assert.Equal(["""{"path":"a.txt"}"""], write.Calls);
    }

    [Fact]
    public async Task An_inner_result_is_cut_once_at_a_utf8_scalar_boundary_across_the_worker_boundary()
    {
        var echo = new RecordingTool("echo", ToolSideEffect.ReadOnly, _ => "你好世界");
        var registry = new Registry(echo);
        await using var host = new RunCodeTestHost(workspace);

        var result = await InvokeAsync(
            host,
            registry,
            registry,
            """
            var text = (await Tools.CallExternalAsync("echo", new { })).ValueOrThrow();
            return text;
            """,
            options: new RunCodeProxyOptions
            {
                Execution = new Forge.Plugin.Sdk.CodeExecutionOptions { MaxInnerResultBytes = 10 },
            });

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\n你好世\n[--- tool result truncated \u00b7 kept 9 of 12 bytes ---]",
            result.Content);
        Assert.Contains("#1 echo \u00b7 ok", result.Footer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_disposed_run_code_service_answers_the_call_instead_of_throwing_out_of_the_tool()
    {
        var host = new RunCodeTestHost(workspace);
        var tool = host.CreateTool(new Registry());
        var context = new ToolContext("session", workspace);
        await host.DisposeAsync();

        var result = await tool.InvokeAsync(
                new ToolCall("call-1", "run_code", """{"code":"return 1;"}"""), context, CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        // A service that is gone is a failed tool result with the reason, not an exception thrown out of run_code.
        Assert.True(result.IsError);
        Assert.StartsWith("The script was not run:", result.Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.5")]
    [InlineData("1.5")]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task A_timeout_that_is_not_a_positive_whole_number_is_refused_before_the_script_runs(string timeoutSeconds)
    {
        await using var host = new RunCodeTestHost(workspace);
        var tool = host.CreateTool(new Registry());

        var result = await tool.InvokeAsync(
            new ToolCall("call-1", "run_code", $$"""{"code":"return 1;","timeoutSeconds":{{timeoutSeconds}}}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("'timeoutSeconds' must be a positive whole number.", result.Content);
        Assert.Null(result.Footer);
    }

    [Fact]
    public async Task A_boundary_tool_held_by_the_agent_is_not_callable_from_a_script()
    {
        var extension = new RecordingTool("extension", ToolSideEffect.Write, _ => "created");
        var registry = new Registry(extension);
        await using var host = new RunCodeTestHost(workspace);

        var result = await InvokeAsync(
            host,
            registry,
            registry,
            """
            var answer = await Tools.CallExternalAsync("extension", new { });
            return answer.Error;
            """);

        Assert.False(result.IsError, result.Content);
        Assert.Contains("Unknown tool 'extension'.", result.Content, StringComparison.Ordinal);
        Assert.Empty(extension.Calls);
        Assert.Null(result.Footer);
    }

    [Fact]
    public async Task A_call_the_budget_cut_off_is_still_named_with_why_it_ended()
    {
        var clock = new RunCodeTestClock();
        var probe = new BlockingTool();
        var registry = new Registry(probe);
        await using var host = new RunCodeTestHost(workspace, timeProvider: clock);
        var tool = host.CreateTool(
            registry,
            new RunCodeProxyOptions { DefaultTimeout = TimeSpan.FromSeconds(5), MaxTimeout = TimeSpan.FromSeconds(10) });
        var context = new ToolContext("session", workspace) { Tools = registry };
        var pending = tool.InvokeAsync(
            new ToolCall("call-1", "run_code", """{"code":"await Tools.CallExternalAsync(\"probe\");"}"""),
            context,
            CancellationToken.None).AsTask();

        await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(6));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        // The call was inside the tool when the budget fired: it may have half-run, so the ledger names it and says why.
        Assert.True(result.IsError);
        Assert.Contains("[--- calls 1 total \u00b7 1 failed ---]", result.Footer, StringComparison.Ordinal);
        Assert.Contains("#1 probe \u00b7 failed \u2014 the run ended while this call was running", result.Footer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scripts_whole_file_write_needs_a_read_first_and_only_writes_over_what_the_agent_saw_count_for_it()
    {
        File.WriteAllText(Path.Combine(workspace, "unread.txt"), "keep");
        File.WriteAllText(Path.Combine(workspace, "target.txt"), "before");
        File.WriteAllText(Path.Combine(workspace, "peeked.txt"), "seen by the script only");
        File.WriteAllText(Path.Combine(workspace, "owned.txt"), "read by the agent");
        var agentFiles = new AgentHost(new AgentHostOptions
        {
            Providers = static _ => throw new NotSupportedException("no turn runs"),
            Tools = [],
            Layers = new PromptLayers("system", null, null),
        }).CreateRoot("session", workspace).FileVersions;
        var direct = new ToolContext("session", workspace) { FileVersions = agentFiles };
        await new ReadTool().InvokeAsync(
            new ToolCall("r1", "read", """{"path":"owned.txt"}"""), direct, CancellationToken.None);
        var tools = new Registry(new ReadTool(), new WriteTool());
        await using var host = new RunCodeTestHost(workspace);

        var result = await InvokeAsync(
            host,
            tools,
            tools,
            """
            await Tools.CallExternalAsync("write", new { path = "unread.txt", content = "lost" });
            await Tools.CallExternalAsync("read", new { path = "target.txt" });
            await Tools.CallExternalAsync("write", new { path = "target.txt", content = "after" });
            await Tools.CallExternalAsync("read", new { path = "peeked.txt" });
            await Tools.CallExternalAsync("write", new { path = "owned.txt", content = "rewritten" });
            return "done";
            """,
            fileVersions: agentFiles);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(workspace, "unread.txt")));
        Assert.Equal("after", File.ReadAllText(Path.Combine(workspace, "target.txt")));
        Assert.Equal("rewritten", File.ReadAllText(Path.Combine(workspace, "owned.txt")));
        Assert.StartsWith("[--- calls 5 total \u00b7 1 failed ---]", result.Footer, StringComparison.Ordinal);

        // Back in the agent: a write over a file the agent had read is its own work; a file only the script read - whether
        // the script then wrote it or not - still needs the agent's own read before a whole-file write.
        var owned = await new WriteTool().InvokeAsync(
            new ToolCall("w1", "write", """{"path":"owned.txt","content":"again"}"""), direct, CancellationToken.None);
        var target = await new WriteTool().InvokeAsync(
            new ToolCall("w2", "write", """{"path":"target.txt","content":"invented"}"""), direct, CancellationToken.None);
        var peeked = await new WriteTool().InvokeAsync(
            new ToolCall("w3", "write", """{"path":"peeked.txt","content":"overwrite"}"""), direct, CancellationToken.None);
        Assert.False(owned.IsError, owned.Content);
        Assert.True(target.IsError, target.Content);
        Assert.True(peeked.IsError, peeked.Content);
        Assert.Equal("after", File.ReadAllText(Path.Combine(workspace, "target.txt")));
        Assert.Equal("seen by the script only", File.ReadAllText(Path.Combine(workspace, "peeked.txt")));
    }

    [Fact]
    public async Task A_scripts_call_is_approved_by_what_that_call_does_not_by_the_tools_broadest_effect()
    {
        // shell reads or executes depending on the line; the script path used to ask with the tool's declared Execute, so a
        // line that only reads raised a card in a script and none as a direct call.
        var asked = new List<ToolSideEffect>();
        var registry = new Registry(new PerCallTool());
        await using var host = new RunCodeTestHost(
            workspace,
            (sessionId, request, ct) =>
            {
                lock (asked)
                {
                    asked.Add(request.SideEffect);
                }

                return ValueTask.FromResult(ApprovalDecision.Allow);
            });

        var result = await InvokeAsync(
            host,
            registry,
            registry,
            """
            await Tools.CallExternalAsync("probe", new { mode = "read" });
            await Tools.CallExternalAsync("probe", new { mode = "run" });
            return "done";
            """);

        Assert.False(result.IsError, result.Content);
        Assert.Equal([ToolSideEffect.ReadOnly, ToolSideEffect.Execute], asked);
    }

    /// <summary>
    /// The number a script's log block header prints is the number the run's ledger prints for that call: the main program
    /// assigns it once (the ledger's own counter), the call's result carries it back, and the script's facade names the value
    /// with it. Two numbers that could disagree would be worse than no numbers, so the link is asserted through a real
    /// worker and a real service rather than by feeding the facade an index.
    /// </summary>
    [Fact]
    public async Task A_scripts_log_block_and_call_ledger_use_the_same_call_number()
    {
        var echo = new RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
        var registry = new Registry(echo);
        await using var host = new RunCodeTestHost(workspace);

        var result = await InvokeAsync(
            host,
            registry,
            registry,
            """
            var answer = await Tools.CallExternalAsync("echo", new { path = "src/a.cs" });
            Log(answer);
            return "done";
            """);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\ndone\n\n[--- log 1 \u00b7 call #1: echo src/a.cs ---]\necho:{\"path\":\"src/a.cs\"}",
            result.Content);
        Assert.Equal("[--- calls 1 total ---]\n#1 echo \u00b7 ok \u00b7 src/a.cs", result.Footer);
    }

    [Fact]
    public async Task Sequential_scripts_share_the_service_and_name_the_tools_they_see()
    {
        var echo = new RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
        var tools = new Registry(echo);
        await using var host = new RunCodeTestHost(workspace);
        var runCode = host.CreateTool(tools);
        var context = new ToolContext("session-real", workspace) { Tools = tools };

        var first = await runCode.InvokeAsync(
            new ToolCall("c1", "run_code", """{"code":"await Tools.CallExternalAsync(\"echo\", new { step = 1 })"}"""),
            context,
            TestContext.Current.CancellationToken);
        Assert.False(first.IsError, first.Content);
        Assert.Equal("[--- result ---]\necho:{\"step\":1}", first.Content);
        Assert.Equal("[--- calls 1 total ---]\n#1 echo \u00b7 ok", first.Footer);

        var second = await runCode.InvokeAsync(
            new ToolCall(
                "c2",
                "run_code",
                """{"code":"var names = string.Join(\",\", Tools.Names); var a = await Tools.CallExternalAsync(\"echo\"); var b = await Tools.CallExternalAsync(\"echo\", ParseJson(\"{\\\"step\\\":2}\")); var c = await Tools.CallExternalAsync(\"echo\", (object?)null); return names + \"|\" + a + \"|\" + b + \"|\" + c;"}"""),
            context,
            TestContext.Current.CancellationToken);
        Assert.False(second.IsError, second.Content);
        Assert.Equal("[--- result ---]\necho|echo:{}|echo:{\"step\":2}|echo:{}", second.Content);
        Assert.Equal("[--- calls 3 total ---]\n#1 echo \u00b7 ok\n#2 echo \u00b7 ok\n#3 echo \u00b7 ok", second.Footer);

        var invalidArgs = await runCode.InvokeAsync(
            new ToolCall("c3", "run_code", """{"code":"await Tools.CallExternalAsync(\"echo\", 42)"}"""),
            context,
            TestContext.Current.CancellationToken);
        Assert.False(invalidArgs.IsError, invalidArgs.Content);
        Assert.Contains("Arguments for 'echo' must be a JSON object.", invalidArgs.Content, StringComparison.Ordinal);

        Assert.Equal(
            ["""{"step":1}""", "{}", """{"step":2}""", "{}"],
            echo.Calls);
    }

    [Fact]
    public async Task Concurrent_scripts_run_through_the_worker_pool_and_all_answer()
    {
        var ct = TestContext.Current.CancellationToken;
        var echo = new RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
        var tools = new Registry(echo);
        await using var host = new RunCodeTestHost(workspace, maxConcurrent: 4, prewarmTarget: 1);
        var runCode = host.CreateTool(tools);
        var context = new ToolContext("session-burst", workspace) { Tools = tools };

        // More concurrent runs than the prewarm target so calls exercise ready take and on-demand worker spawn together.
        var results = await Task.WhenAll(
            Enumerable.Range(1, 4).Select(index =>
                runCode.InvokeAsync(
                    new ToolCall($"b{index}", "run_code", $$"""{"code":"await Tools.CallExternalAsync(\"echo\", new { n = {{index}} })"}"""),
                    context,
                    ct).AsTask()));

        for (var index = 0; index < results.Length; index++)
        {
            Assert.False(results[index].IsError, results[index].Content);
            Assert.Equal($"[--- result ---]\necho:{{\"n\":{index + 1}}}", results[index].Content);
            Assert.Equal("[--- calls 1 total ---]\n#1 echo \u00b7 ok", results[index].Footer);
        }
    }

    [Fact]
    public async Task A_plugin_stages_commits_invokes_through_its_worker_and_deletes_while_status_is_read()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = Path.Combine(workspace, "plugin-runtime");
        var plugins = Path.Combine(data, "plugins");
        Directory.CreateDirectory(plugins);
        await using var runtime = new PluginRuntimeService(new PluginRuntimeOptions
        {
            PluginsDirectory = plugins,
            DataDirectory = data,
        });
        var installed = await runtime.InstallSourceAsync(
            new PluginInstallRequest
            {
                PluginId = "echo.plugin",
                Version = "1.0.0",
                Source = PluginSource,
                Permissions = [new WorkerPermissionSpec { Kind = 0, Scope = "project" }],
            },
            ct);
        Assert.True(installed.Success, installed.ErrorText ?? string.Join("\n", installed.Diagnostics));
        var committed = Assert.IsType<InstalledPlugin>(installed.Installed);
        Assert.True(committed.IsRunnable, committed.Problem);

        var tools = await runtime.ListAvailableToolsAsync(ct);
        var descriptor = Assert.Single(tools);
        Assert.Equal(("echo.plugin", "echo"), (descriptor.PluginId, descriptor.Tool.Name));

        var response = await runtime.InvokeToolAsync(
            "echo.plugin",
            new ExecutePluginToolRequest
            {
                ToolName = "echo",
                ArgumentsJson = """{"text":"hi"}""",
                Context = new WorkerCallContext { RunId = "run-1", SessionId = "session-1", WorkingDirectory = workspace },
                TimeoutMilliseconds = 30_000,
            },
            (call, context, token) => Task.FromResult(new ToolCallResponse
            {
                Content = $"relayed-{call.ToolName}:relay",
                Index = 1,
            }),
            ct);
        Assert.False(response.IsError, response.Content);
        Assert.Equal("relayed-relay:relay", response.Content);

        // Deleting the plugin while its status is being read must not race the package directory.
        var reads = Task.Run(async () =>
        {
            for (var index = 0; index < 10; index++)
            {
                _ = await runtime.ListInstalledAsync(ct);
            }
        }, ct);
        await runtime.DeletePluginAsync("echo.plugin", ct);
        await reads;
        Assert.DoesNotContain(await runtime.ListInstalledAsync(ct), plugin => plugin.PluginId == "echo.plugin");
    }

    private static async Task<ToolResult> InvokeAsync(
        RunCodeTestHost host,
        IToolRegistry surface,
        IToolRegistry held,
        string code,
        Action<InnerToolCall>? inner = null,
        IFileVersionLedger? fileVersions = null,
        RunCodeProxyOptions? options = null)
    {
        var tool = host.CreateTool(surface, options);
        var context = new ToolContext("session", host.Workspace) { Tools = held, InnerCalls = inner, FileVersions = fileVersions };
        var args = JsonSerializer.Serialize(new { code });
        return await tool.InvokeAsync(new ToolCall("call-1", "run_code", args), context, CancellationToken.None);
    }

    private sealed class BlockingTool : ITool
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ToolDefinition Definition { get; } = new("probe", "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Entered.TrySetResult();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (ct.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelled))
            {
                await cancelled.Task.ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            return new ToolResult("ok");
        }
    }

    /// <summary>One registered session in the app's tool router: its policy and the tools its host resolves.</summary>
    private sealed class RegisteredScope(IApprovalPolicy policy, params ITool[] tools) : IForgeSessionToolScope
    {
        public IApprovalPolicy Policy { get; } = policy;

        public IApprovalHandler? ApprovalHandler => null;

        public ITool? FindTool(string toolName) =>
            tools.FirstOrDefault(tool => string.Equals(tool.Definition.Name, toolName, StringComparison.Ordinal));
    }

    /// <summary>A tool that declares Execute and answers per call, the way shell does.</summary>
    private sealed class PerCallTool : ITool, IToolSideEffectResolver
    {
        public ToolDefinition Definition { get; } = new("probe", "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.Execute;

        public ToolSideEffect Resolve(ToolCall call) =>
            call.ArgumentsJson.Contains("read", StringComparison.Ordinal) ? ToolSideEffect.ReadOnly : ToolSideEffect.Execute;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    internal sealed class RecordingTool(string name, ToolSideEffect sideEffect, Func<string, string> answer) : ITool
    {
        public List<string> Calls { get; } = [];

        public ToolDefinition Definition { get; } = new(name, name, "{}");

        public ToolSideEffect SideEffect { get; } = sideEffect;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            lock (Calls)
            {
                Calls.Add(call.ArgumentsJson);
            }

            return ValueTask.FromResult(new ToolResult(answer(call.ArgumentsJson)));
        }
    }

    internal sealed class Registry(params ITool[] tools) : IToolRegistry
    {
        public IReadOnlyList<ITool> Tools { get; } = tools;

        public bool TryGet(string name, out ITool tool)
        {
            tool = tools.FirstOrDefault(candidate => candidate.Definition.Name == name)!;
            return tool is not null;
        }
    }
}
