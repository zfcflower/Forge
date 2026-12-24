using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Manual compaction requested while a turn runs executes between model steps rather than failing or waiting for the turn to
/// end, and duplicate requests merge into the compaction already in flight.
/// </summary>
[Collection("forge-app-ui")]
public sealed class CompactQueueTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-compact-queue-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_running_turn_compacts_between_steps_and_merges_duplicates() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), TestContext.Current.CancellationToken);
        var provider = new QueuedCompactionProvider();
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        using var http = new HttpClient();
        var tab = new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store,
            TestProviders.Configure(new ProviderServices(Path.Combine(directory, "settings.json"), directory, http)))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
        try
        {
            var completedTurns = 0;
            var twoTurns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ =>
            {
                if (Interlocked.Increment(ref completedTurns) == 2)
                {
                    twoTurns.TrySetResult();
                }
            };

            tab.Draft = "first question";
            tab.SendCommand.Execute(null);
            await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(tab.IsRunning);

            tab.Draft = "queued question";
            Assert.True(tab.QueueCommand.CanExecute(null));
            tab.QueueCommand.Execute(null);
            Assert.Single(tab.Queued);

            Assert.True(tab.CanCompactNow);
            Assert.True(tab.CompactCommand.CanExecute(null));
            tab.CompactCommand.Execute(null);

            // A duplicate /compact while one is in flight merges into it instead of starting another compaction.
            tab.Draft = "  /compact  ";
            Assert.True(tab.QueueCommand.CanExecute(null));
            tab.QueueCommand.Execute(null);
            Assert.Equal(string.Empty, tab.Draft);
            Assert.Single(tab.Queued);

            provider.ReleaseFirst();
            await twoTurns.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            Assert.Equal(["first-main", "compaction", "later-main"], provider.Kinds);
            Assert.Empty(tab.Queued);
            var record = Assert.Single(await store.GetCompactionsAsync(root.Id, TestContext.Current.CancellationToken));
            Assert.Equal(CompactionStatus.Completed, record.Status);
            Assert.Equal(CompactionReason.Manual, record.Reason);
            Assert.Equal("## Objective\n- queued summary", record.Summary);
            Assert.NotNull(record.InputId);

            // The live compaction row sits inside the turn card that was running when it made room, not in the later turn
            // card and not as a duplicate standalone row.
            var cards = tab.Transcript.Rounds.Select(static round => round.Card).OfType<TurnCardViewModel>().ToArray();
            Assert.Equal(2, cards.Length);
            var folded = Assert.Single(cards[0].Blocks.OfType<TurnCompactionViewModel>());
            Assert.Equal("## Objective\n- queued summary", folded.Content.Summary);
            Assert.Empty(cards[1].Blocks.OfType<TurnCompactionViewModel>());
            Assert.Empty(tab.Transcript.FlatRows().OfType<CompactionItemViewModel>());
        }
        finally
        {
            provider.ReleaseFirst();
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Each_main_session_tab_compacts_its_own_session_row() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var store = TempDirectories.Sessions(directory);
        var ct = TestContext.Current.CancellationToken;
        var first = await store.CreateAsync(new SessionCreate(directory, "first"), ct);
        var second = await store.CreateAsync(new SessionCreate(directory, "second"), ct);
        foreach (var session in new[] { first, second })
        {
            await store.AppendAsync(session.Id, ChatMessage.User("question for " + session.Title), null, ct);
            await store.AppendAsync(session.Id, ChatMessage.Assistant("answer for " + session.Title), null, ct);
        }

        var provider = new ChildCompactionProvider();
        using var http = new HttpClient();
        var providers = TestProviders.Configure(new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));
        var firstRuntime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            first);
        var secondRuntime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            second);
        using var firstTab = new SessionWorkspaceViewModel(first, firstRuntime, checkpoints: null, store, providers)
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
        using var secondTab = new SessionWorkspaceViewModel(second, secondRuntime, checkpoints: null, store, providers)
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
        try
        {
            await firstTab.CompactNowAsync();
            await secondTab.CompactNowAsync();

            var firstRecord = Assert.Single(await store.GetCompactionsAsync(first.Id, ct));
            var secondRecord = Assert.Single(await store.GetCompactionsAsync(second.Id, ct));
            Assert.Equal(CompactionStatus.Completed, firstRecord.Status);
            Assert.Equal(CompactionStatus.Completed, secondRecord.Status);
            Assert.Contains("question for first", provider.Transcripts[0], StringComparison.Ordinal);
            Assert.Contains("question for second", provider.Transcripts[1], StringComparison.Ordinal);
        }
        finally
        {
            firstTab.Dispose();
            secondTab.Dispose();
            firstRuntime.Dispose();
            secondRuntime.Dispose();
            store.Dispose();
        }
    });

    private sealed class ChildCompactionProvider : IChatProvider
    {
        public List<string> Transcripts { get; } = [];

        public string Id => "child-compaction";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            lock (Transcripts)
            {
                Transcripts.Add(string.Join("\n", request.Messages.SelectMany(static message => message.Content)
                    .OfType<TextBlock>()
                    .Select(static block => block.Text)));
            }

            yield return new TextDelta("## Objective\n- summary");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("## Objective\n- summary")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class QueuedCompactionProvider : IChatProvider
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock gate = new();
        private int mainCalls;

        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Kinds { get; } = [];

        public string Id => "queued-compaction";

        public void ReleaseFirst() => release.TrySetResult();

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var compaction = request.Messages.Any(static message =>
                message.Role == MessageRole.User
                && message.Content.OfType<TextBlock>().Any(static block =>
                    block.Text.Contains("Summarize only what the user and the assistant said", StringComparison.Ordinal)));
            string kind;
            string text;
            lock (gate)
            {
                if (compaction)
                {
                    kind = "compaction";
                    text = "## Objective\n- queued summary";
                }
                else if (Interlocked.Increment(ref mainCalls) == 1)
                {
                    kind = "first-main";
                    text = "first answer";
                }
                else
                {
                    kind = "later-main";
                    text = "later answer";
                }

                Kinds.Add(kind);
            }

            if (kind == "first-main")
            {
                FirstRequest.TrySetResult();
                await release.Task.WaitAsync(ct);
            }

            yield return new TextDelta(text);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(text)]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
