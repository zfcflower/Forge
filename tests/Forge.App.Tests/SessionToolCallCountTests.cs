using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The resources window's Calls column counts what the transcript stores: the <c>tool_call</c> blocks of a session's
/// assistant messages, by name. A script's inner calls are not messages of their own, so they count as the
/// <c>run_code</c> that made them - and the count is the session's, because the transcript does not record an agent.
/// </summary>
public sealed class SessionToolCallCountTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-tool-calls-");

    public void Dispose() => TempDirectories.Delete(directory);

    [Fact]
    public async Task Tool_calls_are_counted_by_name_over_the_stored_transcript()
    {
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "counts", TestContext.Current.CancellationToken);
        await store.AppendAsync(session.Id, Calls(("c1", "read"), ("c2", "read"), ("c3", "shell")), null, TestContext.Current.CancellationToken);
        await store.AppendAsync(session.Id, Said("two reads and a command"), null, TestContext.Current.CancellationToken);
        await store.AppendAsync(session.Id, Calls(("c4", "read"), ("c5", "edit")), null, TestContext.Current.CancellationToken);
        // A different session's calls are not this one's.
        // One root per workspace: the other session gets a workspace of its own.
        Directory.CreateDirectory(Path.Combine(directory, "other"));
        var other = await store.CreateSessionAsync(Path.Combine(directory, "other"), "other", TestContext.Current.CancellationToken);
        await store.AppendAsync(other.Id, Calls(("d1", "shell"), ("d2", "shell")), null, TestContext.Current.CancellationToken);

        var counts = await store.ToolCallsAsync(session.Id, TestContext.Current.CancellationToken);

        // Most used first, ties by name: the column's own order, so a reader sees what carried the turn at the top.
        Assert.Equal(
            [new ToolCallCount("read", 3), new ToolCallCount("edit", 1), new ToolCallCount("shell", 1)],
            counts);
        Assert.Empty(await store.ToolCallsAsync("no-such-session", TestContext.Current.CancellationToken));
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

    private sealed class FakeTool(string name) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, string.Empty, "{}");

        public ToolSideEffect SideEffect => default;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static ChatMessage Calls(params (string Id, string Name)[] calls) =>
        new(MessageRole.Assistant, [.. calls.Select(static call => new ToolCallBlock(call.Id, call.Name, "{}"))]);

    private static ChatMessage Said(string text) => new(MessageRole.Assistant, [new TextBlock(text)]);
}
