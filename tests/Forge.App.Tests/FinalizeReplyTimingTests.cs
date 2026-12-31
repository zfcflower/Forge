using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A synthetic report that lands while the turn is finalizing (manual compaction runs there) is read one last time before the
/// turn closes, so the answer never closes over a report nobody saw.
/// </summary>
public sealed class FinalizeReplyTimingTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-finalize-reply-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_report_arriving_during_finalize_compaction_is_read_and_answered_in_the_same_turn()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "finalize race", ct);
        var provider = new FinalizeRaceProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("model"),
                Compaction = new CompactionPolicy { Auto = true, Background = false, KeepTokens = 15_000 },
            },
        });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        provider.Host = host;
        provider.Root = root;

        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "start the work", ct))
        {
            events.Add(evt);
        }

        Assert.Equal(2, provider.MainRequests.Count);
        Assert.Contains("report during finalize", MessageText(provider.MainRequests[1]), StringComparison.Ordinal);
        Assert.Single(events.OfType<AgentInterjected>());
        Assert.Single(events.OfType<AgentTurnCompleted>());
        Assert.Contains("final answer after report", MessageText(root.History[^1]), StringComparison.Ordinal);
    }

    private static string MessageText(ChatRequest request) =>
        string.Join(
            "\n",
            request.Messages.SelectMany(static message => message.Content.OfType<TextBlock>().Select(static block => block.Text)));

    private static string MessageText(ChatMessage message) =>
        string.Concat(message.Content.OfType<TextBlock>().Select(static block => block.Text));

    private sealed class FinalizeRaceProvider : IChatProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> mainRequests = [];
        private bool compactionRequested;

        public AgentHost? Host { get; set; }

        public AgentInstance? Root { get; set; }

        public string Id => "finalize-race";

        public IReadOnlyList<ChatRequest> MainRequests
        {
            get
            {
                lock (gate)
                {
                    return [.. mainRequests];
                }
            }
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (IsCompactionRequest(request))
            {
                Assert.NotNull(Root);
                Root.Interject(ChatMessage.Synthetic(
                    "report during finalize",
                    description: "Worker",
                    source: SyntheticSources.Subagent));
                await Task.Yield();
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("## Objective\n- summary")]),
                    TokenUsage.Empty,
                    StopReason.EndTurn);
                yield break;
            }

            bool first;
            lock (gate)
            {
                mainRequests.Add(request);
                first = mainRequests.Count == 1;
                if (first && !compactionRequested)
                {
                    compactionRequested = true;
                }
            }

            if (first)
            {
                Assert.NotNull(Host);
                Assert.NotNull(Root);
                await Host.RequestCompactionAsync(Root, NoOpAgentEventSink.Instance, "msg_finalize_race", "steer", ct)
                    .ConfigureAwait(false);
                await Task.Yield();
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("final answer before report")]),
                    TokenUsage.Empty,
                    StopReason.EndTurn);
                yield break;
            }

            await Task.Yield();
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("final answer after report")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }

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
}
