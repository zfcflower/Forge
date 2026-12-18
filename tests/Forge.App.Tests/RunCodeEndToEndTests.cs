using System.Diagnostics;
using System.Globalization;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.HostClient;
using Xunit;
using Sdk = Forge.Plugin.Sdk;

namespace Forge.App.Tests;

/// <summary>
/// <c>run_code</c> through the real client against <see cref="FakeExtensionHost"/>: the inner calls a script makes come back
/// over the pipe and are resolved, held-checked and approved by the main program, so what the script can reach is decided
/// here and not by what the host forwards.
/// </summary>
public sealed class RunCodeEndToEndTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("runcode-e2e");

    public void Dispose() => TempDirectories.Delete(workspace);

    [Fact]
    public async Task A_scripts_inner_call_reaches_the_held_tool_and_its_answer_returns_to_the_script()
    {
        var echo = new RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
        string? seen = null;
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            async run =>
            {
                var answer = await run.CallAsync("echo", """{"text":"hi"}""");
                seen = answer.Content;
                return new Sdk.CodeExecutionResult("done");
            },
            AllowAll);
        await using (host)
        await using (client)
        {
            var result = await RunAsync(client, new Registry(echo), held: new Registry(echo));

            Assert.False(result.IsError);
            Assert.Equal("done", result.Content);
            Assert.Equal("[--- calls 1 total ---]\n#1 echo · ok", result.Footer);
            Assert.Equal("""echo:{"text":"hi"}""", seen);
            Assert.Equal(["""{"text":"hi"}"""], echo.Calls);
        }
    }

    [Fact]
    public async Task A_forwarded_call_to_a_tool_the_agent_does_not_hold_never_runs()
    {
        var write = new RecordingTool("write", ToolSideEffect.Write, _ => "written");
        Sdk.ToolResult? answer = null;
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            async run =>
            {
                answer = await run.CallAsync("write", """{"path":"a.txt"}""");
                return new Sdk.CodeExecutionResult("done");
            },
            AllowAll);
        await using (host)
        await using (client)
        {
            await RunAsync(client, new Registry(write), held: new Registry());

            Assert.Empty(write.Calls);
            Assert.NotNull(answer);
            Assert.True(answer.IsError);
            Assert.Equal("Unknown tool 'write'.", answer.Content);
        }
    }

    [Fact]
    public async Task A_failed_script_still_names_every_call_it_made_and_how_each_ended()
    {
        var write = new RecordingTool("write", ToolSideEffect.Write, _ => "written");
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            async run =>
            {
                await run.CallAsync("write", """{"path":"a.txt"}""");
                await run.CallAsync("write", """{"path":"secret.txt"}""");
                await run.CallAsync("shell", """{"command":"ls"}""");
                return new Sdk.CodeExecutionResult("boom", IsError: true);
            },
            (request, _) => ValueTask.FromResult(
                request.ArgumentsJson.Contains("secret", StringComparison.Ordinal)
                    ? ApprovalDecision.Deny
                    : ApprovalDecision.Allow));
        var reported = new List<InnerToolCall>();
        await using (host)
        await using (client)
        {
            var result = await RunAsync(client, new Registry(write), held: new Registry(write), reported.Add);

            Assert.True(result.IsError);
            Assert.Equal("boom", result.Content);
            // The header counts what did not succeed and names its numbers, and the lines lead with those calls: a reader sees
            // the failure before the successes, and no failure is left to a "… N more" that cannot name it.
            Assert.Equal(
                "[--- calls 3 total · 1 denied · 1 refused ---]\n"
                + "#2 write · denied · secret.txt — The main program denied 'write'.\n"
                + "#3 shell · refused · ls — Unknown tool 'shell'.\n"
                + "#1 write · ok · a.txt",
                result.Footer);
            Assert.Equal(
                [InnerCallOutcome.Ok, InnerCallOutcome.Denied, InnerCallOutcome.Refused],
                reported.Select(call => call.Outcome));
            Assert.Equal(["""{"path":"a.txt"}"""], write.Calls);
        }
    }

    [Fact]
    public async Task A_host_that_is_gone_answers_the_call_instead_of_throwing_out_of_the_tool()
    {
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            _ => Task.FromResult(new Sdk.CodeExecutionResult("unused", IsError: false)),
            AllowAll);
        await using (host)
        await using (client)
        {
            await client.StopAsync(TestContext.Current.CancellationToken);

            var tool = client.CreateRunCodeTool(new Registry());
            var context = new ToolContext("session", workspace);
            var result = await tool.InvokeAsync(
                    new ToolCall("call-1", "run_code", """{"code":"return 1;"}"""), context, CancellationToken.None)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            // A host that is gone is a failed tool result with the reason, not an exception thrown out of run_code.
            Assert.True(result.IsError);
            Assert.StartsWith("The script was not run:", result.Content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_call_the_budget_cut_off_is_still_named_with_why_it_ended()
    {
        var probe = new BlockingTool();
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            async run =>
            {
                try
                {
                    await run.CallAsync("probe", "{}");
                }
                catch (Exception)
                {
                    // The budget ended the run under the call; the script's own result is never read.
                }

                return new Sdk.CodeExecutionResult("partial", IsError: true);
            },
            AllowAll);
        await using (host)
        await using (client)
        {
            var options = new RunCodeProxyOptions
            {
                DefaultTimeout = TimeSpan.FromMilliseconds(500),
                MaxTimeout = TimeSpan.FromSeconds(10),
            };
            var tool = client.CreateRunCodeTool(new Registry(probe), options);
            var context = new ToolContext("session", workspace) { Tools = new Registry(probe) };
            var result = await tool.InvokeAsync(
                new ToolCall("call-1", "run_code", """{"code":"return 1;"}"""), context, CancellationToken.None)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            // The call was inside the tool when the budget fired: it may have half-run, so the ledger names it and says why.
            Assert.True(result.IsError);
            Assert.Contains("[--- calls 1 total · 1 failed ---]", result.Footer, StringComparison.Ordinal);
            Assert.Contains("#1 probe · failed — the run ended while this call was running", result.Footer, StringComparison.Ordinal);
        }
    }

    /// <summary>A tool that runs until its caller cancels it, standing in for a command the budget cuts off.</summary>
    private sealed class BlockingTool : ITool
    {
        public ToolDefinition Definition { get; } = new("probe", "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (ct.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelled))
            {
                await cancelled.Task.ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            return new ToolResult("ok");
        }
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
        await new Forge.IO.Tools.ReadTool().InvokeAsync(
            new ToolCall("r1", "read", """{"path":"owned.txt"}"""), direct, CancellationToken.None);
        var answers = new List<Sdk.ToolResult>();
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            async run =>
            {
                answers.Add(await run.CallAsync("write", """{"path":"unread.txt","content":"lost"}"""));
                answers.Add(await run.CallAsync("read", """{"path":"target.txt"}"""));
                answers.Add(await run.CallAsync("write", """{"path":"target.txt","content":"after"}"""));
                answers.Add(await run.CallAsync("read", """{"path":"peeked.txt"}"""));
                answers.Add(await run.CallAsync("write", """{"path":"owned.txt","content":"rewritten"}"""));
                return new Sdk.CodeExecutionResult("done");
            },
            AllowAll);
        await using (host)
        await using (client)
        {
            var tools = new Registry(new Forge.IO.Tools.ReadTool(), new Forge.IO.Tools.WriteTool());
            await RunAsync(client, tools, held: tools, fileVersions: agentFiles);
        }

        Assert.True(answers[0].IsError, answers[0].Content);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(workspace, "unread.txt")));
        Assert.False(answers[2].IsError, answers[2].Content);
        Assert.Equal("after", File.ReadAllText(Path.Combine(workspace, "target.txt")));
        Assert.False(answers[4].IsError, answers[4].Content);

        // Back in the agent: a write over a file the agent had read is its own work; a file only the script read - whether
        // the script then wrote it or not - still needs the agent's own read before a whole-file write.
        var owned = await new Forge.IO.Tools.WriteTool().InvokeAsync(
            new ToolCall("w1", "write", """{"path":"owned.txt","content":"again"}"""), direct, CancellationToken.None);
        var target = await new Forge.IO.Tools.WriteTool().InvokeAsync(
            new ToolCall("w2", "write", """{"path":"target.txt","content":"invented"}"""), direct, CancellationToken.None);
        var peeked = await new Forge.IO.Tools.WriteTool().InvokeAsync(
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
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            async run =>
            {
                await run.CallAsync("probe", """{"mode":"read"}""");
                await run.CallAsync("probe", """{"mode":"run"}""");
                return new Sdk.CodeExecutionResult("done");
            },
            (request, _) =>
            {
                lock (asked)
                {
                    asked.Add(request.SideEffect);
                }

                return ValueTask.FromResult(ApprovalDecision.Allow);
            });
        await using (host)
        await using (client)
        {
            var tools = new Registry(new PerCallTool());
            await RunAsync(client, tools, held: tools);
        }

        Assert.Equal([ToolSideEffect.ReadOnly, ToolSideEffect.Execute], asked);
    }

    /// <summary>
    /// The number a script's log block header prints is the number the run's ledger prints for that call: the main program
    /// assigns it once (the ledger's own counter), the call's result carries it back, and the script's facade names the value
    /// with it. Two numbers that could disagree would be worse than no numbers, so the link is asserted through a real host
    /// and a real executor rather than by feeding the facade an index.
    /// </summary>
    [Fact]
    public async Task Real_extension_host_prints_the_same_call_number_in_the_log_block_and_in_the_ledger()
    {
        var ct = TestContext.Current.CancellationToken;
        var echo = new RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
        var tools = new Registry(echo);
        var client = CreateRealHostClient("number");

        await client.StartAsync(ct);
        try
        {
            var runCode = client.CreateRunCodeTool(tools);
            var context = new ToolContext("session-number", workspace) { Tools = tools };

            var result = await runCode.InvokeAsync(
                new ToolCall(
                    "c1",
                    "run_code",
                    """{"code":"var answer = await Tools.CallAsync(\"echo\", new { path = \"src/a.cs\" }); Log(answer); return \"done\";"}"""),
                context,
                ct);

            Assert.False(result.IsError, result.Content);
            Assert.Equal(
                "[--- result ---]\ndone\n\n[--- log 1 · call #1: echo src/a.cs ---]\necho:{\"path\":\"src/a.cs\"}",
                result.Content);
            Assert.Equal("[--- calls 1 total ---]\n#1 echo · ok · src/a.cs", result.Footer);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Real_extension_host_runs_sequential_scripts_through_prewarmed_executors_and_shuts_down_cleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var echo = new RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
        var tools = new Registry(echo);
        var client = CreateRealHostClient("seq");

        await client.StartAsync(ct);
        try
        {
            var runCode = client.CreateRunCodeTool(tools);
            var context = new ToolContext("session-real", workspace) { Tools = tools };

            var first = await runCode.InvokeAsync(
                new ToolCall("c1", "run_code", """{"code":"await Tools.CallAsync(\"echo\", new { step = 1 })"}"""),
                context,
                ct);
            Assert.False(first.IsError, first.Content);
            Assert.Equal("[--- result ---]\necho:{\"step\":1}", first.Content);
            Assert.Equal("[--- calls 1 total ---]\n#1 echo · ok", first.Footer);

            var second = await runCode.InvokeAsync(
                new ToolCall(
                    "c2",
                    "run_code",
                    """{"code":"var names = string.Join(\",\", Tools.Names); var a = await Tools.CallAsync(\"echo\"); var b = await Tools.CallAsync(\"echo\", ParseJson(\"{\\\"step\\\":2}\")); var c = await Tools.CallAsync(\"echo\", (object?)null); return names + \"|\" + a + \"|\" + b + \"|\" + c;"}"""),
                context,
                ct);
            Assert.False(second.IsError, second.Content);
            Assert.Equal("[--- result ---]\necho|echo:{}|echo:{\"step\":2}|echo:{}", second.Content);
            Assert.Equal("[--- calls 3 total ---]\n#1 echo · ok\n#2 echo · ok\n#3 echo · ok", second.Footer);

            var invalidArgs = await runCode.InvokeAsync(
                new ToolCall("c3", "run_code", """{"code":"await Tools.CallAsync(\"echo\", 42)"}"""),
                context,
                ct);
            Assert.False(invalidArgs.IsError, invalidArgs.Content);
            Assert.Contains("Arguments for 'echo' must be a JSON object.", invalidArgs.Content, StringComparison.Ordinal);

            Assert.Equal(
                ["""{"step":1}""", "{}", """{"step":2}""", "{}"],
                echo.Calls);

            await client.StopAsync(ct);
            Assert.Equal(0, client.HostExitCode);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Real_extension_host_stops_cleanly_while_prewarm_and_compiler_warmup_are_in_flight()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = CreateRealHostClient("stop-early");

        await client.StartAsync(ct);
        try
        {
            // Stop immediately while background Roslyn and blank-executor pre-warming are still in flight.
            await client.StopAsync(ct);
            Assert.Equal(0, client.HostExitCode);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Real_extension_host_handles_concurrent_burst_beyond_prewarm_pool_and_shuts_down_cleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var echo = new RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
        var tools = new Registry(echo);
        var client = CreateRealHostClient("burst");

        await client.StartAsync(ct);
        try
        {
            var runCode = client.CreateRunCodeTool(tools);
            var context = new ToolContext("session-burst", workspace) { Tools = tools };

            // Launch 4 concurrent runs (> default prewarm pool of 2) so calls exercise ready take, in-flight claim, and on-demand spawn.
            var results = await Task.WhenAll(
                Enumerable.Range(1, 4).Select(index =>
                    runCode.InvokeAsync(
                        new ToolCall($"b{index}", "run_code", $$"""{"code":"await Tools.CallAsync(\"echo\", new { n = {{index}} })"}"""),
                        context,
                        ct).AsTask()));

            for (var index = 0; index < results.Length; index++)
            {
                Assert.False(results[index].IsError, results[index].Content);
                Assert.Equal($"[--- result ---]\necho:{{\"n\":{index + 1}}}", results[index].Content);
                Assert.Equal("[--- calls 1 total ---]\n#1 echo · ok", results[index].Footer);
            }

            await client.StopAsync(ct);
            Assert.Equal(0, client.HostExitCode);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Real_extension_host_deletes_live_workflow_extension_concurrently_with_status_queries()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = CreateRealHostClient("delete-lock");
        await client.StartAsync(ct);
        try
        {
            var staged = await client.StageExtensionAsync(
                new Sdk.ExtensionStageRequest(
                    "forge-smoke-ping",
                    "0.0.1",
                    Sdk.ExtensionKinds.Workflow,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["workflow.json"] = """{"version":1,"steps":[]}""" },
                    [],
                    [],
                    new Sdk.ExtensionToolSpec("forge_smoke_ping", "Ping smoke tool", """{"type":"object","properties":{}}""")),
                ct);
            Assert.Empty(staged.Diagnostics);

            await client.CommitExtensionAsync(
                new Sdk.ExtensionCommitRequest(staged.PluginId, staged.SourceHash, staged.DependencyHash, staged.SdkVersion),
                ct);

            // Hammer plugins.status concurrently while deleting to verify no manifest.json sharing lock blocks deletion on Windows.
            var statusTask = Task.Run(async () =>
            {
                for (var i = 0; i < 10; i++)
                {
                    await client.GetPluginStatusesAsync(ct);
                }
            }, ct);
            var deleteTask = client.DeletePluginAsync("forge-smoke-ping", "0.0.1", ct);
            await Task.WhenAll(statusTask, deleteTask);

            var remaining = await client.GetPluginStatusesAsync(ct);
            Assert.DoesNotContain(remaining, item => item.PluginId == "forge-smoke-ping");

            await client.StopAsync(ct);
            Assert.Equal(0, client.HostExitCode);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Real_extension_host_memory_relief_stops_the_prewarmed_executor_and_then_runs_scripts()
    {
        var ct = TestContext.Current.CancellationToken;
        var echo = new RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
        var tools = new Registry(echo);
        var client = CreateRealHostClient("relieve", out var dataDir);
        var logs = Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(logs);
        var executorStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(logs, "forge-executor-*.log");
        watcher.Created += (_, eventArgs) =>
        {
            // forge-executor-<date>_<pid>_<sequence>.log
            var name = Path.GetFileNameWithoutExtension(eventArgs.Name);
            var parts = name?.Split('_');
            if (parts is { Length: >= 3 } && int.TryParse(parts[^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
            {
                executorStarted.TrySetResult(pid);
            }
        };
        watcher.EnableRaisingEvents = true;

        await client.StartAsync(ct);
        try
        {
            // The host pre-warms one blank executor at startup; its own log file names the process. The relief request must
            // stop that process whether it is already in the ready pool or still connecting as an in-flight pre-warm.
            var pid = await executorStarted.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
            await client.RelieveMemoryAsync(ct);
            Assert.False(ProcessRunning(pid), $"the pre-warmed script executor (pid {pid}) is still running after memory relief");

            // A script run afterwards still works: the next call starts a fresh executor on demand.
            var result = await RunAsync(client, tools, tools);
            Assert.False(result.IsError, result.Content);
            Assert.Equal("[--- result ---]\n1", result.Content);

            await client.StopAsync(ct);
            Assert.Equal(0, client.HostExitCode);
        }
        finally
        {
            watcher.EnableRaisingEvents = false;
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Real_extension_host_memory_relief_keeps_a_running_worker_and_stops_it_once_idle()
    {
        var ct = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new GateTool(entered, release);
        var client = CreateRealHostClient(
            "relieve-worker",
            out _,
            toolName => string.Equals(toolName, gate.Definition.Name, StringComparison.Ordinal) ? gate : null);
        var toolsReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ToolsChanged += () =>
        {
            if (client.Tools.Any(static tool => tool.Definition.Name == "forge_relief_probe"))
            {
                toolsReady.TrySetResult();
            }
        };

        await client.StartAsync(ct);
        try
        {
            var staged = await client.StageExtensionAsync(
                new Sdk.ExtensionStageRequest(
                    "forge-relief-probe",
                    "0.0.1",
                    Sdk.ExtensionKinds.Plugin,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["plugin.cs"] = ReliefPluginSource },
                    [],
                    []),
                ct);
            Assert.Empty(staged.Diagnostics);
            await client.CommitExtensionAsync(
                new Sdk.ExtensionCommitRequest(staged.PluginId, staged.SourceHash, staged.DependencyHash, staged.SdkVersion),
                ct);
            await toolsReady.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

            var tool = Assert.Single(client.Tools, static candidate => candidate.Definition.Name == "forge_relief_probe");
            var context = new ToolContext("session-relief", workspace);

            // Hold one plugin execution open inside a host callback: memory relief must skip this plugin's worker.
            var blocked = tool.InvokeAsync(
                new ToolCall("probe-1", "forge_relief_probe", """{"block":true}"""),
                context,
                ct).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
            await client.RelieveMemoryAsync(ct);
            release.SetResult();
            var first = await blocked;
            Assert.False(first.IsError, first.Content);
            const string blockedPrefix = "blocked:released:";
            Assert.StartsWith(blockedPrefix, first.Content, StringComparison.Ordinal);
            var firstToken = first.Content[blockedPrefix.Length..];

            // Now the worker is idle: the next relief stops it, and the following call loads a fresh worker process.
            await client.RelieveMemoryAsync(ct);
            var second = await tool.InvokeAsync(
                new ToolCall("probe-2", "forge_relief_probe", "{}"),
                context,
                ct);
            Assert.False(second.IsError, second.Content);
            const string tokenPrefix = "token:";
            Assert.StartsWith(tokenPrefix, second.Content, StringComparison.Ordinal);
            var secondToken = second.Content[tokenPrefix.Length..];
            Assert.NotEqual(firstToken, secondToken);

            await client.StopAsync(ct);
            Assert.Equal(0, client.HostExitCode);
        }
        finally
        {
            release.TrySetResult();
            await client.DisposeAsync();
        }
    }

    private const string ReliefPluginSource = """
        using System;
        using System.Text.Json;
        using System.Threading;
        using System.Threading.Tasks;
        using Forge.Plugin.Sdk;

        public sealed class ProbePlugin : IPlugin
        {
            public PluginInfo Info => new("forge-relief-probe", "0.0.1", "memory relief probe");

            public void Register(IRegistrationContext context) => context.AddTool(new ProbeTool());
        }

        public sealed class ProbeTool : IPluginTool
        {
            private static readonly string WorkerToken = Guid.NewGuid().ToString("N");

            public ToolDeclaration Declaration { get; } = new("forge_relief_probe", "relief probe", "{}", ToolSideEffect.ReadOnly);

            public async Task<ToolResult> InvokeAsync(ToolInvocation invocation, CancellationToken ct)
            {
                if (invocation.Arguments.TryGetProperty("block", out var block) && block.GetBoolean())
                {
                    using var document = JsonDocument.Parse("{}");
                    var answer = await invocation.Host.CallToolAsync("relief_gate", document.RootElement, ct);
                    return new ToolResult("blocked:" + answer.Content + ":" + WorkerToken);
                }

                return new ToolResult("token:" + WorkerToken);
            }
        }
        """;

    private static bool ProcessRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private ExtensionHostClient CreateRealHostClient(string label) => CreateRealHostClient(label, out _);

    private ExtensionHostClient CreateRealHostClient(string label, out string dataDir, Func<string, ITool?>? toolResolver = null)
    {
        var repository = FindRepositoryRoot();
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
        var tfm = new DirectoryInfo(AppContext.BaseDirectory).Name;
        var hostDll = Path.Combine(repository, "src", "Forge.ExtensionHost", "bin", config, tfm, "Forge.ExtensionHost.dll");
        Assert.True(File.Exists(hostDll), $"Expected built ExtensionHost at '{hostDll}'.");

        dataDir = Path.Combine(workspace, "host-data-" + label + "-" + Guid.NewGuid().ToString("N")[..8]);
        var pluginsDir = Path.Combine(dataDir, "plugins");
        Directory.CreateDirectory(pluginsDir);

        return new ExtensionHostClient(
            new HostConnection
            {
                PipeName = "forge-test-host-" + Guid.NewGuid().ToString("N")[..12],
                HostExecutablePath = hostDll,
                RuntimePath = "dotnet",
            },
            toolResolver,
            AllowAll,
            new ExtensionHostClientOptions
            {
                DataDirectory = dataDir,
                PluginsDirectory = pluginsDir,
            });
    }

    private static string FindRepositoryRoot()
    {
        var current = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(current, "Forge.slnx")))
        {
            current = Path.GetDirectoryName(current.TrimEnd(Path.DirectorySeparatorChar))
                ?? throw new InvalidOperationException("Run tests from inside the Forge repository.");
        }

        return current;
    }

    /// <summary>A read-only host tool a plugin calls to hold its worker busy until the test releases it.</summary>
    private sealed class GateTool(TaskCompletionSource entered, TaskCompletionSource release) : ITool
    {
        public ToolDefinition Definition { get; } = new("relief_gate", "relief gate", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new ToolResult("released");
        }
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

    private async Task<ToolResult> RunAsync(
        ExtensionHostClient client,
        IToolRegistry surface,
        IToolRegistry held,
        Action<InnerToolCall>? inner = null,
        IFileVersionLedger? fileVersions = null)
    {
        var tool = client.CreateRunCodeTool(surface);
        var context = new ToolContext("session", workspace) { Tools = held, InnerCalls = inner, FileVersions = fileVersions };
        return await tool.InvokeAsync(
            new ToolCall("call-1", "run_code", """{"code":"return 1;"}"""), context, CancellationToken.None);
    }

    private static ValueTask<ApprovalDecision> AllowAll(ApprovalRequest request, CancellationToken ct) =>
        ValueTask.FromResult(ApprovalDecision.Allow);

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
