using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Manual compaction admission and execution: a request admitted during a running turn runs at the next model-step boundary
/// before the following model call, duplicates coalesce, and the request id is idempotent/conflict-checked against durable
/// records across sessions.
/// </summary>
public sealed class ManualCompactionTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-manual-compaction-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Request_admitted_during_a_turn_runs_at_the_next_step_boundary_and_coalesces()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "boundary", ct);
        var tool = new BlockingTool();
        var provider = new BoundaryProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [tool],
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("model"),
                Compaction = new CompactionPolicy { Auto = true, Background = false, KeepTokens = 15_000 },
            },
        });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        var sink = new RecordingSink();

        var turn = Task.Run(async () =>
        {
            await foreach (var _ in host.RunAsync(root, "go", ct).ConfigureAwait(false))
            {
            }
        }, CancellationToken.None);
        await tool.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Admitted while the model step is in flight; the result returns before the boundary runs it.
        var admitted = await host.RequestCompactionAsync(root, sink, "msg_boundary", "steer", ct);
        Assert.Equal("msg_boundary", admitted.Id);
        Assert.False(admitted.Existing);

        // Another id for the same session coalesces onto the pending item; the first id still answers as existing.
        var coalesced = await host.RequestCompactionAsync(root, sink, "msg_other", "steer", ct);
        Assert.Equal("msg_boundary", coalesced.Id);
        Assert.True(coalesced.Existing);
        var same = await host.RequestCompactionAsync(root, sink, "msg_boundary", "steer", ct);
        Assert.Equal("msg_boundary", same.Id);
        Assert.True(same.Existing);
        // A repeat while the request is still pending waits on the live completion, never a fabricated finished task.
        Assert.Same(admitted.Completion, same.Completion);
        Assert.False(same.Completion.IsCompleted);

        tool.Release();
        await turn.WaitAsync(TimeSpan.FromSeconds(20), ct);
        var outcome = await admitted.Completion.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(CompactionStatus.Completed, outcome.Status);
        Assert.NotNull(outcome.Result);

        Assert.Equal(["main", "compaction", "main"], provider.Kinds);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Completed, record.Status);
        Assert.Equal(CompactionReason.Manual, record.Reason);
        Assert.Equal("msg_boundary", record.InputId);
        Assert.Equal("## Objective\n- boundary summary", record.Summary);
        Assert.Contains(sink.Events.OfType<AgentCompactionStarted>(), started => started.InputId == "msg_boundary");
        Assert.Contains(sink.Events.OfType<AgentCompactionEnded>(), ended => ended.InputId == "msg_boundary");

        // A fresh request reusing the settled id answers from the durable row and never runs compaction again.
        var repeat = await host.RequestCompactionAsync(root, sink, "msg_boundary", "steer", ct);
        Assert.True(repeat.Existing);
        Assert.Equal(record.Seq, repeat.Seq);
        Assert.Equal(1, provider.Kinds.Count(static kind => kind == "compaction"));
        Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
    }

    [Fact]
    public async Task Admission_during_a_blocked_tool_call_checkpoints_the_tool_result_before_the_boundary_and_reloads()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "blocked tool", ct);
        var tool = new BlockingTool();
        var provider = new BoundaryProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [tool],
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("model"),
                Compaction = new CompactionPolicy { Auto = true, Background = false, KeepTokens = 15_000 },
            },
        });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        var sink = new RecordingSink();
        var turn = Task.Run(async () =>
        {
            await foreach (var _ in host.RunAsync(root, "go", ct).ConfigureAwait(false))
            {
            }
        }, CancellationToken.None);
        await tool.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var admitted = await host.RequestCompactionAsync(root, sink, "msg_after_tool", "steer", ct);
        tool.Release();
        await turn.WaitAsync(TimeSpan.FromSeconds(20), ct);
        var outcome = await admitted.Completion.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(CompactionStatus.Completed, outcome.Status);

        var stored = new List<StoredMessage>();
        await foreach (var message in store.ReadAsync(row.Id, 1, null, ct))
        {
            stored.Add(message);
        }

        var toolSeq = Assert.Single(stored, static message => message.Message.Role == MessageRole.Tool).Seq;
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.True(record.Seq > toolSeq, $"checkpoint seq {record.Seq} must follow the summarized tool result {toolSeq}");
        var summary = Assert.Single(provider.Requests, IsCompactionRequest);
        var toolResult = Assert.Single(summary.Messages.SkipLast(1).SelectMany(static message => message.Content).OfType<ToolResultBlock>());
        Assert.Equal("call-1", toolResult.CallId);
        Assert.Equal("tool done", string.Concat(toolResult.Blocks.OfType<TextBlock>().Select(static block => block.Text)));

        Assert.Equal(2, root.History.Count);
        Assert.Contains("<conversation-checkpoint>", MessageText(root.History[0]), StringComparison.Ordinal);
        Assert.DoesNotContain("tool done", MessageText(root.History[0]), StringComparison.Ordinal);
        Assert.Equal("done", MessageText(root.History[1]));
        Assert.DoesNotContain(root.History, static message => message.Role == MessageRole.Tool);

        using var reloadedHost = CreateHost(store, new ScriptedProvider());
        var reloaded = await reloadedHost.ResumeRootAsync(row.Id, directory, ct);
        Assert.Equal(2, reloaded.History.Count);
        Assert.Equal(MessageText(root.History[0]), MessageText(reloaded.History[0]));
        Assert.Equal("done", MessageText(reloaded.History[1]));
    }

    [Fact]
    public async Task Idle_manual_compaction_keeps_a_message_appended_while_the_summary_is_generated()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "concurrent append", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("old question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("old answer"), null, ct);
        var provider = new BlockingCompactionProvider();
        using var host = CreateHost(store, provider);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        var sink = new RecordingSink();

        var compacting = host.CompactAsync(root, sink, ct);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await host.AppendSessionMessageAsync(row.Id, ChatMessage.User("late report"), ct);
        }
        finally
        {
            provider.Release.TrySetResult();
        }

        var result = await compacting.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.NotNull(result);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Completed, record.Status);
        var messages = new List<StoredMessage>();
        await foreach (var message in store.ReadAsync(row.Id, 1, null, ct))
        {
            messages.Add(message);
        }

        var late = Assert.Single(messages, static message => MessageText(message.Message) == "late report");
        Assert.True(late.Seq > record.Seq, $"late message seq {late.Seq} must stay after checkpoint {record.Seq}");
        Assert.Equal(2, root.History.Count);
        Assert.Contains("## Objective\n- late summary", MessageText(root.History[0]), StringComparison.Ordinal);
        Assert.DoesNotContain("late report", MessageText(root.History[0]), StringComparison.Ordinal);
        Assert.Equal("late report", MessageText(root.History[1]));
        Assert.Equal("## Objective\n- late summary", Assert.Single(sink.Events.OfType<AgentCompactionEnded>()).Text);

        using var reloadedHost = CreateHost(store, new ScriptedProvider());
        var reloaded = await reloadedHost.ResumeRootAsync(row.Id, directory, ct);
        Assert.Equal(2, reloaded.History.Count);
        Assert.Equal(MessageText(root.History[0]), MessageText(reloaded.History[0]));
        Assert.Equal("late report", MessageText(reloaded.History[1]));
    }

    [Fact]
    public async Task Cancelling_a_pending_manual_compaction_during_a_turn_never_runs_it_and_settles_it_interrupted()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "cancel boundary", ct);
        var tool = new BlockingTool();
        var provider = new BoundaryProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [tool],
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("model"),
                Compaction = new CompactionPolicy { Auto = true, Background = false, KeepTokens = 15_000 },
            },
        });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        var sink = new RecordingSink();
        var turn = Task.Run(async () =>
        {
            await foreach (var _ in host.RunAsync(root, "go", ct).ConfigureAwait(false))
            {
            }
        }, CancellationToken.None);
        await tool.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        using var cancellation = new CancellationTokenSource();
        var admitted = await host.RequestCompactionAsync(root, sink, "msg_cancel_pending", "steer", cancellation.Token);
        Assert.False(admitted.Existing);
        cancellation.Cancel();

        tool.Release();
        await turn.WaitAsync(TimeSpan.FromSeconds(20), ct);

        var outcome = await admitted.Completion.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(CompactionStatus.Failed, outcome.Status);
        Assert.Equal("compaction.interrupted", outcome.ErrorType);
        Assert.Equal(["main", "main"], provider.Kinds);
        Assert.DoesNotContain(sink.Events.OfType<AgentCompactionStarted>(), started => started.InputId == "msg_cancel_pending");
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Failed, record.Status);
        Assert.Equal("compaction.interrupted", record.ErrorType);
        Assert.Equal("Compaction was interrupted", record.Error);
    }

    [Fact]
    public async Task Cancelling_CompactAsync_before_the_row_commits_interrupts_the_compaction()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "cancel running", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("answer"), null, ct);
        var provider = new BlockingCompactionProvider();
        using var host = CreateHost(store, provider);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        using var cancellation = new CancellationTokenSource();
        var sink = new SignalSink();
        var compacting = host.CompactAsync(root, sink, cancellation.Token);
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        try
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compacting);
        }
        finally
        {
            provider.Release.TrySetResult();
        }

        await sink.Failed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Failed, record.Status);
        Assert.Equal("compaction.interrupted", record.ErrorType);
        Assert.Equal("Compaction was interrupted", record.Error);
        Assert.Equal(2, root.History.Count);
    }

    [Fact]
    public async Task Request_id_is_idempotent_within_a_session_and_conflicts_across_sessions()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var first = await store.CreateSessionAsync(directory, "first", ct);
        var second = await store.CreateSessionAsync(directory, "second", ct);
        foreach (var session in new[] { first, second })
        {
            await store.AppendAsync(session.Id, ChatMessage.User("question " + session.Title), null, ct);
            await store.AppendAsync(session.Id, ChatMessage.Assistant("answer " + session.Title), null, ct);
        }

        using var firstHost = CreateHost(store, new ScriptedProvider());
        using var secondHost = CreateHost(store, new ScriptedProvider());
        var firstRoot = await firstHost.ResumeRootAsync(first.Id, directory, ct);
        var secondRoot = await secondHost.ResumeRootAsync(second.Id, directory, ct);
        var sink = new RecordingSink();

        var admitted = await firstHost.RequestCompactionAsync(firstRoot, sink, "msg_shared", "steer", ct);
        var conflict = await Assert.ThrowsAsync<CompactionConflictException>(
            () => secondHost.RequestCompactionAsync(secondRoot, sink, "msg_shared", "steer", ct));
        Assert.Equal("msg_shared", conflict.InputId);

        var outcome = await admitted.Completion.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(CompactionStatus.Completed, outcome.Status);
        Assert.NotNull(outcome.Result);
        var repeat = await firstHost.RequestCompactionAsync(firstRoot, sink, "msg_shared", "steer", ct);
        Assert.True(repeat.Existing);
        Assert.Equal("msg_shared", repeat.Id);
        Assert.Empty(await store.GetCompactionsAsync(second.Id, ct));
    }

    [Fact]
    public async Task Request_id_conflicting_with_a_message_row_is_refused()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "rows", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("hello"), null, ct);
        using var host = CreateHost(store, new ScriptedProvider());
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        var sink = new RecordingSink();

        var conflict = await Assert.ThrowsAsync<CompactionConflictException>(
            () => host.RequestCompactionAsync(root, sink, SessionMessageIds.ForMessage(1), "steer", ct));
        Assert.Equal(SessionMessageIds.ForMessage(1), conflict.InputId);
        Assert.Empty(await store.GetCompactionsAsync(row.Id, ct));
    }

    private static AgentHost CreateHost(ISessionStore store, IChatProvider provider) =>
        new(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("model"),
                Compaction = new CompactionPolicy { Auto = true, Background = false, KeepTokens = 15_000 },
            },
        });

    private sealed class BlockingTool : ITool
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ToolDefinition Definition { get; } = new("probe_wait", "waits for the test", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => release.TrySetResult();

        public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Entered.TrySetResult();
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return new ToolResult("tool done");
        }
    }

    private sealed class RecordingSink : IAgentEventSink
    {
        private readonly Lock gate = new();
        private readonly List<AgentEvent> events = [];

        public IReadOnlyList<AgentEvent> Events
        {
            get
            {
                lock (gate)
                {
                    return [.. events];
                }
            }
        }

        public void Emit(AgentEvent value)
        {
            lock (gate)
            {
                events.Add(value);
            }
        }
    }

    private sealed class SignalSink : IAgentEventSink
    {
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Emit(AgentEvent value)
        {
            if (value is AgentCompactionFailed)
            {
                Failed.TrySetResult();
            }
        }
    }

    private sealed class BlockingCompactionProvider : IChatProvider
    {
        public string Id => "blocking-compaction";

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (IsCompactionRequest(request))
            {
                Entered.TrySetResult();
                // Deliberately ignore ct until the test releases the provider: cancellation before the durable commit must
                // still fail the compaction instead of committing a summary the caller no longer waits for.
                await Release.Task.ConfigureAwait(false);
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("## Objective\n- late summary")]),
                    TokenUsage.Empty,
                    StopReason.EndTurn);
                yield break;
            }

            await Task.Yield();
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("answer")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class BoundaryProvider : IChatProvider
    {
        private readonly Lock gate = new();
        private readonly List<string> kinds = [];
        private readonly List<ChatRequest> requests = [];
        private int mainCalls;

        public string Id => "boundary";

        public IReadOnlyList<string> Kinds
        {
            get
            {
                lock (gate)
                {
                    return [.. kinds];
                }
            }
        }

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

            var compaction = IsCompactionRequest(request);
            string kind;
            ChatMessage message;
            lock (gate)
            {
                if (compaction)
                {
                    kind = "compaction";
                    message = new ChatMessage(MessageRole.Assistant, [new TextBlock("## Objective\n- boundary summary")]);
                }
                else if (Interlocked.Increment(ref mainCalls) == 1)
                {
                    kind = "main";
                    message = new ChatMessage(
                        MessageRole.Assistant,
                        [new ToolCallBlock("call-1", "probe_wait", "{}")]);
                }
                else
                {
                    kind = "main";
                    message = new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]);
                }

                kinds.Add(kind);
            }

            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            if (message.Content.OfType<TextBlock>().FirstOrDefault() is { } text)
            {
                yield return new TextDelta(text.Text);
            }

            yield return new MessageCompleted(message, TokenUsage.Empty, StopReason.EndTurn);
        }
    }

    private sealed class ScriptedProvider : IChatProvider
    {
        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            var text = IsCompactionRequest(request) ? "## Objective\n- summary" : "answer";
            yield return new TextDelta(text);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(text)]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private static string MessageText(ChatMessage message) =>
        string.Concat(message.Content.OfType<TextBlock>().Select(static block => block.Text));

    private static bool IsCompactionRequest(ChatRequest request)
    {
        foreach (var message in request.Messages)
        {
            if (message.Role != MessageRole.User)
            {
                continue;
            }

            var text = new StringBuilder();
            foreach (var block in message.Content)
            {
                if (block is TextBlock value)
                {
                    text.Append(value.Text);
                }
            }

            if (text.ToString().Contains("Summarize only what the user and the assistant said", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
