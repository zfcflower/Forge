using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Non-standard message kinds (synthetic/skill/shell/location-switched) keep their metadata through storage, project into
/// compaction's recent text, skip background shell rows in history, and count automation synthetics as task inputs.
/// </summary>
public sealed class MessageKindsTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-message-kinds-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public void Message_kinds_survive_json_round_trip()
    {
        ChatMessage[] messages =
        [
            ChatMessage.Synthetic("synthetic text", "Short label", "automation"),
            ChatMessage.Skill("review", "skill body", "/review review"),
            ChatMessage.Shell("echo hi", "hello\n", background: true),
            ChatMessage.LocationSwitched("/repo"),
        ];
        MessageKind[] expected = [MessageKind.Synthetic, MessageKind.Skill, MessageKind.Shell, MessageKind.LocationSwitched];

        for (var index = 0; index < messages.Length; index++)
        {
            var restored = MessageJson.Deserialize(MessageJson.Serialize(messages[index]));
            Assert.Equal(expected[index], restored.Kind);
            Assert.Equal(messages[index].Description, restored.Description);
            Assert.Equal(messages[index].Source, restored.Source);
            Assert.Equal(messages[index].SkillName, restored.SkillName);
            Assert.Equal(messages[index].ShellCommand, restored.ShellCommand);
            Assert.Equal(messages[index].Background, restored.Background);
            Assert.Equal(messages[index].Directory, restored.Directory);
            Assert.Equal(messages[index].Role, restored.Role);
        }
    }

    [Fact]
    public void Recent_text_matches_each_kind_and_skips_background_shell()
    {
        Assert.Equal("[Synthetic context]: synthetic text", SessionRecentText.MessageToText(ChatMessage.Synthetic("synthetic text")));
        Assert.Equal(
            "[Skill activated: review]\nskill body",
            SessionRecentText.MessageToText(ChatMessage.Skill("review", "skill body")));
        Assert.Equal(
            "[Shell]: echo hi\nhello\n",
            SessionRecentText.MessageToText(ChatMessage.Shell("echo hi", "hello\n")));
        Assert.Equal(
            string.Empty,
            SessionRecentText.MessageToText(ChatMessage.Shell("sleep 1", "ignored", background: true)));
        Assert.Equal(
            "[User]: The working directory has been changed to /repo.",
            SessionRecentText.MessageToText(ChatMessage.LocationSwitched("/repo")));
    }

    [Fact]
    public void History_skips_background_shell_messages_only()
    {
        var entries = new List<CompactionEntry>
        {
            new(1, ChatMessage.User("question"), null, DateTimeOffset.UnixEpoch),
            new(2, ChatMessage.Shell("sleep 10", "ignored", background: true), null, DateTimeOffset.UnixEpoch),
            new(3, ChatMessage.Shell("echo hi", "hi\n"), null, DateTimeOffset.UnixEpoch),
            new(4, ChatMessage.Synthetic("notice", source: "background"), null, DateTimeOffset.UnixEpoch),
        };

        var history = SessionProjection.ToHistory(entries, new ModelSettings("model"));

        Assert.Equal([1L, 3L, 4L], history.Select(static message => message.Seq));
        Assert.Equal(MessageKind.Shell, history[1].Message.Kind);
        Assert.Equal(MessageKind.Synthetic, history[2].Message.Kind);
    }

    [Fact]
    public async Task Automation_synthetic_message_is_the_task_input_boundary_and_is_kept_as_recent_context()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "automation task", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("real user request"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("answer"), null, ct);
        var automationSeq = await store.AppendAsync(
            row.Id,
            ChatMessage.Synthetic("Review the build", "automation", "automation"),
            null,
            ct);
        var provider = new ScriptedProvider();
        using var host = new AgentHost(new AgentHostOptions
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
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        Assert.NotNull(await host.CompactAsync(root, null, ct));

        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(automationSeq, record.KeepSeq);
        var checkpoint = Assert.Single(root.History);
        Assert.Contains(
            "<recent-context>\n[Synthetic context]: Review the build\n</recent-context>",
            string.Join("\n", checkpoint.Content.OfType<TextBlock>().Select(static block => block.Text)),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Paged_turn_counts_ignore_local_command_messages()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "paging", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Shell("echo hi", "hi\n"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.LocationSwitched("/repo"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q3"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a3"), null, ct);

        var newest = await store.ReadTailAsync(row.Id, long.MaxValue, 4, ct);

        Assert.Equal([4L, 5L, 6L, 7L, 8L], newest.Messages.Select(static message => message.Seq));
        Assert.Equal(1, newest.TurnsBefore);
        Assert.True(newest.HasMore);

        var older = await store.ReadTailAsync(row.Id, newest.Messages[0].Seq, 4, newest.TurnsBefore, ct);

        Assert.Equal([1L, 2L, 3L], older.Messages.Select(static message => message.Seq));
        Assert.Equal(0, older.TurnsBefore);
        Assert.False(older.HasMore);

        // The interface defaults must give the same rounds as SQLite when a store leaves paging to them.
        ISessionStore defaultPaging = new NoPagingStore(store);
        var defaultNewest = await defaultPaging.ReadTailAsync(row.Id, long.MaxValue, 4, ct);
        Assert.Equal(newest.Messages.Select(static message => message.Seq), defaultNewest.Messages.Select(static message => message.Seq));
        Assert.Equal(newest.TurnsBefore, defaultNewest.TurnsBefore);
        Assert.True(defaultNewest.HasMore);

        var defaultOlder = await defaultPaging.ReadTailAsync(
            row.Id,
            defaultNewest.Messages[0].Seq,
            4,
            defaultNewest.TurnsBefore,
            ct);
        Assert.Equal(older.Messages.Select(static message => message.Seq), defaultOlder.Messages.Select(static message => message.Seq));
        Assert.Equal(older.TurnsBefore, defaultOlder.TurnsBefore);
        Assert.False(defaultOlder.HasMore);
    }

    private sealed class NoPagingStore(ISessionStore inner) : ISessionStore
    {
        public Task<SessionInfo> CreateSessionAsync(string workspacePath, string title, CancellationToken token) =>
            inner.CreateSessionAsync(workspacePath, title, token);

        public Task<SessionInfo?> GetSessionAsync(string sessionId, CancellationToken token) =>
            inner.GetSessionAsync(sessionId, token);

        public Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string? workspacePath, CancellationToken token) =>
            inner.ListSessionsAsync(workspacePath, token);

        public Task<long> AppendAsync(
            string sessionId,
            ChatMessage message,
            TokenUsage? usage,
            CancellationToken token,
            string? modelKey = null,
            int injectedTokens = 0) =>
            inner.AppendAsync(sessionId, message, usage, token, modelKey, injectedTokens);

        public IAsyncEnumerable<StoredMessage> ReadAsync(
            string sessionId,
            long fromSeq,
            long? toSeq,
            CancellationToken token) =>
            inner.ReadAsync(sessionId, fromSeq, toSeq, token);

        public Task<long> LastSeqAsync(string sessionId, CancellationToken token) =>
            inner.LastSeqAsync(sessionId, token);

        public Task<long> AppendCompactionAsync(string sessionId, CompactionRecord record, CancellationToken token) =>
            inner.AppendCompactionAsync(sessionId, record, token);

        public Task UpdateCompactionAsync(CompactionRecord record, CancellationToken token) =>
            inner.UpdateCompactionAsync(record, token);

        public Task<IReadOnlyList<CompactionRecord>> GetCompactionsAsync(string sessionId, CancellationToken token) =>
            inner.GetCompactionsAsync(sessionId, token);
    }

    private sealed class ScriptedProvider : IChatProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> requests = [];

        public string Id => "scripted";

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
            yield return new TextDelta("## Objective\n- automation summary");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("## Objective\n- automation summary")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
