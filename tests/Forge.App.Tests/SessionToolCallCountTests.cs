using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The resources window's Calls column counts executed tool calls by name: the tally the agent loop records at execution
/// time for top-level calls and for the calls a script made inside <c>run_code</c>, plus the live events of the same calls.
/// A denied or refused call never executed and is not counted. A script's inner calls are their own tool's rows, not the
/// <c>run_code</c> row's.
/// </summary>
public sealed class SessionToolCallCountTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-tool-calls-");

    public void Dispose() => TempDirectories.Delete(directory);

    [Fact]
    public async Task Tool_calls_are_counted_from_the_recorded_tally_not_from_the_transcript()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "counts", ct);
        // Calls stored in the transcript are not the tally: execution-time records are what the window reads.
        await store.AppendAsync(session.Id, Calls(("c1", "read"), ("c2", "read")), null, ct);
        Assert.Empty(await store.ToolCallsAsync(session.Id, ct));

        await store.RecordToolCallsAsync(session.Id, "read", 2, ct);
        await store.RecordToolCallsAsync(session.Id, "read", 1, ct);
        await store.RecordToolCallsAsync(session.Id, "edit", 1, ct);
        await store.RecordToolCallsAsync(session.Id, "shell", 1, ct);

        // A different session's calls are not this one's.
        // One root per workspace: the other session gets a workspace of its own.
        Directory.CreateDirectory(Path.Combine(directory, "other"));
        var other = await store.CreateSessionAsync(Path.Combine(directory, "other"), "other", ct);
        await store.RecordToolCallsAsync(other.Id, "shell", 2, ct);

        // Most used first, ties by name: the column's own order, so a reader sees what carried the turn at the top.
        Assert.Equal(
            [new ToolCallCount("read", 3), new ToolCallCount("edit", 1), new ToolCallCount("shell", 1)],
            await store.ToolCallsAsync(session.Id, ct));
        Assert.Empty(await store.ToolCallsAsync("no-such-session", ct));

        // The tally dies with its session, like every other per-session row.
        Assert.Equal(1, await store.SoftDeleteAsync([session.Id], ct));
        await store.PurgeAsync(session.Id, ct);
        Assert.Empty(await store.ToolCallsAsync(session.Id, ct));
    }

    [Fact]
    public async Task The_loop_records_top_level_and_script_inner_calls_under_the_owning_session()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "loop counts", ct);
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new ScriptedProvider(),
            Tools = [new ScriptProbeTool()],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
        });
        var root = host.CreateRoot(session.Id, directory);

        await foreach (var _ in host.RunAsync(root, "run it", ct))
        {
        }

        // The script itself is one call; its Ok and Failed inner calls are the tools', and the Denied one never ran.
        Assert.Equal(
            [new ToolCallCount("file_symbols", 2), new ToolCallCount("batch_tool", 1)],
            await store.ToolCallsAsync(session.Id, ct));
    }

    [Fact]
    public void The_window_carries_each_tools_count_and_sums_it_per_group()
    {
        var descriptors = new[]
        {
            new ToolDescriptor("read", ToolOrigin.BuiltIn, ToolGroups.Files),
            new ToolDescriptor("shell", ToolOrigin.BuiltIn, ToolGroups.Files),
        };
        var offered = new ITool[] { new FakeTool("read"), new FakeTool("shell") };
        var calls = new Dictionary<string, int>(StringComparer.Ordinal) { ["read"] = 3, ["shell"] = 1 };

        var (groups, _) = ResourceUsageBuilder.Tools(descriptors, offered, calls: calls);

        var files = Assert.Single(groups);
        Assert.Equal(4, files.Calls);
        Assert.Equal(
            [new ToolUsageEntry("read", files.Entries[0].Size, Calls: 3), new ToolUsageEntry("shell", files.Entries[1].Size, Calls: 1)],
            files.Entries);
        Assert.Equal("3", new ResourceToolViewModel("read", files.Entries[0].Size, Calls: 3).CallsText);
    }

    /// <summary>A script-like tool that reports three inner calls through the loop's own hook: one Ok, one Failed, one Denied.</summary>
    private sealed class ScriptProbeTool : ITool
    {
        public ToolDefinition Definition { get; } = new("batch_tool", "runs inner tools", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            context.InnerCalls?.Invoke(new InnerToolCall("file_symbols", "{}", InnerCallOutcome.Ok, "out"));
            context.InnerCalls?.Invoke(new InnerToolCall("file_symbols", "{}", InnerCallOutcome.Failed, "err"));
            context.InnerCalls?.Invoke(new InnerToolCall("find_references", "{}", InnerCallOutcome.Denied, "denied"));
            return ValueTask.FromResult(new ToolResult("ok"));
        }
    }

    /// <summary>First answer calls <c>batch_tool</c>; second answer ends the turn with text.</summary>
    private sealed class ScriptedProvider : IChatProvider
    {
        private int requests;

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var index = Interlocked.Increment(ref requests);
            yield return index == 1
                ? new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("call-1", "batch_tool", "{}")]),
                    TokenUsage.Empty,
                    StopReason.ToolUse)
                : new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                    TokenUsage.Empty,
                    StopReason.EndTurn);
        }
    }

    private sealed class FakeTool(string name) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, string.Empty, "{}");

        public ToolSideEffect SideEffect => default;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static ChatMessage Calls(params (string Id, string Name)[] calls) =>
        new(MessageRole.Assistant, [.. calls.Select(static call => new ToolCallBlock(call.Id, call.Name, "{}"))]);
}
