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

    private sealed class NoopTool : ITool
    {
        public ToolDefinition Definition { get; } = new("noop", "does nothing", "{}");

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
