using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The model-aware projection boundary (OpenCode's toLLMMessages): provider signatures replay only on the model that
/// produced them, and persisted compactions replay in the transcript where they happened.
/// </summary>
public sealed class SessionProjectionTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-session-projection-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Model_switch_strips_foreign_signatures_while_the_producing_model_keeps_them()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "projection", ct);
        const string oldKey = "provider-a\u001fmodel-a\u001f0\u001froot";
        await store.AppendAsync(row.Id, ChatMessage.User("first"), null, ct);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(
                MessageRole.Assistant,
                [
                    new ThinkingBlock("plan", "thought-signature"),
                    new ToolCallBlock("c1", "read", "{}") { Signature = "call-signature" },
                ]),
            new TokenUsage(100, 10),
            ct,
            oldKey);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "ok")]),
            null,
            ct);
        await store.AppendAsync(
            row.Id,
            ChatMessage.Assistant("first answer"),
            new TokenUsage(120, 8),
            ct,
            oldKey);

        var same = await SessionHistory.LoadAsync(
            store,
            row.Id,
            new ModelSettings("model-a", ProviderId: "provider-a"),
            ct);
        var keptAssistant = Assert.Single(same, static message => message.Message.Role == MessageRole.Assistant && message.Message.Content.Count > 1);
        Assert.Equal("thought-signature", Assert.IsType<ThinkingBlock>(keptAssistant.Message.Content[0]).Signature);
        Assert.Equal("call-signature", Assert.IsType<ToolCallBlock>(keptAssistant.Message.Content[1]).Signature);

        var provider = new ScriptedProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("model-b", ProviderId: "provider-b"),
                Compaction = new CompactionPolicy { Auto = false },
            },
        });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        await Drain(host.RunAsync(root, "next", ct));

        var sent = Assert.Single(provider.Requests);
        var projected = Assert.Single(
            sent.Messages,
            static message => message.Role == MessageRole.Assistant && message.Content.OfType<ToolCallBlock>().Any());
        var thinking = Assert.IsType<ThinkingBlock>(projected.Content[0]);
        Assert.Equal("plan", thinking.Text);
        Assert.Null(thinking.Signature);
        var call = Assert.IsType<ToolCallBlock>(projected.Content[1]);
        Assert.Equal("{}", call.ArgumentsJson);
        Assert.Null(call.Signature);
    }

    [Fact]
    public async Task Persisted_compactions_replay_between_turns_and_inside_the_turn_they_ran_in()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "replay compaction", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        await AddCompactionAsync(store, row.Id, "## Objective\n- between turns", new TokenUsage(10, 2));

        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        await AddCompactionAsync(store, row.Id, "## Objective\n- inside turn", new TokenUsage(20, 4));
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);

        var load = await TranscriptReplay.ReadPageAsync(
            store,
            null,
            row.Id,
            long.MaxValue,
            100,
            ct);
        var (transcript, _) = TranscriptReplay.ReplayPage(load);

        var standalone = Assert.Single(transcript.FlatRows().OfType<CompactionItemViewModel>());
        Assert.Equal(CompactionStrings.RowTitle(provider: false), standalone.Content.Title);
        Assert.Equal("## Objective\n- between turns", standalone.Content.Summary);
        Assert.Equal(CompactionStrings.RowUsage("10", "2"), standalone.Content.UsageText);

        var cards = transcript.Rounds.Select(static round => round.Card).OfType<TurnCardViewModel>().ToArray();
        Assert.Equal(2, cards.Length);
        var folded = Assert.Single(cards[1].Blocks.OfType<TurnCompactionViewModel>());
        Assert.Equal("## Objective\n- inside turn", folded.Content.Summary);
        Assert.Equal(CompactionStrings.RowUsage("20", "4"), folded.Content.UsageText);
        Assert.DoesNotContain(cards[0].Blocks, static block => block is TurnCompactionViewModel);
        var rows = transcript.FlatRows();
        Assert.True(rows.IndexOf(standalone) < rows.IndexOf(transcript.Rounds[2].Rows[0]));
    }

    [Fact]
    public async Task Replayed_compaction_stays_in_its_turn_when_the_metric_span_reaches_past_it()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        await using var metrics = new SqliteTurnMetricsStore(directory);
        var row = await store.CreateSessionAsync(directory, "replay span", ct);
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await store.AppendAsync(row.Id, ChatMessage.User("question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("interim answer"), null, ct);
        await AddCompactionAsync(store, row.Id, "## Objective\n- mid-turn", new TokenUsage(10, 2));
        var lastSeq = await store.AppendAsync(row.Id, ChatMessage.Assistant("final answer"), null, ct);
        await metrics.WriteAsync(
            new TurnMetric(row.Id, 1, at, at.AddSeconds(5), TurnMetricStatus.Completed, LastSeq: lastSeq),
            CancellationToken.None);

        var load = await TranscriptReplay.ReadPageAsync(store, metrics, row.Id, long.MaxValue, 100, ct);
        var (transcript, _) = TranscriptReplay.ReplayPage(load);

        var card = Assert.Single(transcript.Rounds.Select(static round => round.Card).OfType<TurnCardViewModel>());
        var folded = Assert.Single(card.Blocks.OfType<TurnCompactionViewModel>());
        Assert.Equal("## Objective\n- mid-turn", folded.Content.Summary);
        Assert.Empty(transcript.FlatRows().OfType<CompactionItemViewModel>());
    }

    [Fact]
    public async Task Replayed_page_usage_matches_the_drawn_rows_and_running_compactions_stay_visible()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "usage page", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("old question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("old answer"), new TokenUsage(1_000, 100), ct);
        await AddCompactionAsync(store, row.Id, "## Objective\n- old summary", new TokenUsage(10, 2));
        await store.AppendAsync(row.Id, ChatMessage.User("new question"), null, ct);
        await AddCompactionAsync(store, row.Id, "## Objective\n- new summary", new TokenUsage(20, 4));
        await store.AppendAsync(row.Id, ChatMessage.Assistant("new answer"), new TokenUsage(5, 6), ct);
        await store.AppendCompactionAsync(
            row.Id,
            new CompactionRecord(row.Id, 0, CompactionStatus.Running, CompactionReason.Manual, string.Empty),
            ct);

        var load = await TranscriptReplay.ReadPageAsync(store, null, row.Id, long.MaxValue, 2, ct);
        var (transcript, usage) = TranscriptReplay.ReplayPage(load);

        Assert.Equal(new TokenUsage(25, 10), usage);
        var card = Assert.Single(transcript.Rounds.Select(static round => round.Card).OfType<TurnCardViewModel>());
        var folded = Assert.Single(card.Blocks.OfType<TurnCompactionViewModel>());
        Assert.Equal("## Objective\n- new summary", folded.Content.Summary);
        var running = Assert.Single(transcript.FlatRows().OfType<CompactionItemViewModel>());
        Assert.Equal(CompactionStrings.RowTitle(provider: false), running.Content.Title);
        Assert.Equal(string.Empty, running.Content.Summary);
        Assert.False(running.Content.IsError);
    }

    [Fact]
    public void Native_window_projects_only_on_the_model_that_produced_it()
    {
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var record = new CompactionRecord(
            "session",
            1,
            CompactionStatus.Completed,
            CompactionReason.Manual,
            string.Empty,
            "provider-a",
            "model-a",
            At: at)
        {
            NativeJson = """[{"type":"compaction","encrypted_content":"enc"}]""",
        };
        var entry = new CompactionEntry(1, null, null, at, record);

        var (head, tail) = SessionProjection.Project(entry, new ModelSettings("model-a", ProviderId: "provider-a"));
        Assert.NotNull(head);
        var block = Assert.IsType<NativeCompactionBlock>(Assert.Single(head!.Content));
        Assert.Equal("openai-responses", block.Format);
        Assert.Null(tail);

        var (otherHead, otherTail) = SessionProjection.Project(entry, new ModelSettings("model-b", ProviderId: "provider-b"));
        Assert.Null(otherHead);
        Assert.Null(otherTail);
    }

    private static async Task AddCompactionAsync(
        ISessionStore store,
        string sessionId,
        string summary,
        TokenUsage usage)
    {
        var seq = await store.AppendCompactionAsync(
            sessionId,
            new CompactionRecord(sessionId, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
            CancellationToken.None);
        await store.UpdateCompactionAsync(
            new CompactionRecord(
                sessionId,
                seq,
                CompactionStatus.Completed,
                CompactionReason.Auto,
                summary,
                Usage: usage),
            CancellationToken.None);
    }

    private static async Task Drain(IAsyncEnumerable<AgentEvent> events)
    {
        await foreach (var _ in events)
        {
        }
    }

    private sealed class ScriptedProvider : IChatProvider
    {
        public string Id => "scripted";

        public List<ChatRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(request);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new TextDelta("answer");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("answer")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
