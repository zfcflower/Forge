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
/// A background child's receipt is the answering session's own turn, and it must reach that session even when its tab is
/// closed: the window opens the view first (the same open path a delivered message uses) and only falls back to the store row
/// when there is no view to open (archived, removed, unreadable, window closing). Both halves of that decision are pinned here
/// - a receipt that is queued into the tab it opened, and a receipt that keeps its store row when nothing can take it - and so
/// is the third one: a receipt for a tab that is inside a turn joins that turn instead of becoming a second one.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ReceiptDeliveryTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-receipt-delivery-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_receipt_whose_tab_is_closed_is_queued_into_the_view_that_opens_it() => SharedUi.RunAsync(async () =>
    {
        var (store, tab) = await SessionAsync();
        try
        {
            var turns = 0;
            var turnEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ =>
            {
                Interlocked.Increment(ref turns);
                turnEnded.TrySetResult();
            };

            SessionWorkspaceViewModel? opened = null;
            var keptRows = 0;
            var delivered = await MainWindowViewModel.DeliverReceiptAsync(
                tab.SessionId,
                ChatMessage.User("「会话回复」子 Agent 的报告"),
                fromSessionId: null,
                find: static _ => null,
                findOrOpen: _ => Task.FromResult<SessionWorkspaceViewModel?>(tab),
                delivered: row => opened = row,
                keepInStore: () =>
                {
                    keptRows++;
                    return Task.CompletedTask;
                });
            Assert.True(delivered);
            Assert.Same(tab, opened);
            // One destination only: a receipt that ran in its tab must not also leave a row the reopen would replay.
            Assert.Equal(0, keptRows);

            // The queued receipt is a turn like any other: the tab runs it without anybody touching the composer.
            await turnEnded.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(1, Volatile.Read(ref turns));
            Assert.Contains(
                tab.Transcript.Rounds.SelectMany(static round => round.Rows),
                static row => row is UserMessageViewModel user && user.Text.Contains("子 Agent 的报告", StringComparison.Ordinal));
        }
        finally
        {
            tab.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task A_synthetic_receipt_runs_a_turn_from_a_notice_row_instead_of_a_user_bubble() => SharedUi.RunAsync(async () =>
    {
        var (store, tab) = await SessionAsync();
        try
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => ended.TrySetResult();
            var receipt = SessionReplies.Build(
                "7",
                "Review agent",
                SessionReplyStatus.Completed,
                reason: null,
                promptSeq: 0,
                report: "all good");

            var delivered = await MainWindowViewModel.DeliverReceiptAsync(
                tab.SessionId,
                ChatMessage.Synthetic(receipt, "Review agent", SyntheticSources.Session),
                fromSessionId: "session-review",
                find: _ => tab,
                findOrOpen: _ => Task.FromResult<SessionWorkspaceViewModel?>(tab),
                delivered: static _ => { },
                keepInStore: static () => throw new InvalidOperationException("a tab took the receipt"));

            Assert.True(delivered);
            await ended.Task.WaitAsync(TimeSpan.FromMinutes(1));
            var rows = tab.Transcript.Rounds.SelectMany(static round => round.Rows).ToList();
            var notice = Assert.Single(rows.OfType<SyntheticNoticeViewModel>());
            Assert.Equal(SessionStrings.SyntheticSessionReply("↳", "7", "Review agent").Resolve(), notice.Heading);
            Assert.DoesNotContain(rows.OfType<UserMessageViewModel>(), static row => row.Text.Contains("会话回复", StringComparison.Ordinal));
        }
        finally
        {
            tab.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task A_receipt_with_nothing_to_open_stays_a_store_row() => SharedUi.RunAsync(async () =>
    {
        var (store, tab) = await SessionAsync();
        try
        {
            var opened = false;
            var receipt = ChatMessage.Synthetic(
                SessionReplies.BuildChildReport("child-1", "Worker", SessionReplyStatus.Completed, reason: null, "stored report"),
                description: "Worker",
                source: SyntheticSources.Subagent);
            var delivered = await MainWindowViewModel.DeliverReceiptAsync(
                tab.SessionId,
                receipt,
                fromSessionId: null,
                find: static _ => null,
                findOrOpen: static _ => Task.FromResult<SessionWorkspaceViewModel?>(null),
                delivered: _ => opened = true,
                // The real fallback the window uses: the row a reopen replays as the receipt it is.
                keepInStore: () => store.AppendAsync(tab.SessionId, receipt, null, CancellationToken.None));

            // Nothing took it into a view, so the row is the destination - and it is there exactly once.
            Assert.False(delivered);
            Assert.False(opened);
            Assert.Empty(tab.Transcript.Rounds.SelectMany(static round => round.Rows).OfType<UserMessageViewModel>());
            var stored = new List<ChatMessage>();
            await foreach (var row in store.ReadAsync(tab.SessionId, 1, null, CancellationToken.None))
            {
                stored.Add(row.Message);
            }

            var userRows = stored.Where(static message => message.Role == MessageRole.User).ToArray();
            var storedReceipt = Assert.Single(userRows);
            Assert.Equal(MessageKind.Synthetic, storedReceipt.Kind);
            Assert.Equal(SyntheticSources.Subagent, storedReceipt.Source);
            Assert.Equal("Worker", storedReceipt.Description);
            Assert.Contains(
                storedReceipt.Content.OfType<TextBlock>(),
                static block => block.Text.Contains("stored report", StringComparison.Ordinal));
        }
        finally
        {
            tab.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task A_receipt_reaching_a_tab_that_is_inside_a_turn_joins_that_turn_instead_of_starting_a_second_one() => SharedUi.RunAsync(async () =>
    {
        var provider = new GatedProvider();
        var (store, tab) = await SessionAsync(provider);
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
            await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.True(tab.IsRunning);

            var keptRows = 0;
            var receipt = ChatMessage.Synthetic(
                SessionReplies.BuildChildReport("child-1", "Worker", SessionReplyStatus.Completed, reason: null, "running report"),
                description: "Worker",
                source: SyntheticSources.Subagent);
            var delivered = await MainWindowViewModel.DeliverReceiptAsync(
                tab.SessionId,
                receipt,
                fromSessionId: "session-child",
                find: _ => tab,
                findOrOpen: _ => Task.FromResult<SessionWorkspaceViewModel?>(tab),
                delivered: static _ => { },
                keepInStore: () =>
                {
                    keptRows++;
                    return Task.CompletedTask;
                });

            // Taken by the running turn: it is not a task of its own, so nothing waits in the strip and nothing goes to the store.
            Assert.True(delivered);
            Assert.Equal(0, keptRows);
            Assert.Empty(tab.Queued);

            provider.Release();
            await turnEnded.Task.WaitAsync(TimeSpan.FromMinutes(1));

            // One turn, and its second request is where the model read the receipt. The request's tail (the shell's own
            // notice) sits after it, so the assertion does not lean on the receipt being the last message.
            Assert.Equal(1, Volatile.Read(ref turns));
            var notice = Assert.Single(
                tab.Transcript.Rounds.SelectMany(static round => round.Rows).OfType<TurnSyntheticNoticeViewModel>());
            Assert.Equal(
                SessionStrings.SyntheticHeading("↳", LocText.Literal("Worker"), SessionStrings.SyntheticStatusCompleted()).Resolve(),
                notice.Heading);
            lock (provider.Captured)
            {
                Assert.Equal(2, provider.Captured.Count);
                var read = Assert.Single(provider.Captured[1], static message => Speaks(message, "running report"));
                Assert.Equal(MessageKind.Synthetic, read.Kind);
                Assert.Equal(SyntheticSources.Subagent, read.Source);
                Assert.Equal("Worker", read.Description);
            }

            Assert.Empty(tab.Queued);
        }
        finally
        {
            provider.Release();
            tab.Dispose();
            store.Dispose();
        }
    });

    private async Task<(SqliteSessionStore Store, SessionWorkspaceViewModel Tab)> SessionAsync(IChatProvider? provider = null)
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "receipt delivery"),
            CancellationToken.None);
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider ?? new QuietProvider(),
                HostClient: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        var tab = new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, new HttpClient()))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
        return (store, tab);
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
                await release.Task.WaitAsync(ct);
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
