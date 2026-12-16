using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.HostClient;
using Forge.Ipc;
using Forge.Ipc.Protocol;
using Sdk = Forge.Plugin.Sdk;

namespace Forge.Bench;

/// <summary>
/// The per-call costs full Code Mode added to two hot paths (reports/codemode-plan.md): every inner call of a script now
/// goes through the run ledger, the loop's listener and the run's file-version view; every tool batch of the loop builds
/// the inner-call collector and every request reads definitions through the script-only placement. Both rows use only
/// public surfaces that existed before the change, so the same file measures the commit before it (a worktree of HEAD)
/// and the working tree: run this command on each and compare the medians and allocations.
/// </summary>
internal static class CodeModeScenarios
{
    /// <summary>Inner calls one script makes per sample: enough that a per-call cost of a microsecond shows.</summary>
    private const int InnerCalls = 50;

    /// <summary>Direct calls one model request makes per sample.</summary>
    private const int BatchCalls = 20;

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return Inner(fixtures);
        yield return Batch(fixtures);
        yield return TreeSnapshot();
        yield return EndToEndColdFirst(fixtures);
        yield return EndToEndWarmHit(fixtures);
        yield return EndToEnd(fixtures, cached: true);
        yield return EndToEnd(fixtures, cached: false);
        yield return EndToEndInner50(fixtures);
        yield return EndToEndTypedInner50(fixtures);
    }

    /// <summary>
    /// Very first <c>run_code</c> on a freshly started real <c>Forge.ExtensionHost</c> + real <c>Forge.ScriptExecutor</c>:
    /// captures cold Roslyn JIT + reference loading + first executor spawn/load/run/teardown.
    /// </summary>
    private static BenchScenario EndToEndColdFirst(Fixtures fixtures) => new(
        "codemode.e2e.cold-first",
        "codemode",
        Heavy: false,
        PrepareAsync: _ =>
        {
            var call = new ToolCall("bench-cold", "run_code", """{"code":"await Tools.CallAsync(\"noop\", new { n = 0 })"}""");
            return Task.FromResult(new BenchCase
            {
                Warmup = 0,
                Iterations = 3,
                ProcessWideAllocation = true,
                Note = "fresh real ExtensionHost start + first run_code + teardown (cold Roslyn + cold executor); observation shows firstRunMs alone",
                Run = async token =>
                {
                    var (client, runCode, context) = await StartRealHostAsync(fixtures, "cold", token).ConfigureAwait(false);
                    try
                    {
                        var started = Stopwatch.GetTimestamp();
                        var result = await runCode.InvokeAsync(call, context, token).ConfigureAwait(false);
                        var firstRunMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        if (result.IsError)
                        {
                            throw new InvalidOperationException("run_code failed: " + result.Content);
                        }

                        return new OpResult(Items: 1, Signature: result.Content.Length, Observation: $"firstRunMs={firstRunMs:0.0} chars={result.Content.Length}");
                    }
                    finally
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                    }
                },
            });
        });

    /// <summary>
    /// Cached <c>run_code</c> hitting a pre-warmed blank executor from the Take-only pool (representative of normal
    /// LLM-paced turns where the background refill finishes between calls).
    /// </summary>
    private static BenchScenario EndToEndWarmHit(Fixtures fixtures) => new(
        "codemode.e2e.warm-hit",
        "codemode",
        Heavy: false,
        PrepareAsync: async ct =>
        {
            var (client, runCode, context) = await StartRealHostAsync(fixtures, "warmhit", ct).ConfigureAwait(false);
            var call = new ToolCall("bench-warm", "run_code", """{"code":"await Tools.CallAsync(\"noop\", new { n = 0 })"}""");
            try
            {
                // Prime the compilation cache, then pause 500 ms to simulate an LLM turn gap so the background pool refills.
                var prime = await runCode.InvokeAsync(call, context, ct).ConfigureAwait(false);
                if (prime.IsError)
                {
                    throw new InvalidOperationException("prime run_code failed: " + prime.Content);
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            return new BenchCase
            {
                Warmup = 0,
                Iterations = 2,
                ProcessWideAllocation = true,
                Cleanup = () => client.DisposeAsync(),
                Note = "real ExtensionHost + ScriptExecutor, cached script hitting pre-warmed blank executors (LLM-paced turn)",
                Run = async token =>
                {
                    var result = await runCode.InvokeAsync(call, context, token).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        throw new InvalidOperationException("run_code failed: " + result.Content);
                    }

                    return new OpResult(Items: 1, Signature: result.Content.Length, Observation: $"chars={result.Content.Length}");
                },
            };
        });

    /// <summary>
    /// End-to-end <c>run_code</c> through a real <c>Forge.ExtensionHost</c> + real <c>Forge.ScriptExecutor</c>.
    /// <paramref name="cached"/> = true isolates executor spawn/take + load + run + teardown; false adds uncached Roslyn
    /// compilation with a trailing statement expression (<c>await Tools.CallAsync(...)</c>) on every iteration.
    /// </summary>
    private static BenchScenario EndToEnd(Fixtures fixtures, bool cached) => new(
        cached ? "codemode.e2e.cached" : "codemode.e2e.uncached",
        "codemode",
        Heavy: false,
        PrepareAsync: async ct =>
        {
            var (client, runCode, context) = await StartRealHostAsync(fixtures, cached ? "cached" : "uncached", ct).ConfigureAwait(false);
            var sequence = 0;
            return new BenchCase
            {
                Warmup = 2,
                Iterations = 15,
                ProcessWideAllocation = true,
                Cleanup = () => client.DisposeAsync(),
                Note = cached
                    ? "real ExtensionHost + ScriptExecutor, cached script (executor acquire + load + run + teardown)"
                    : "real ExtensionHost + ScriptExecutor, unique script per call (Roslyn compile + trailing rewrite + executor lifecycle)",
                Run = async token =>
                {
                    var id = cached ? 0 : Interlocked.Increment(ref sequence);
                    var args = $$"""{"code":"await Tools.CallAsync(\"noop\", new { n = {{id}} })"}""";
                    var result = await runCode.InvokeAsync(new ToolCall("bench", "run_code", args), context, token).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        throw new InvalidOperationException("run_code failed: " + result.Content);
                    }

                    return new OpResult(Items: 1, Signature: 1, Observation: $"chars={result.Content.Length}");
                },
            };
        });

    /// <summary>
    /// Cached real script making 50 inner <c>Tools.CallAsync("noop", new { n = i })</c> calls across the full
    /// <c>ScriptExecutor &lt;-&gt; ExtensionHost &lt;-&gt; HostClient</c> pipe chain.
    /// </summary>
    private static BenchScenario EndToEndInner50(Fixtures fixtures) => new(
        "codemode.e2e.inner50",
        "codemode",
        Heavy: false,
        PrepareAsync: async ct =>
        {
            var (client, runCode, context) = await StartRealHostAsync(fixtures, "inner50", ct).ConfigureAwait(false);
            var call = new ToolCall(
                "bench-inner50",
                "run_code",
                """{"code":"var total = 0; for (var i = 0; i < 50; i++) { var r = await Tools.CallAsync(\"noop\", new { n = i }); total += r.ValueOrThrow().Length; } return total;"}""");
            return new BenchCase
            {
                Warmup = 2,
                Iterations = 10,
                ProcessWideAllocation = true,
                Cleanup = () => client.DisposeAsync(),
                Note = "real ExtensionHost + ScriptExecutor, cached script with 50 Tools.CallAsync(name, obj) calls end-to-end",
                Run = async token =>
                {
                    var result = await runCode.InvokeAsync(call, context, token).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        throw new InvalidOperationException("run_code failed: " + result.Content);
                    }

                    return new OpResult(Items: InnerCalls, Signature: result.Content.Length, Observation: $"chars={result.Content.Length}");
                },
            };
        });

    /// <summary>
    /// Cached real script making 50 strongly-typed <c>Tools.CallAsync(new ReadRequest(...))</c> calls across the full
    /// <c>ScriptExecutor &lt;-&gt; ExtensionHost &lt;-&gt; HostClient</c> pipe chain.
    /// </summary>
    private static BenchScenario EndToEndTypedInner50(Fixtures fixtures) => new(
        "codemode.e2e.typed-inner50",
        "codemode",
        Heavy: false,
        PrepareAsync: async ct =>
        {
            var (client, runCode, context) = await StartRealHostAsync(fixtures, "typed50", ct).ConfigureAwait(false);
            var call = new ToolCall(
                "bench-typed50",
                "run_code",
                """{"code":"var total = 0; for (var i = 0; i < 50; i++) { var r = await Tools.CallAsync(new ReadRequest(\"a.cs\", offset: i + 1, limit: 50)); if (r.IsSuccess) total += r.Value!.Length; } return total;"}""");
            return new BenchCase
            {
                Warmup = 2,
                Iterations = 10,
                ProcessWideAllocation = true,
                Cleanup = () => client.DisposeAsync(),
                Note = "real ExtensionHost + ScriptExecutor, cached script with 50 typed Tools.CallAsync(in ReadRequest) calls end-to-end",
                Run = async token =>
                {
                    var result = await runCode.InvokeAsync(call, context, token).ConfigureAwait(false);
                    if (result.IsError)
                    {
                        throw new InvalidOperationException("run_code failed: " + result.Content);
                    }

                    return new OpResult(Items: InnerCalls, Signature: result.Content.Length, Observation: $"chars={result.Content.Length}");
                },
            };
        });

    private static async Task<(ExtensionHostClient Client, ITool RunCode, ToolContext Context)> StartRealHostAsync(
        Fixtures fixtures,
        string label,
        CancellationToken ct)
    {
        var repository = FindRepositoryRoot();
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release";
        var tfm = new DirectoryInfo(AppContext.BaseDirectory).Name;
        var hostDll = Path.Combine(repository, "src", "Forge.ExtensionHost", "bin", config, tfm, "Forge.ExtensionHost.dll");
        if (!File.Exists(hostDll))
        {
            throw new FileNotFoundException($"ExtensionHost not built at '{hostDll}'. Build Forge.ExtensionHost in {config} first.", hostDll);
        }

        var dataDir = Path.Combine(fixtures.Workspace.Root, ".bench-host-" + label + "-" + Guid.NewGuid().ToString("N")[..8]);
        var pluginsDir = Path.Combine(dataDir, "plugins");
        Directory.CreateDirectory(pluginsDir);

        var connection = new HostConnection
        {
            PipeName = "forge-bench-host-" + Guid.NewGuid().ToString("N")[..12],
            HostExecutablePath = hostDll,
            RuntimePath = "dotnet",
        };
        var client = new ExtensionHostClient(
            connection,
            toolResolver: null,
            (_, _) => ValueTask.FromResult(ApprovalDecision.Allow),
            new ExtensionHostClientOptions
            {
                DataDirectory = dataDir,
                PluginsDirectory = pluginsDir,
            });
        await client.StartAsync(ct).ConfigureAwait(false);
        var tools = new Tools(new NoopTool("noop"), new NoopTool("read"));
        var runCode = client.CreateRunCodeTool(tools);
        var context = new ToolContext("bench-" + label, fixtures.Workspace.Root)
        {
            Tools = tools,
            FileVersions = new BenchFileVersionLedger(),
        };
        return (client, runCode, context);
    }

    private static string FindRepositoryRoot()
    {
        var repository = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(repository, "Forge.slnx")))
        {
            repository = Path.GetDirectoryName(repository.TrimEnd(Path.DirectorySeparatorChar))
                ?? throw new InvalidOperationException("Run from inside the Forge repository.");
        }

        return repository;
    }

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

    /// <summary>One <c>run_code</c> run whose script makes <see cref="InnerCalls"/> sequential inner calls over a real pipe.</summary>
    private static BenchScenario Inner(Fixtures fixtures) => new(
        $"codemode.inner.{InnerCalls}",
        "codemode",
        Heavy: false,
        PrepareAsync: async _ =>
        {
            var pipe = "forge-bench-" + Guid.NewGuid().ToString("N")[..16];
            var server = new NamedPipeServerTransport(pipe);
            var peer = new IpcPeer(server, new IpcPeerOptions { DefaultTimeout = Timeout.InfiniteTimeSpan });
            peer.RequestReceived += async (message, ct) =>
            {
                var request = message.Read<Sdk.CodeExecutionRequest>();
                var arguments = Encoding.UTF8.GetBytes("""{"path":"a.txt"}""");
                for (var call = 0; call < InnerCalls; call++)
                {
                    await peer.RequestAsync<HostToolCallForward, Sdk.ToolResult>(
                        Sdk.ExtensionProtocol.HostToolCall,
                        new HostToolCallForward(request.Context.RunId, "$run_code", "noop", arguments),
                        ct);
                }

                await peer.RespondAsync(message.Id, new Sdk.CodeExecutionResult("done"), ct);
            };
            var accepted = peer.StartAsync(CancellationToken.None);
            var client = new ExtensionHostClient(
                new HostConnection { PipeName = pipe },
                toolResolver: null,
                (_, _) => ValueTask.FromResult(ApprovalDecision.Allow));
            await client.StartAsync(CancellationToken.None);
            await accepted;

            var tools = new Tools(new NoopTool());
            var runCode = client.CreateRunCodeTool(tools);
            var context = new ToolContext("bench", fixtures.Workspace.Root)
            {
                Tools = tools,
                FileVersions = new BenchFileVersionLedger(),
            };
            var call = new ToolCall("bench", "run_code", """{"code":"return 1;"}""");
            return new BenchCase
            {
                Run = async ct =>
                {
                    var result = await runCode.InvokeAsync(call, context, ct).ConfigureAwait(false);
                    return new OpResult(Items: InnerCalls, Signature: result.IsError ? 0 : 1, Observation: $"chars={result.Content.Length}");
                },
                Iterations = 60,
                ProcessWideAllocation = true,
                Note = $"one sample = one run_code run with {InnerCalls} inner calls through a real named pipe",
            };
        });

    /// <summary>One root turn: a request with <see cref="BatchCalls"/> concurrent read-only calls, then the answer.</summary>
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
