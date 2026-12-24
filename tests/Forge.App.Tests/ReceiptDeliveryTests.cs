using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Receipts and sub-agent reports reach their session through the persistent inbox (#41): the row is written first, a
/// freshly opened tab hydrates it as a paused queue and explicit acceptance activates it, a running tab takes a steer
/// receipt into the turn in flight, and the row leaves the inbox once the turn or interjection delivered it.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ReceiptDeliveryTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-receipt-delivery-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_persisted_receipt_hydrates_paused_on_reopen_and_runs_when_accepted() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "receipt delivery"),
            CancellationToken.None);
        try
        {
            var receipt = SessionReplies.Build(
                "7",
                "Review agent",
                SessionReplyStatus.Completed,
                reason: null,
                promptSeq: 0,
                report: "all good");
            var message = ChatMessage.Synthetic(receipt, "Review agent", SyntheticSources.Session);
            var item = SessionWorkspaceViewModel.InboxItemFromMessage(
                root.Id,
                message,
                SessionInboxDelivery.Steer,
                receipt: true,
                fromSessionId: "session-review");
            var stored = await store.EnqueueAsync(item, CancellationToken.None);
            var persisted = Assert.Single(await store.ListInboxAsync(root.Id, CancellationToken.None));
            Assert.Equal(SessionInboxKind.Synthetic, persisted.Kind);
            Assert.Equal(SyntheticSources.Session, persisted.SyntheticSource);
            Assert.Equal("Review agent", persisted.SyntheticDescription);
            Assert.True(persisted.Receipt);
            Assert.Equal("session-review", persisted.FromSessionId);
            Assert.Equal(receipt, persisted.Text);

            using var tab = CreateTab(store, root, new QuietProvider());
            var turnEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => turnEnded.TrySetResult();

            await tab.LoadHistoryAsync(CancellationToken.None);
            Assert.True(tab.QueuePaused);
            Assert.Single(tab.Queued);
            Assert.False(tab.IsRunning);

            // Accepting the item that hydration projected must activate that queue item rather than leave it paused.
            Assert.True(tab.AcceptRemoteInboxItem(stored.Item));
            await turnEnded.Task.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            await tab.FlushInboxAsync();

            Assert.False(tab.QueuePaused);
            Assert.Empty(tab.Queued);
            Assert.Empty(await store.ListInboxAsync(root.Id, CancellationToken.None));
            var rows = tab.Transcript.Rounds.SelectMany(static round => round.Rows).ToList();
            var notice = Assert.Single(rows.OfType<SyntheticNoticeViewModel>());
            Assert.Equal(SessionStrings.SyntheticSessionReply("↳", "7", "Review agent").Resolve(), notice.Heading);
            Assert.DoesNotContain(
                rows.OfType<UserMessageViewModel>(),
                static row => row.Text.Contains("会话回复", StringComparison.Ordinal));
        }
        finally
        {
            store.Dispose();
        }
    });

    [Fact]
    public Task A_receipt_reaching_a_running_tab_joins_that_turn_and_leaves_the_inbox() => SharedUi.RunAsync(async () =>
    {
        var provider = new GatedProvider();
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "receipt delivery"),
            CancellationToken.None);
        using var tab = CreateTab(store, root, provider);
        try
        {
            var turns = 0;
            var turnEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ =>
            {
                Interlocked.Increment(ref turns);
                turnEnded.TrySetResult();
            };

            tab.Draft = "long job";
            tab.SendCommand.Execute(null);
            await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            Assert.True(tab.IsRunning);

            var receipt = ChatMessage.Synthetic(
                SessionReplies.BuildChildReport("child-1", "Worker", SessionReplyStatus.Completed, reason: null, "running report"),
                description: "Worker",
                source: SyntheticSources.Subagent);
            var item = SessionWorkspaceViewModel.InboxItemFromMessage(
                root.Id,
                receipt,
                SessionInboxDelivery.Steer,
                receipt: true,
                fromSessionId: "session-child");
            var stored = await store.EnqueueAsync(item, CancellationToken.None);
            Assert.True(tab.AcceptRemoteInboxItem(stored.Item));
            var chip = Assert.Single(tab.Queued);
            Assert.True(chip.IsInterjection);

            provider.Release();
            await turnEnded.Task.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            await tab.FlushInboxAsync();

            // One turn, and its second request is where the model read the receipt. The request's tail (the shell's own
            // notice) sits after it, so the assertion does not lean on the receipt being the last message.
            Assert.Equal(1, Volatile.Read(ref turns));
            Assert.Empty(tab.Queued);
            Assert.Empty(await store.ListInboxAsync(root.Id, CancellationToken.None));
            var notice = Assert.Single(
                tab.Transcript.Rounds.SelectMany(static round => round.Rows).OfType<TurnSyntheticNoticeViewModel>());
            Assert.Equal(
                SessionStrings.SyntheticHeading("↳", LocText.Literal("Worker"), SessionStrings.SyntheticStatusCompleted()).Resolve(),
                notice.Heading);
            lock (provider.Captured)
            {
                Assert.Equal(2, provider.Captured.Count);
                var read = Assert.Single(provider.Captured[1], message => Speaks(message, "running report"));
                Assert.Equal(MessageKind.Synthetic, read.Kind);
                Assert.Equal(SyntheticSources.Subagent, read.Source);
                Assert.Equal("Worker", read.Description);
            }
        }
        finally
        {
            provider.Release();
            store.Dispose();
        }
    });

    private SessionWorkspaceViewModel CreateTab(SqliteSessionStore store, SessionInfo root, IChatProvider provider)
    {
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        return new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store,
            TestProviders.Configure(new ProviderServices(Path.Combine(directory, "settings.json"), directory, http)))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
    }

    /// <summary>Whether one request message is a user message quoting <paramref name="text"/>.</summary>
    private static bool Speaks(ChatMessage message, string text) =>
        message.Role == MessageRole.User
        && message.Content.OfType<TextBlock>().Any(block => block.Text.Contains(text, StringComparison.Ordinal));

    /// <summary>
    /// Answers the first request only when the test lets it go, so the tab is genuinely inside a turn while the receipt arrives;
    /// later requests answer at once, and every request's messages are kept: the case reads what the model was sent.
    /// </summary>
    private sealed class GatedProvider : IChatProvider
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;

        /// <summary>Completes when the first request arrived: the turn has started and is waiting for this answer.</summary>
        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<IReadOnlyList<ChatMessage>> Captured { get; } = [];

        public string Id => "gated";

        public void Release() => release.TrySetResult();

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var index = Interlocked.Increment(ref calls);
            lock (Captured)
            {
                Captured.Add(request.Messages);
            }

            if (index == 1)
            {
                FirstRequest.TrySetResult();
                await release.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            yield return new TextDelta(index == 1 ? "working on it" : "done");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(index == 1 ? "working on it" : "done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    /// <summary>Answers every turn at once: the case is about where the receipt goes, not about streaming.</summary>
    private sealed class QuietProvider : IChatProvider
    {
        public string Id => "quiet";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new TextDelta("ok");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("ok")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
