using Forge.ClrWorker;
using Forge.Plugin.Sdk;
using Forge.Scripting;
using Forge.Worker.Contracts;
using Forge.WorkerHost;
using Xunit;

namespace Forge.App.Tests;

/// <summary>Starts a real worker through the reusable host handle: pipe server, env allowlist, handshake and disposal.</summary>
public sealed class WorkerHostTests
{
    [Fact]
    public async Task WorkerHandle_starts_a_script_worker_handshakes_executes_and_reaps_it_on_dispose()
    {
        var executable = WorkerHostOptions.Locate();
        Assert.False(string.IsNullOrWhiteSpace(executable));
        var data = TempDirectories.Create("worker-host");
        try
        {
            await using var handle = await WorkerHandle.StartAsync(
                new WorkerHostOptions
                {
                    PipeName = WorkerHostOptions.NewPipeName(),
                    Mode = WorkerProtocol.ModeScript,
                    ExecutablePath = executable!,
                    DataDirectory = data,
                    ScriptGcHeapHardLimitBytes = 512L * 1024 * 1024,
                },
                static (type, payload, _) =>
                {
                    Assert.Equal(WorkerProtocol.OperationHostToolCall, type);
                    var call = payload.DeserializeToolCall();
                    return Task.FromResult(WorkerPayload.From(
                        new ToolCallResponse { Content = "answer:" + call.ToolName, Index = 1 },
                        WorkerJsonContext.Default.ToolCallResponse));
                },
                TestContext.Current.CancellationToken);

            var hello = await handle.Hello;
            Assert.Equal(WorkerProtocol.Version, hello.ProtocolVersion);
            Assert.Equal(WorkerProtocol.ContractHash, hello.ContractHash);
            Assert.Equal(WorkerProtocol.ModeScript, hello.Mode);

            var compiled = await new ScriptCodeCompiler().CompileAsync(
                """
                var answer = await Tools.CallExternalAsync("echo", new { text = "hi" });
                return answer.Value;
                """,
                new CodeExecutionOptions(),
                TestContext.Current.CancellationToken);
            Assert.True(compiled.Ok, compiled.Error);
            Assert.NotNull(compiled.Image);
            Assert.NotNull(compiled.Descriptor);

            var response = await handle.Channel.RequestAsync<ExecuteScriptRequest, ExecuteScriptResponse>(
                WorkerProtocol.OperationExecuteScript,
                new ExecuteScriptRequest
                {
                    Image = compiled.Image,
                    Descriptor = ScriptProtocol.ToDto(compiled.Descriptor),
                    Context = new WorkerCallContext
                    {
                        RunId = "run-host",
                        SessionId = "session-host",
                        WorkingDirectory = data,
                    },
                    TimeoutMilliseconds = 30_000,
                    Tools = [new WorkerToolDeclaration { Name = "echo", Description = "echo", InputSchemaJson = "{}", SideEffect = 0 }],
                },
                WorkerJsonContext.Default.ExecuteScriptRequest,
                WorkerJsonContext.Default.ExecuteScriptResponse,
                TestContext.Current.CancellationToken);
            Assert.False(response.IsError);
            Assert.Equal("[--- result ---]\nanswer:echo", response.Content);
        }
        finally
        {
            TempDirectories.Delete(data);
        }
    }

    [Fact]
    public async Task Script_supervisor_relays_tool_calls_with_the_bound_context_and_executes_the_script()
    {
        var executable = WorkerHostOptions.Locate();
        Assert.False(string.IsNullOrWhiteSpace(executable));
        var data = TempDirectories.Create("script-supervisor");
        try
        {
            await using var supervisor = new ScriptWorkerSupervisor(executable!, data, maxConcurrent: 1);
            ToolCallRequest? seen = null;
            WorkerCallContext? seenContext = null;
            var result = await supervisor.ExecuteAsync(
                new ScriptRunRequest
                {
                    Code =
                        """
                        var answer = await Tools.CallExternalAsync("echo", new { text = "hi" });
                        return answer.Value;
                        """,
                    Context = new WorkerCallContext
                    {
                        RunId = "run-supervisor",
                        SessionId = "session-supervisor",
                        WorkingDirectory = data,
                    },
                    Tools = [new WorkerToolDeclaration { Name = "echo", Description = "echo", InputSchemaJson = "{}", SideEffect = 0 }],
                    TimeoutMilliseconds = 30_000,
                },
                (call, context, _) =>
                {
                    seen = call;
                    seenContext = context;
                    return Task.FromResult(new ToolCallResponse { Content = "relayed:" + call.ToolName, Index = 1 });
                },
                TestContext.Current.CancellationToken);

            Assert.False(result.IsError, result.Content);
            Assert.Equal("[--- result ---]\nrelayed:echo", result.Content);
            Assert.Equal("run-supervisor", seen?.RunId);
            Assert.Equal("echo", seen?.ToolName);
            Assert.Equal("run-supervisor", seenContext?.RunId);
            Assert.Equal("session-supervisor", seenContext?.SessionId);
        }
        finally
        {
            TempDirectories.Delete(data);
        }
    }

    [Fact]
    public async Task Script_supervisor_kills_a_script_that_ignores_its_timeout()
    {
        var executable = WorkerHostOptions.Locate();
        Assert.False(string.IsNullOrWhiteSpace(executable));
        var data = TempDirectories.Create("script-supervisor-timeout");
        try
        {
            await using var supervisor = new ScriptWorkerSupervisor(executable!, data, maxConcurrent: 1);
            var result = await supervisor.ExecuteAsync(
                new ScriptRunRequest
                {
                    Code = "while (true) { }",
                    Context = new WorkerCallContext
                    {
                        RunId = "run-timeout",
                        SessionId = "session-timeout",
                        WorkingDirectory = data,
                    },
                    TimeoutMilliseconds = 200,
                },
                static (_, _, _) => Task.FromException<ToolCallResponse>(new InvalidOperationException("no tool call expected")),
                TestContext.Current.CancellationToken);

            Assert.True(result.IsError);
            Assert.True(result.RequiresTermination || result.Content.Contains("timeout", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TempDirectories.Delete(data);
        }
    }

    [Fact]
    public async Task Plugin_supervisor_compiles_loads_and_invokes_a_plugin_in_a_real_worker_process()
    {
        var executable = WorkerHostOptions.Locate();
        Assert.False(string.IsNullOrWhiteSpace(executable));
        var data = TempDirectories.Create("plugin-supervisor");
        try
        {
            await using var supervisor = new PluginWorkerSupervisor(executable!, data, maxLive: 2);
            var compiled = await supervisor.CompileAsync(
                new CompilePluginRequest
                {
                    PluginId = "supervisor.plugin",
                    Version = "1.0.0",
                    Source =
                        """
                        using System.Threading;
                        using System.Threading.Tasks;
                        using Forge.Plugin.Sdk;

                        public sealed record AddArgs(int Left, int Right);

                        [Plugin]
                        public sealed class AddPlugin
                        {
                            [PluginTool("add", "Adds two integers", SideEffect = ToolSideEffect.ReadOnly)]
                            public Task<PluginToolResult> Add(AddArgs args, PluginToolContext context, CancellationToken ct) =>
                                Task.FromResult(new PluginToolResult((args.Left + args.Right).ToString()));
                        }
                        """,
                },
                TestContext.Current.CancellationToken);
            Assert.True(compiled.Success, compiled.ErrorText);

            await supervisor.LoadAsync(
                new LoadPluginRequest { Manifest = compiled.Manifest!, Assembly = compiled.Assembly! },
                TestContext.Current.CancellationToken);
            Assert.Equal(1, supervisor.LiveWorkers);

            var result = await supervisor.InvokeToolAsync(
                "supervisor.plugin",
                "1.0.0",
                new ExecutePluginToolRequest
                {
                    ToolName = "add",
                    ArgumentsJson = """{"left":20,"right":22}""",
                    Context = new WorkerCallContext
                    {
                        RunId = "run-plugin-supervisor",
                        SessionId = "session-plugin-supervisor",
                        WorkingDirectory = data,
                    },
                    TimeoutMilliseconds = 30_000,
                },
                static (_, _, _) => Task.FromException<ToolCallResponse>(new InvalidOperationException("no host call expected")),
                TestContext.Current.CancellationToken);
            Assert.False(result.IsError);
            Assert.Equal("42", result.Content);

            await supervisor.StopPluginAsync("supervisor.plugin", TestContext.Current.CancellationToken);
            Assert.Equal(0, supervisor.LiveWorkers);
        }
        finally
        {
            TempDirectories.Delete(data);
        }
    }

    [Fact]
    public async Task Plugin_supervisor_keeps_a_worker_after_cooperative_cancel_and_drops_one_that_ignores_cancel()
    {
        var ct = TestContext.Current.CancellationToken;
        var executable = WorkerHostOptions.Locate();
        Assert.False(string.IsNullOrWhiteSpace(executable));
        var data = TempDirectories.Create("plugin-cancel");
        try
        {
            await using var supervisor = new PluginWorkerSupervisor(executable!, data, maxLive: 1);
            var compiled = await supervisor.CompileAsync(
                new CompilePluginRequest
                {
                    PluginId = "cancel.plugin",
                    Version = "1.0.0",
                    Source =
                        """
                        using System.Text.Json;
                        using System.Threading;
                        using System.Threading.Tasks;
                        using Forge.Plugin.Sdk;

                        public sealed record WaitArgs([property: PluginParameter("x")] string X);

                        [Plugin]
                        public sealed class CancelPlugin
                        {
                            [PluginTool("cooperative", "Observes cancellation", SideEffect = ToolSideEffect.ReadOnly)]
                            public async Task<PluginToolResult> Cooperative(WaitArgs args, PluginToolContext context, CancellationToken ct)
                            {
                                await context.Host.CallToolAsync("started", JsonSerializer.SerializeToElement(new { }), ct);
                                await Task.Delay(Timeout.Infinite, ct);
                                return new PluginToolResult("never");
                            }

                            [PluginTool("stubborn", "Ignores cancellation", SideEffect = ToolSideEffect.ReadOnly)]
                            public async Task<PluginToolResult> Stubborn(WaitArgs args, PluginToolContext context, CancellationToken ct)
                            {
                                await context.Host.CallToolAsync("started", JsonSerializer.SerializeToElement(new { }), ct);
                                await Task.Delay(Timeout.Infinite, CancellationToken.None);
                                return new PluginToolResult("never");
                            }

                            [PluginTool("echo", "Answers", SideEffect = ToolSideEffect.ReadOnly)]
                            public Task<PluginToolResult> Echo(WaitArgs args, PluginToolContext context, CancellationToken ct) =>
                                Task.FromResult(new PluginToolResult(args.X));
                        }
                        """,
                },
                ct);
            Assert.True(compiled.Success, compiled.ErrorText);
            await supervisor.LoadAsync(
                new LoadPluginRequest { Manifest = compiled.Manifest!, Assembly = compiled.Assembly! },
                ct);

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ToolCallResponse> MarkStarted(ToolCallRequest call, WorkerCallContext context, CancellationToken token)
            {
                entered.TrySetResult();
                return Task.FromResult(new ToolCallResponse { Content = "started", Index = 1 });
            }

            static ExecutePluginToolRequest Request(string tool, string runId) => new()
            {
                ToolName = tool,
                ArgumentsJson = """{"x":"a"}""",
                Context = new WorkerCallContext { RunId = runId, SessionId = "session", WorkingDirectory = ".", Depth = 0 },
                TimeoutMilliseconds = 30_000,
            };

            using (var cooperative = new CancellationTokenSource())
            {
                var pending = supervisor.InvokeToolAsync(
                    "cancel.plugin",
                    "1.0.0",
                    Request("cooperative", "run-coop"),
                    MarkStarted,
                    cooperative.Token);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
                cooperative.Cancel();
                var canceled = await Assert.ThrowsAsync<WorkerRequestCanceledException>(() => pending);
                Assert.True(canceled.RemoteCompleted);
            }

            Assert.Equal(1, supervisor.LiveWorkers);
            var echo = await supervisor.InvokeToolAsync(
                "cancel.plugin",
                "1.0.0",
                Request("echo", "run-echo"),
                static (_, _, _) => Task.FromException<ToolCallResponse>(new InvalidOperationException("no host call expected")),
                ct);
            Assert.False(echo.IsError, echo.Content);
            Assert.Equal("a", echo.Content);

            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var stubborn = new CancellationTokenSource())
            {
                var pending = supervisor.InvokeToolAsync(
                    "cancel.plugin",
                    "1.0.0",
                    Request("stubborn", "run-stubborn"),
                    MarkStarted,
                    stubborn.Token);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
                stubborn.Cancel();
                var canceled = await Assert.ThrowsAsync<WorkerRequestCanceledException>(() => pending);
                Assert.False(canceled.RemoteCompleted);
            }

            Assert.Equal(0, supervisor.LiveWorkers);
        }
        finally
        {
            TempDirectories.Delete(data);
        }
    }

    [Fact]
    public void Locate_finds_the_worker_bundled_under_the_worker_directory()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FORGE_CLR_WORKER_PATH")))
        {
            Assert.Skip("FORGE_CLR_WORKER_PATH overrides worker discovery in this environment.");
        }

        var root = TempDirectories.Create("worker-locate");
        try
        {
            var bundled = Path.Combine(root, "worker", WorkerHostOptions.DefaultWorkerFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
            File.WriteAllText(bundled, "worker");

            Assert.Equal(bundled, WorkerHostOptions.Locate(root));
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    }

    [Fact]
    public void Locate_finds_the_run_isolated_worker_built_for_a_development_app()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FORGE_CLR_WORKER_PATH")))
        {
            Assert.Skip("FORGE_CLR_WORKER_PATH overrides worker discovery in this environment.");
        }

        var root = TempDirectories.Create("worker-locate-run");
        try
        {
            var worker = Path.Combine(
                root,
                "artifacts",
                "run",
                "Forge.ClrWorker",
                "bin",
                "Debug",
                "net11.0",
                WorkerHostOptions.DefaultWorkerFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(worker)!);
            File.WriteAllText(worker, "worker");
            var appDirectory = Path.Combine(root, "artifacts", "run", "Forge.App", "bin", "Debug", "net11.0");
            Directory.CreateDirectory(appDirectory);

            Assert.Equal(worker, WorkerHostOptions.Locate(appDirectory));
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    }

    [Fact]
    public void New_pipe_names_are_valid_and_unique()
    {
        var first = WorkerHostOptions.NewPipeName();
        var second = WorkerHostOptions.NewPipeName();
        Assert.NotEqual(first, second);
        Assert.Same(first, WorkerProtocol.ValidatePipeName(first));
    }
}
