using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Crash recovery of a stored session: orphaned tool results and unanswered tool calls are repaired into a valid model
/// context, the repair survives new turns and reloads, and a restored instance carries the same sanitized history/state.
/// </summary>
public sealed class SessionHistoryRecoveryTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-history-recovery-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Resume_repairs_crash_leftovers_and_keeps_reloads_consistent_after_a_new_turn()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "crash leftovers", ct);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(MessageRole.Tool, [new ToolResultBlock("gone", "orphan result")]),
            null,
            ct);
        await store.AppendAsync(row.Id, ChatMessage.User("question"), null, ct);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("call-1", "read", "{}")]),
            null,
            ct);
        var provider = new ScriptedProvider();
        using var host = CreateHost(store, provider);

        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        Assert.Equal([MessageRole.User, MessageRole.Assistant, MessageRole.Tool], root.History.Select(static message => message.Role));
        Assert.Equal("question", MessageText(root.History[0]));
        var synthetic = Assert.IsType<ToolResultBlock>(Assert.Single(root.History[2].Content));
        Assert.Equal("call-1", synthetic.CallId);
        Assert.True(synthetic.IsError);
        Assert.Equal(
            HarnessMarkers.Reminder("This tool call was interrupted before its result was recorded."),
            Assert.IsType<TextBlock>(Assert.Single(synthetic.Blocks)).Text);
        var stored = await ReadAllAsync(store, row.Id, ct);
        Assert.Equal([1L, 2L, 3L, 4L], stored.Select(static message => message.Seq));
        Assert.Equal(MessageRole.Tool, stored[^1].Message.Role);

        await Drain(host.RunAsync(root, "next", ct));

        var request = Assert.Single(provider.Requests);
        Assert.Equal(
            [MessageRole.User, MessageRole.Assistant, MessageRole.Tool, MessageRole.User],
            request.Messages.Select(static message => message.Role));
        Assert.DoesNotContain(
            request.Messages.SelectMany(static message => message.Content).OfType<TextBlock>(),
            static block => block.Text.Contains("orphan result", StringComparison.Ordinal));
        var sentResult = Assert.Single(request.Messages.SelectMany(static message => message.Content).OfType<ToolResultBlock>());
        Assert.Equal("call-1", sentResult.CallId);
        Assert.Equal("next", MessageText(request.Messages[^1]));

        using var reloadedHost = CreateHost(store, new ScriptedProvider());
        var reloaded = await reloadedHost.ResumeRootAsync(row.Id, directory, ct);
        Assert.Equal(root.History.Select(static message => message.Role), reloaded.History.Select(static message => message.Role));
        Assert.Equal(root.History.Select(MessageText), reloaded.History.Select(MessageText));
        Assert.Equal(6, (await ReadAllAsync(store, row.Id, ct)).Count);
    }

    [Fact]
    public async Task Read_only_loads_strip_a_trailing_tool_call_without_writing_then_resume_persists_one_synthetic_result()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "read-only trailing", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("question"), null, ct);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("call-1", "read", "{}")]),
            null,
            ct);
        var model = new ModelSettings("model");

        var entries = await SessionHistory.LoadEntriesAsync(store, row.Id, model, ct);
        var loadedEntry = Assert.Single(entries);
        Assert.Equal(1, loadedEntry.Seq);
        Assert.Equal(MessageRole.User, loadedEntry.Message!.Role);
        Assert.Equal("question", MessageText(loadedEntry.Message));
        var loadedHistory = await SessionHistory.LoadAsync(store, row.Id, model, ct);
        var loadedMessage = Assert.Single(loadedHistory);
        Assert.Equal(1, loadedMessage.Seq);
        Assert.Equal(MessageRole.User, loadedMessage.Message.Role);
        Assert.Equal("question", MessageText(loadedMessage.Message));

        var storedAfterReads = await ReadAllAsync(store, row.Id, ct);
        Assert.Equal([1L, 2L], storedAfterReads.Select(static message => message.Seq));
        Assert.Equal([MessageRole.User, MessageRole.Assistant], storedAfterReads.Select(static message => message.Message.Role));
        Assert.Equal("question", MessageText(storedAfterReads[0].Message));
        Assert.Empty(storedAfterReads[0].Message.Content.OfType<ToolCallBlock>());
        Assert.Empty(storedAfterReads[1].Message.Content.OfType<TextBlock>());
        var storedCall = Assert.IsType<ToolCallBlock>(Assert.Single(storedAfterReads[1].Message.Content));
        Assert.Equal("call-1", storedCall.Id);
        Assert.Equal("read", storedCall.Name);

        using var host = CreateHost(store, new ScriptedProvider());
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        Assert.Equal([MessageRole.User, MessageRole.Assistant, MessageRole.Tool], root.History.Select(static message => message.Role));
        Assert.Equal("question", MessageText(root.History[0]));
        Assert.Equal("call-1", Assert.IsType<ToolCallBlock>(Assert.Single(root.History[1].Content)).Id);
        var synthetic = Assert.IsType<ToolResultBlock>(Assert.Single(root.History[2].Content));
        Assert.Equal("call-1", synthetic.CallId);
        Assert.True(synthetic.IsError);
        Assert.Equal(
            HarnessMarkers.Reminder("This tool call was interrupted before its result was recorded."),
            Assert.IsType<TextBlock>(Assert.Single(synthetic.Blocks)).Text);

        var storedAfterResume = await ReadAllAsync(store, row.Id, ct);
        Assert.Equal([1L, 2L, 3L], storedAfterResume.Select(static message => message.Seq));
        Assert.Equal([MessageRole.User, MessageRole.Assistant, MessageRole.Tool], storedAfterResume.Select(static message => message.Message.Role));
        Assert.Equal("question", MessageText(storedAfterResume[0].Message));
        var resumedCall = Assert.IsType<ToolCallBlock>(Assert.Single(storedAfterResume[1].Message.Content));
        Assert.Equal("call-1", resumedCall.Id);
        var resumedResult = Assert.IsType<ToolResultBlock>(Assert.Single(storedAfterResume[2].Message.Content));
        Assert.Equal("call-1", resumedResult.CallId);
        Assert.True(resumedResult.IsError);
        Assert.Equal(
            HarnessMarkers.Reminder("This tool call was interrupted before its result was recorded."),
            Assert.IsType<TextBlock>(Assert.Single(resumedResult.Blocks)).Text);
    }

    [Fact]
    public async Task Resume_strips_an_unmatched_middle_tool_call_without_appending_an_unordered_repair()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "middle orphan", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("question"), null, ct);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(
                MessageRole.Assistant,
                [new TextBlock("partial answer"), new ToolCallBlock("call-x", "read", "{}")]),
            null,
            ct);
        await store.AppendAsync(row.Id, ChatMessage.User("next"), null, ct);
        var provider = new ScriptedProvider();
        using var host = CreateHost(store, provider);

        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        Assert.Equal([MessageRole.User, MessageRole.Assistant, MessageRole.User], root.History.Select(static message => message.Role));
        Assert.Equal("partial answer", MessageText(root.History[1]));
        Assert.DoesNotContain(
            root.History.SelectMany(static message => message.Content),
            static block => block is ToolCallBlock);
        Assert.Equal(3, (await ReadAllAsync(store, row.Id, ct)).Count);

        await Drain(host.RunAsync(root, "later", ct));

        var request = Assert.Single(provider.Requests);
        Assert.Equal(
            [MessageRole.User, MessageRole.Assistant, MessageRole.User, MessageRole.User],
            request.Messages.Select(static message => message.Role));
        Assert.DoesNotContain(
            request.Messages.SelectMany(static message => message.Content),
            static block => block is ToolCallBlock);

        using var reloadedHost = CreateHost(store, new ScriptedProvider());
        var reloaded = await reloadedHost.ResumeRootAsync(row.Id, directory, ct);
        Assert.Equal(root.History.Select(static message => message.Role), reloaded.History.Select(static message => message.Role));
        Assert.Equal(root.History.Select(MessageText), reloaded.History.Select(MessageText));
    }

    [Fact]
    public async Task Restored_sub_agent_history_is_repaired_and_persisted()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await store.CreateAsync(
            new SessionCreate(directory, "child")
            {
                ParentSessionId = root.Id,
                AgentKind = "Worker",
            },
            ct);
        await store.AppendAsync(child.Id, ChatMessage.User("task"), null, ct);
        await store.AppendAsync(
            child.Id,
            new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("call-1", "read", "{}")]),
            null,
            ct);
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await ((ISubAgentStateStore)store).SaveSubAgentStateAsync(
            new SubAgentState(child.Id, "Worker-1", "Worker", new ModelSettings("m"), now)
            {
                Reusable = true,
            },
            ct);
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
            new PromptLayers("sys", null, null),
            new PromptComposer(),
            store,
            new AgentOptions { MaxSubAgentDepth = 2, SubAgentReuseClock = new FixedClock(now) })
        {
            RootSessionId = root.Id,
        };

        await scheduler.RestoreAsync(root.Id, ct);

        Assert.True(scheduler.TryGetInstance("Worker-1", out var restored));
        Assert.Equal([MessageRole.User, MessageRole.Assistant, MessageRole.Tool], restored.History.Select(static message => message.Role));
        var synthetic = Assert.IsType<ToolResultBlock>(Assert.Single(restored.History[2].Content));
        Assert.Equal("call-1", synthetic.CallId);
        Assert.Equal(3, (await ReadAllAsync(store, child.Id, ct)).Count);
    }

    private static AgentHost CreateHost(ISessionStore store, ScriptedProvider provider) =>
        new(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("model"),
                Compaction = new CompactionPolicy { Auto = false, Background = false },
            },
        });

    private static async Task<List<StoredMessage>> ReadAllAsync(ISessionStore store, string sessionId, CancellationToken ct)
    {
        var messages = new List<StoredMessage>();
        await foreach (var message in store.ReadAsync(sessionId, 1, null, ct))
        {
            messages.Add(message);
        }

        return messages;
    }

    private static string MessageText(ChatMessage message) =>
        string.Concat(message.Content.OfType<TextBlock>().Select(static block => block.Text));

    private static async Task Drain(IAsyncEnumerable<AgentEvent> events)
    {
        await foreach (var _ in events)
        {
        }
    }

    private sealed class ScriptedProvider : IChatProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> requests = [];

        public string Id => "scripted-recovery";

        public IReadOnlyList<ChatRequest> Requests
        {
            get
            {
                lock (gate)
                {
                    return [.. requests];
                }
            }
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            lock (gate)
            {
                requests.Add(request);
            }

            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new TextDelta("reply");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("reply")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
