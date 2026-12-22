using System.Diagnostics;
using System.IO.Pipes;
using Forge.ClrWorker;
using Forge.Plugin.Sdk;
using Forge.Scripting;
using Forge.Worker.Contracts;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Drives the script-mode and compile-mode worker sessions over the real framed worker channel (two named-pipe streams):
/// compilation, execution, tool-call relay back to the host, compile diagnostics and the single-use refusal all cross
/// the wire.
/// </summary>
public sealed class ClrWorkerScriptTests
{
    [Fact]
    public async Task The_compile_worker_compiles_a_script_and_script_worker_returns_its_result()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var compilePair = await WorkerChannelTestPair.ConnectAsync(static (_, _, _) =>
            Task.FromException<WorkerPayload>(new InvalidOperationException("no tool call expected"))))
        {
            using var compileSession = new CompileWorkerSession();
            compilePair.Worker.SetRequestHandler(compileSession.HandleRequestAsync);
            await compilePair.StartAsync();

            var compiled = await compilePair.Host.RequestAsync<CompileScriptRequest, CompileScriptResponse>(
                WorkerProtocol.OperationCompileScript,
                new CompileScriptRequest { Code = "return 40 + 2;", Options = new WorkerExecutionOptions() },
                WorkerJsonContext.Default.CompileScriptRequest,
                WorkerJsonContext.Default.CompileScriptResponse,
                ct);
            Assert.True(compiled.Ok, compiled.Error);
            Assert.NotNull(compiled.Image);
            Assert.NotNull(compiled.Descriptor);

            var failed = await compilePair.Host.RequestAsync<CompileScriptRequest, CompileScriptResponse>(
                WorkerProtocol.OperationCompileScript,
                new CompileScriptRequest { Code = "return missingName;", Options = new WorkerExecutionOptions() },
                WorkerJsonContext.Default.CompileScriptRequest,
                WorkerJsonContext.Default.CompileScriptResponse,
                ct);
            Assert.False(failed.Ok);
            Assert.Contains("does not compile", failed.Error, StringComparison.Ordinal);
        }

        await using var pair = await WorkerChannelTestPair.ConnectAsync(static (_, _, _) =>
            Task.FromException<WorkerPayload>(new InvalidOperationException("no tool call expected")));
        using var session = new ScriptWorkerSession(pair.Worker);
        pair.Worker.SetRequestHandler(session.HandleRequestAsync);
        await pair.StartAsync();

        var response = await pair.Host.RequestAsync<ExecuteScriptRequest, ExecuteScriptResponse>(
            WorkerProtocol.OperationExecuteScript,
            await RequestAsync("return 40 + 2;", ct),
            WorkerJsonContext.Default.ExecuteScriptRequest,
            WorkerJsonContext.Default.ExecuteScriptResponse,
            ct);

        Assert.False(response.IsError);
        Assert.Equal("[--- result ---]\n42", response.Content);
        Assert.False(response.RequiresTermination);
    }

    [Fact]
    public async Task A_script_tool_call_reaches_the_host_bound_to_the_run_and_its_answer_returns()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = new List<ToolCallRequest>();
        await using var pair = await WorkerChannelTestPair.ConnectAsync((type, payload, _) =>
        {
            Assert.Equal(WorkerProtocol.OperationHostToolCall, type);
            var call = payload.DeserializeToolCall();
            calls.Add(call);
            return Task.FromResult(WorkerPayload.From(
                new ToolCallResponse { Content = "echo:" + call.ArgumentsJson, Index = calls.Count },
                WorkerJsonContext.Default.ToolCallResponse));
        });
        using var session = new ScriptWorkerSession(pair.Worker);
        pair.Worker.SetRequestHandler(session.HandleRequestAsync);
        await pair.StartAsync();

        var response = await pair.Host.RequestAsync<ExecuteScriptRequest, ExecuteScriptResponse>(
            WorkerProtocol.OperationExecuteScript,
            await RequestAsync(
                """var answer = await Tools.CallExternalAsync("echo", new { text = "hi" }); return answer.Value;""",
                ct,
                tools: [new WorkerToolDeclaration { Name = "echo", Description = "echo", InputSchemaJson = "{}", SideEffect = 0 }]),
            WorkerJsonContext.Default.ExecuteScriptRequest,
            WorkerJsonContext.Default.ExecuteScriptResponse,
            ct);

        Assert.False(response.IsError);
        Assert.Contains("echo:", response.Content, StringComparison.Ordinal);
        var call = Assert.Single(calls);
        Assert.Equal("run-1", call.RunId);
        Assert.Equal("echo", call.ToolName);
        Assert.Equal("""{"text":"hi"}""", call.ArgumentsJson);
    }

    [Fact]
    public async Task A_script_worker_serves_one_run_and_refuses_a_second()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var pair = await WorkerChannelTestPair.ConnectAsync(static (_, _, _) =>
            Task.FromException<WorkerPayload>(new InvalidOperationException("no tool call expected")));
        using var session = new ScriptWorkerSession(pair.Worker);
        pair.Worker.SetRequestHandler(session.HandleRequestAsync);
        await pair.StartAsync();

        var request = await RequestAsync("return 1;", ct);
        var first = await pair.Host.RequestAsync<ExecuteScriptRequest, ExecuteScriptResponse>(
            WorkerProtocol.OperationExecuteScript,
            request,
            WorkerJsonContext.Default.ExecuteScriptRequest,
            WorkerJsonContext.Default.ExecuteScriptResponse,
            ct);
        Assert.False(first.IsError);

        var second = await Assert.ThrowsAsync<WorkerRpcException>(() =>
            pair.Host.RequestAsync<ExecuteScriptRequest, ExecuteScriptResponse>(
                WorkerProtocol.OperationExecuteScript,
                request,
                WorkerJsonContext.Default.ExecuteScriptRequest,
                WorkerJsonContext.Default.ExecuteScriptResponse,
                ct));
        Assert.Equal("already_ran", second.Code);
    }

    [Fact]
    public async Task The_worker_process_handshakes_serves_one_script_and_exits_when_the_host_closes_the_pipe()
    {
        var ct = TestContext.Current.CancellationToken;
        var request = await RequestAsync("return 6 * 7;", ct);
        var name = "forge-worker-proc-" + Guid.NewGuid().ToString("N")[..16];
        var data = TempDirectories.Create("clrworker-process");
        var executable = Path.Combine(
            AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "Forge.ClrWorker.exe" : "Forge.ClrWorker");
        Assert.True(File.Exists(executable), $"worker executable missing: {executable}");

        await using var server = new NamedPipeServerStream(
            name,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = $"--mode script --pipe {name} --data \"{data}\"",
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            },
        };
        Assert.True(process.Start());
        var stderr = process.StandardError.ReadToEndAsync(ct);
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await server.WaitForConnectionAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            await using var host = new WorkerChannel(server, ownsStream: true, new WorkerChannelOptions { Name = name });
            host.SetRequestHandler((type, payload, _) =>
            {
                if (string.Equals(type, WorkerProtocol.OperationHello, StringComparison.Ordinal))
                {
                    var hello = payload.Deserialize(WorkerJsonContext.Default.WorkerHelloRequest);
                    Assert.Equal(WorkerProtocol.Version, hello.ProtocolVersion);
                    Assert.Equal(WorkerProtocol.ContractHash, hello.ContractHash);
                    Assert.Equal(WorkerProtocol.ModeScript, hello.Mode);
                    handshake.TrySetResult();
                    return Task.FromResult(WorkerPayload.From(
                        new WorkerHelloResponse { Accepted = true },
                        WorkerJsonContext.Default.WorkerHelloResponse));
                }

                throw new WorkerRpcException("unsupported_operation", type);
            });
            await host.StartAsync(ct);
            await handshake.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            var response = await host.RequestAsync<ExecuteScriptRequest, ExecuteScriptResponse>(
                WorkerProtocol.OperationExecuteScript,
                request,
                WorkerJsonContext.Default.ExecuteScriptRequest,
                WorkerJsonContext.Default.ExecuteScriptResponse,
                ct);
            Assert.False(response.IsError);
            Assert.Equal("[--- result ---]\n42", response.Content);
        }
        finally
        {
            await server.DisposeAsync();
            try
            {
                await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            }
            catch (TimeoutException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(ct);
            }

            TempDirectories.Delete(data);
        }

        var errorText = await stderr;
        var outputText = await stdout;
        Assert.True(process.ExitCode == 0, $"worker exit code {process.ExitCode}\nstderr: {errorText}\nstdout: {outputText}");
    }

    [Fact]
    public void The_contract_hash_is_derived_from_the_declared_schema()
    {
        Assert.NotEmpty(WorkerProtocol.ContractHash);
        Assert.Equal(64, WorkerProtocol.ContractHash.Length);
    }

    private static async Task<ExecuteScriptRequest> RequestAsync(
        string code,
        CancellationToken ct,
        IReadOnlyList<WorkerToolDeclaration>? tools = null)
    {
        var compiled = await new ScriptCodeCompiler().CompileAsync(code, new CodeExecutionOptions(), ct);
        Assert.True(compiled.Ok, compiled.Error);
        Assert.NotNull(compiled.Image);
        Assert.NotNull(compiled.Descriptor);
        return new ExecuteScriptRequest
        {
            Image = compiled.Image,
            Descriptor = ScriptProtocol.ToDto(compiled.Descriptor),
            Context = new WorkerCallContext
            {
                RunId = "run-1",
                SessionId = "session-1",
                WorkingDirectory = "/work",
                Depth = 0,
            },
            TimeoutMilliseconds = 30_000,
            Tools = tools ?? [],
            Options = new WorkerExecutionOptions(),
        };
    }
}
