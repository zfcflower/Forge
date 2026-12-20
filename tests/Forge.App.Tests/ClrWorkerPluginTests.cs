using System.Text.Json;
using Forge.ClrWorker;
using Forge.Worker.Contracts;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Compiles declarative plugins through the Roslyn symbol compiler and invokes their declared tools/commands in a plugin
/// worker session over the framed channel. No plugin code runs during compilation.
/// </summary>
public sealed class ClrWorkerPluginTests
{
    private const string Source =
        """
        using System.Collections.Generic;
        using System.Text.Json;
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
                    "echo_host",
                    JsonSerializer.SerializeToElement(new { value = args.Text }),
                    ct);
                return new PluginToolResult(answer.Content, answer.IsError);
            }

            [PluginCommand("greet", "Greets the caller")]
            public Task<PluginCommandResult> Greet(string arguments, PluginToolContext context, CancellationToken ct) =>
                Task.FromResult(new PluginCommandResult("hello " + arguments + " in " + context.SessionId));
        }
        """;

    [Fact]
    public async Task Compile_derives_the_manifest_and_schema_from_symbols_without_running_plugin_code()
    {
        await using var pair = await WorkerChannelTestPair.ConnectAsync(static (_, _, _) =>
            Task.FromException<WorkerPayload>(new InvalidOperationException("no tool call expected")));
        using var session = new PluginWorkerSession(pair.Worker);
        pair.Worker.SetRequestHandler(session.HandleRequestAsync);
        await pair.StartAsync();

        var response = await pair.Host.RequestAsync<CompilePluginRequest, CompilePluginResponse>(
            WorkerProtocol.OperationCompilePlugin,
            new CompilePluginRequest
            {
                PluginId = "echo.plugin",
                Version = "1.0.0",
                Source = Source,
                Permissions = [new WorkerPermissionSpec { Kind = 1, Scope = "project" }],
            },
            WorkerJsonContext.Default.CompilePluginRequest,
            WorkerJsonContext.Default.CompilePluginResponse,
            TestContext.Current.CancellationToken);

        Assert.True(response.Success, response.ErrorText);
        Assert.NotNull(response.Assembly);
        var manifest = Assert.IsType<PluginManifest>(response.Manifest);
        Assert.Equal("echo.plugin", manifest.PluginId);
        Assert.Equal("1.0.0", manifest.Version);
        Assert.Equal(64, manifest.AssemblySha256.Length);
        var tool = Assert.Single(manifest.Tools);
        Assert.Equal("echo", tool.Name);
        Assert.Equal(0, tool.SideEffect);
        using var schema = JsonDocument.Parse(tool.InputSchemaJson);
        var text = schema.RootElement.GetProperty("properties").GetProperty("text");
        Assert.Equal("string", text.GetProperty("type").GetString());
        Assert.Equal("Text to echo", text.GetProperty("description").GetString());
        Assert.Equal("text", Assert.Single(schema.RootElement.GetProperty("required").EnumerateArray()).GetString());
        Assert.False(schema.RootElement.GetProperty("additionalProperties").GetBoolean());
        var command = Assert.Single(manifest.Commands);
        Assert.Equal("greet", command.Name);
        Assert.Equal("Greet", command.MethodName);
        Assert.Equal("EchoPlugin", manifest.EntryTypeName);
    }

    [Fact]
    public async Task Unsupported_argument_shapes_are_compile_errors_not_runtime_schema_drift()
    {
        await using var pair = await WorkerChannelTestPair.ConnectAsync(static (_, _, _) =>
            Task.FromException<WorkerPayload>(new InvalidOperationException("no tool call expected")));
        using var session = new PluginWorkerSession(pair.Worker);
        pair.Worker.SetRequestHandler(session.HandleRequestAsync);
        await pair.StartAsync();

        var badSource = Source.Replace(
            "public sealed record EchoArgs([property: PluginParameter(\"Text to echo\")] string Text);",
            "public sealed record EchoArgs(Dictionary<string, string> Values);",
            StringComparison.Ordinal)
            .Replace("args.Text", "\"x\"", StringComparison.Ordinal);
        var response = await pair.Host.RequestAsync<CompilePluginRequest, CompilePluginResponse>(
            WorkerProtocol.OperationCompilePlugin,
            new CompilePluginRequest { PluginId = "echo.plugin", Version = "1.0.0", Source = badSource },
            WorkerJsonContext.Default.CompilePluginRequest,
            WorkerJsonContext.Default.CompilePluginResponse,
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Null(response.Assembly);
        Assert.Null(response.Manifest);
        Assert.True(response.ErrorText?.Contains("FORGE046", StringComparison.Ordinal) == true, response.ErrorText ?? "<no error>");
        Assert.Contains("Dictionary", response.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_loaded_plugin_invokes_declared_tools_and_commands_and_relays_host_tool_calls()
    {
        var calls = new List<ToolCallRequest>();
        await using var pair = await WorkerChannelTestPair.ConnectAsync((type, payload, _) =>
        {
            Assert.Equal(WorkerProtocol.OperationHostToolCall, type);
            var call = payload.DeserializeToolCall();
            calls.Add(call);
            return Task.FromResult(WorkerPayload.From(
                new ToolCallResponse { Content = "host:" + call.ArgumentsJson, Index = 1 },
                WorkerJsonContext.Default.ToolCallResponse));
        });
        using var session = new PluginWorkerSession(pair.Worker);
        pair.Worker.SetRequestHandler(session.HandleRequestAsync);
        await pair.StartAsync();

        var compiled = await CompileAsync(pair.Host);
        Assert.True(compiled.Success, compiled.ErrorText);
        var manifest = compiled.Manifest!;
        var loaded = await pair.Host.RequestAsync<LoadPluginRequest, LoadPluginResponse>(
            WorkerProtocol.OperationLoadPlugin,
            new LoadPluginRequest { Manifest = manifest, Assembly = compiled.Assembly! },
            WorkerJsonContext.Default.LoadPluginRequest,
            WorkerJsonContext.Default.LoadPluginResponse,
            TestContext.Current.CancellationToken);
        Assert.Equal("echo.plugin", loaded.PluginId);

        var tool = await pair.Host.RequestAsync<ExecutePluginToolRequest, ExecutePluginToolResponse>(
            WorkerProtocol.OperationInvokePluginTool,
            new ExecutePluginToolRequest
            {
                ToolName = "echo",
                ArgumentsJson = """{"text":"hi"}""",
                Context = Context("run-plugin"),
                TimeoutMilliseconds = 30_000,
            },
            WorkerJsonContext.Default.ExecutePluginToolRequest,
            WorkerJsonContext.Default.ExecutePluginToolResponse,
            TestContext.Current.CancellationToken);
        Assert.False(tool.IsError);
        Assert.StartsWith("host:", tool.Content, StringComparison.Ordinal);
        Assert.Contains("hi", tool.Content, StringComparison.Ordinal);
        var hostCall = Assert.Single(calls);
        Assert.Equal("run-plugin", hostCall.RunId);
        Assert.Equal("echo_host", hostCall.ToolName);

        var command = await pair.Host.RequestAsync<ExecutePluginCommandRequest, ExecutePluginCommandResponse>(
            WorkerProtocol.OperationInvokePluginCommand,
            new ExecutePluginCommandRequest
            {
                CommandName = "greet",
                Arguments = "Ada",
                Context = Context("run-plugin"),
                TimeoutMilliseconds = 30_000,
            },
            WorkerJsonContext.Default.ExecutePluginCommandRequest,
            WorkerJsonContext.Default.ExecutePluginCommandResponse,
            TestContext.Current.CancellationToken);
        Assert.False(command.IsError);
        Assert.Equal("hello Ada in session-1", command.Output);
    }

    [Fact]
    public async Task Loading_an_assembly_whose_hash_differs_from_the_manifest_is_refused()
    {
        await using var pair = await WorkerChannelTestPair.ConnectAsync(static (_, _, _) =>
            Task.FromException<WorkerPayload>(new InvalidOperationException("no tool call expected")));
        using var session = new PluginWorkerSession(pair.Worker);
        pair.Worker.SetRequestHandler(session.HandleRequestAsync);
        await pair.StartAsync();

        var compiled = await CompileAsync(pair.Host);
        Assert.True(compiled.Success, compiled.ErrorText);
        var tampered = compiled.Assembly!.ToArray();
        tampered[^1] ^= 0xFF;
        var error = await Assert.ThrowsAsync<WorkerRpcException>(() =>
            pair.Host.RequestAsync<LoadPluginRequest, LoadPluginResponse>(
                WorkerProtocol.OperationLoadPlugin,
                new LoadPluginRequest { Manifest = compiled.Manifest!, Assembly = tampered },
                WorkerJsonContext.Default.LoadPluginRequest,
                WorkerJsonContext.Default.LoadPluginResponse,
                TestContext.Current.CancellationToken));
        Assert.Equal("invalid_artifact", error.Code);
    }

    private static Task<CompilePluginResponse> CompileAsync(WorkerChannel host) =>
        host.RequestAsync<CompilePluginRequest, CompilePluginResponse>(
            WorkerProtocol.OperationCompilePlugin,
            new CompilePluginRequest { PluginId = "echo.plugin", Version = "1.0.0", Source = Source },
            WorkerJsonContext.Default.CompilePluginRequest,
            WorkerJsonContext.Default.CompilePluginResponse,
            TestContext.Current.CancellationToken);

    private static WorkerCallContext Context(string runId) => new()
    {
        RunId = runId,
        SessionId = "session-1",
        WorkingDirectory = "/work",
        Depth = 0,
    };
}
