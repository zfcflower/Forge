using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.RunCodeHost;
using Forge.WorkerHost;

namespace Forge.Bench;

/// <summary>
/// The per-call costs Code Mode added to two hot paths (reports/codemode-plan.md): every inner call of a script now goes
/// through the run ledger, the loop's listener and the run's file-version view; every tool batch of the loop builds the
/// inner-call collector and every request reads definitions through the script-only placement. The end-to-end scenarios
/// drive the real CLR worker through <see cref="RunCodeService"/>.
/// </summary>
internal static class CodeModeScenarios
{
    /// <summary>Inner calls one script makes per sample: enough that a per-call cost of a microsecond shows.</summary>
    private const int InnerCalls = 50;

    /// <summary>Direct calls one model request makes per sample.</summary>
    private const int BatchCalls = 20;

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return Batch(fixtures);
        yield return TreeSnapshot();
        yield return EndToEndColdFirst(fixtures);
        yield return EndToEndWarmHit(fixtures);
        yield return EndToEnd(fixtures, repeated: true);
        yield return EndToEnd(fixtures, repeated: false);
        yield return EndToEndInner50(fixtures);
        yield return EndToEndTypedInner50(fixtures);
    }

    /// <summary>
    /// Very first <c>run_code</c> on a freshly started real CLR script worker: captures the worker handshake, Roslyn
    /// compilation, execution and teardown.
    /// </summary>
    private static BenchScenario EndToEndColdFirst(Fixtures fixtures) => new(
        "codemode.e2e.cold-first",
        "codemode",
        Heavy: false,
        PrepareAsync: _ =>
        {
            var call = new ToolCall("bench-cold", "run_code", """{"code":"await Tools.CallExternalAsync(\"noop\", new { n = 0 })"}""");
            return Task.FromResult(new BenchCase
            {
                Warmup = 0,
                Iterations = 3,
                ProcessWideAllocation = true,
                Note = "fresh real CLR script worker + first run_code (handshake + Roslyn compile + execution + teardown)",
                Run = async token =>
                {
                    await using var host = ScriptBenchHost.Start(fixtures, "cold");
                    var started = Stopwatch.GetTimestamp();
                    var result = await host.RunCode.InvokeAsync(call, host.Context, token).ConfigureAwait(false);
                    var firstRunMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (result.IsError)
                    {
                        throw new InvalidOperationException("run_code failed: " + result.Content);
                    }

                    return new OpResult(Items: 1, Signature: result.Content.Length, Observation: $"firstRunMs={firstRunMs:0.0} chars={result.Content.Length}");
                },
            });
        });

    /// <summary>
    /// Cached script hitting the pre-warmed blank worker from the supervisor's pool (representative of normal LLM-paced
    /// turns where the background refill finishes between calls).
    /// </summary>
    private static BenchScenario EndToEndWarmHit(Fixtures fixtures) => new(
        "codemode.e2e.warm-hit",
        "codemode",
        Heavy: false,
        PrepareAsync: async ct =>
        {
            var host = ScriptBenchHost.Start(fixtures, "warmhit");
            var call = new ToolCall("bench-warm", "run_code", """{"code":"await Tools.CallExternalAsync(\"noop\", new { n = 0 })"}""");
            try
            {
                // Prime the prewarmed pool, then pause 500 ms to simulate the gap between LLM-paced turns.
                var prime = await host.RunCode.InvokeAsync(call, host.Context, ct).ConfigureAwait(false);
                if (prime.IsError)
                {
                    throw new InvalidOperationException("prime run_code failed: " + prime.Content);
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            catch
            {
                await host.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            return new BenchCase
            {
                Warmup = 0,
                Iterations = 2,
                ProcessWideAllocation = true,
                Cleanup = () => host.DisposeAsync(),
                Note = "real CLR script worker, cached script hitting the pre-warmed blank worker",
                Run = async token =>
                {
                    var result = await host.RunCode.InvokeAsync(call, host.Context, token).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        throw new InvalidOperationException("run_code failed: " + result.Content);
                    }

                    return new OpResult(Items: 1, Signature: result.Content.Length, Observation: $"chars={result.Content.Length}");
                },
            };
        });

    /// <summary>
    /// End-to-end <c>run_code</c> through a real CLR script worker. <paramref name="repeated"/> reuses one script body
    /// (the compilation path a repeated call takes); false runs a unique script body per iteration.
    /// </summary>
    private static BenchScenario EndToEnd(Fixtures fixtures, bool repeated) => new(
        repeated ? "codemode.e2e.cached" : "codemode.e2e.uncached",
        "codemode",
        Heavy: false,
        PrepareAsync: async ct =>
        {
            var host = ScriptBenchHost.Start(fixtures, repeated ? "repeated" : "unique");
            var sequence = 0;
            return new BenchCase
            {
                Warmup = 2,
                Iterations = 10,
                ProcessWideAllocation = true,
                Cleanup = () => host.DisposeAsync(),
                Note = repeated
                    ? "real CLR script worker, repeated script through RunCodeService"
                    : "real CLR script worker, unique script per call through RunCodeService",
                Run = async token =>
                {
                    var id = repeated ? 0 : Interlocked.Increment(ref sequence);
                    var args = $$"""{"code":"await Tools.CallExternalAsync(\"noop\", new { n = {{id}} })"}""";
                    var result = await host.RunCode.InvokeAsync(new ToolCall("bench", "run_code", args), host.Context, token).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        throw new InvalidOperationException("run_code failed: " + result.Content);
                    }

                    return new OpResult(Items: 1, Signature: 1, Observation: $"chars={result.Content.Length}");
                },
            };
        });

    /// <summary>Cached real script making 50 inner <c>Tools.CallExternalAsync("noop", new { n = i })</c> calls through the worker.</summary>
    private static BenchScenario EndToEndInner50(Fixtures fixtures) => new(
        "codemode.e2e.inner50",
        "codemode",
        Heavy: false,
        PrepareAsync: async ct =>
        {
            var host = ScriptBenchHost.Start(fixtures, "inner50");
            var call = new ToolCall(
                "bench-inner50",
                "run_code",
                """{"code":"var total = 0; for (var i = 0; i < 50; i++) { var r = await Tools.CallExternalAsync(\"noop\", new { n = i }); total += r.ValueOrThrow().Length; } return total;"}""");
            return new BenchCase
            {
                Warmup = 2,
                Iterations = 10,
                ProcessWideAllocation = true,
                Cleanup = () => host.DisposeAsync(),
                Note = "real CLR script worker, typed script with 50 inner tool calls end-to-end",
                Run = async token =>
                {
                    var result = await host.RunCode.InvokeAsync(call, host.Context, token).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        throw new InvalidOperationException("run_code failed: " + result.Content);
                    }

                    return new OpResult(Items: InnerCalls, Signature: result.Content.Length, Observation: $"chars={result.Content.Length}");
                },
            };
        });

    /// <summary>Cached real script making 50 strongly-typed <c>Tools.CallAsync(new ReadRequest(...))</c> calls through the worker.</summary>
    private static BenchScenario EndToEndTypedInner50(Fixtures fixtures) => new(
        "codemode.e2e.typed-inner50",
        "codemode",
        Heavy: false,
        PrepareAsync: async ct =>
        {
            var host = ScriptBenchHost.Start(fixtures, "typed50");
            var call = new ToolCall(
                "bench-typed50",
                "run_code",
                """{"code":"var total = 0; for (var i = 0; i < 50; i++) { var r = await Tools.CallAsync(new ReadRequest(\"a.cs\", offset: i + 1, limit: 50)); if (r.IsSuccess) total += r.Value!.Length; } return total;"}""");
            return new BenchCase
            {
                Warmup = 2,
                Iterations = 10,
                ProcessWideAllocation = true,
                Cleanup = () => host.DisposeAsync(),
                Note = "real CLR script worker, typed script with 50 typed Tools.CallAsync(in ReadRequest) calls end-to-end",
                Run = async token =>
                {
                    var result = await host.RunCode.InvokeAsync(call, host.Context, token).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        throw new InvalidOperationException("run_code failed: " + result.Content);
                    }

                    return new OpResult(Items: InnerCalls, Signature: result.Content.Length, Observation: $"chars={result.Content.Length}");
                },
            };
        });

    /// <summary>
    /// One root turn: a request with <see cref="BatchCalls"/> concurrent read-only calls, then the answer.
    /// </summary>
    private static BenchScenario Batch(Fixtures fixtures) => new(
        $"codemode.loop.batch.{BatchCalls}",
        "codemode",
        Heavy: false,
        PrepareAsync: _ =>
        {
            var provider = new BatchProvider();
            var host = new AgentHost(new AgentHostOptions
            {
                Providers = _ => provider,
                Tools = [new NoopTool()],
                Layers = new PromptLayers("bench system layer", null, null),
            });
            return Task.FromResult(new BenchCase
            {
                Run = async ct =>
                {
                    var root = host.CreateRoot("bench-batch", fixtures.Workspace.Root);
                    var events = 0;
                    await foreach (var _ in host.RunAsync(root, "go", ct).ConfigureAwait(false))
                    {
                        events++;
                    }

                    return new OpResult(Items: BatchCalls, Signature: events, Observation: $"events={events}");
                },
                Iterations = 60,
                ProcessWideAllocation = true,
                Note = $"one sample = one turn: {BatchCalls} read-only calls in one batch, then a text answer",
            });
        });

    /// <summary>
    /// One working-tree snapshot (git status plus a stat per changed file) on this repository's own checkout: the price the
    /// loop pays twice around every call that runs a command, to pin the files the command changed.
    /// </summary>
    private static BenchScenario TreeSnapshot() => new(
        "codemode.tree-snapshot",
        "codemode",
        Heavy: false,
        PrepareAsync: _ =>
        {
            var repository = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(repository, "Forge.slnx")))
            {
                repository = Path.GetDirectoryName(repository.TrimEnd(Path.DirectorySeparatorChar))
                    ?? throw new InvalidOperationException("Run from inside the Forge repository.");
            }

            var probe = new Forge.App.Git.GitWorkingTreeChanges(new Forge.Workspace.GitCli());
            return Task.FromResult(new BenchCase
            {
                Run = async ct =>
                {
                    var files = await probe.SnapshotAsync(repository, ct).ConfigureAwait(false);
                    return new OpResult(Items: 1, Signature: files?.Count ?? -1, Observation: $"changed files={files?.Count}");
                },
                Iterations = 30,
                ProcessWideAllocation = true,
                Note = "one sample = one snapshot of this repository's working tree",
            });
        });

    private sealed class ScriptBenchHost : IAsyncDisposable
    {
        private readonly ScriptWorkerSupervisor supervisor;
        private readonly RunCodeService service;

        private ScriptBenchHost(ScriptWorkerSupervisor supervisor, RunCodeService service, ITool runCode, ToolContext context)
        {
            this.supervisor = supervisor;
            this.service = service;
            RunCode = runCode;
            Context = context;
        }

        public ITool RunCode { get; }

        public ToolContext Context { get; }

        public static ScriptBenchHost Start(Fixtures fixtures, string label)
        {
            var workerPath = WorkerHostOptions.Locate()
                ?? throw new InvalidOperationException("No CLR worker. Build Forge.ClrWorker or set FORGE_CLR_WORKER_PATH.");
            var dataDir = Path.Combine(fixtures.Workspace.Root, ".bench-worker-" + label + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dataDir);
            var supervisor = new ScriptWorkerSupervisor(
                workerPath,
                dataDir,
                gcHeapHardLimitBytes: 512L * 1024 * 1024,
                maxConcurrent: 1,
                prewarmTarget: 1);
            var service = new RunCodeService(
                supervisor,
                static (_, _, _) => ValueTask.FromResult(ApprovalDecision.Allow));
            var tools = new Tools(new NoopTool("noop"), new NoopTool("read"));
            var runCode = service.CreateRunCodeTool(tools);
            var context = new ToolContext("bench-" + label, fixtures.Workspace.Root)
            {
                Tools = tools,
                FileVersions = new BenchFileVersionLedger(),
            };
            return new ScriptBenchHost(supervisor, service, runCode, context);
        }

        public async ValueTask DisposeAsync()
        {
            await service.DisposeAsync().ConfigureAwait(false);
            await supervisor.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class NoopTool(string name = "noop") : ITool
    {
        public ToolDefinition Definition { get; } = new(name, "does nothing", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    private sealed class Tools(params ITool[] tools) : IToolRegistry
    {
        IReadOnlyList<ITool> IToolRegistry.Tools => tools;

        public bool TryGet(string name, out ITool tool)
        {
            tool = Array.Find(tools, candidate => candidate.Definition.Name == name)!;
            return tool is not null;
        }
    }

    /// <summary>Odd requests ask for the batch, even ones answer; one turn is one pair.</summary>
    private sealed class BatchProvider : IChatProvider
    {
        private static readonly ChatMessage Calls = new(
            MessageRole.Assistant,
            [.. Enumerable.Range(0, BatchCalls).Select(index => (ContentBlock)new ToolCallBlock($"c{index}", "noop", "{}"))]);

        private static readonly ChatMessage Answer = new(MessageRole.Assistant, [new TextBlock("done")]);

        private int requests;

        public string Id => "bench";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var message = Interlocked.Increment(ref requests) % 2 == 1 ? Calls : Answer;
            yield return new MessageCompleted(message, TokenUsage.Empty, message == Calls ? StopReason.ToolUse : StopReason.EndTurn);
        }
    }
}
