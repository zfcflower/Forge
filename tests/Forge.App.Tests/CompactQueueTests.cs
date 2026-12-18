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
/// A manual compaction requested while a turn runs joins the tab's pending work instead of failing, merges duplicates,
/// and runs at the first safe point before queued composer messages.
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
    public Task A_running_turn_queues_and_merges_manual_compaction_before_messages() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), TestContext.Current.CancellationToken);
        var provider = new QueuedCompactionProvider();
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                HostClient: null,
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
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http))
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

            // A duplicate /compact request while one is pending merges into it instead of adding a chip or a notice.
            tab.Draft = "  /compact  ";
            Assert.True(tab.QueueCommand.CanExecute(null));
            tab.QueueCommand.Execute(null);
            Assert.Equal(string.Empty, tab.Draft);
            Assert.Single(tab.Queued);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            var queuedNotice = CompactionStrings.Queued().Resolve();
            Assert.Single(
                tab.Transcript.Rounds.SelectMany(static round => round.Rows).OfType<NoticeViewModel>(),
                notice => notice.Text == queuedNotice);

            provider.ReleaseFirst();
            await twoTurns.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            Assert.Equal(["first-main", "compaction", "later-main"], provider.Kinds);
            Assert.Empty(tab.Queued);
            var record = Assert.Single(await store.GetCompactionsAsync(root.Id, TestContext.Current.CancellationToken));
            Assert.Equal(CompactionStatus.Completed, record.Status);
            Assert.Equal("## Objective\n- queued summary", record.Summary);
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
    public Task An_agent_session_tab_compacts_its_own_child_not_the_root() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), TestContext.Current.CancellationToken);
        await store.AppendAsync(root.Id, ChatMessage.User("root question"), null, TestContext.Current.CancellationToken);
        await store.AppendAsync(root.Id, ChatMessage.Assistant("root answer"), null, TestContext.Current.CancellationToken);
        var child = await store.CreateAsync(
            new SessionCreate(directory, "Worker 1")
            {
                ParentSessionId = root.Id,
                AgentKind = "Worker",
                ChildDriver = AgentSessionKinds.ChildDriverUser,
            },
            TestContext.Current.CancellationToken);
        await store.AppendAsync(child.Id, ChatMessage.User("child question"), null, TestContext.Current.CancellationToken);
        await store.AppendAsync(child.Id, ChatMessage.Assistant("child answer"), null, TestContext.Current.CancellationToken);
        var provider = new ChildCompactionProvider();
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                HostClient: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        using var http = new HttpClient();
        var tab = new SessionWorkspaceViewModel(
            child,
            runtime,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http),
            agentSession: new AgentSessionLaunch(root, Ordinal: 1, IsDraft: false, Forge.Core.Prompts.BuiltInAgents.Worker))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
        try
        {
            await tab.CompactNowAsync();

            var record = Assert.Single(await store.GetCompactionsAsync(child.Id, TestContext.Current.CancellationToken));
            Assert.Equal(CompactionStatus.Completed, record.Status);
            Assert.Equal("## Objective\n- child summary", record.Summary);
            Assert.Empty(await store.GetCompactionsAsync(root.Id, TestContext.Current.CancellationToken));
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    private sealed class ChildCompactionProvider : IChatProvider
    {
        public string Id => "child-compaction";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return new TextDelta("## Objective\n- child summary");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("## Objective\n- child summary")]),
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
