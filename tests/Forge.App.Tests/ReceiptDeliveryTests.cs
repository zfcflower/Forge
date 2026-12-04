using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A background child's receipt is the answering session's own new turn, and it must reach that session even when its tab is
/// closed: the window opens the view first (the same open path a delivered message uses) and only falls back to the store row
/// when there is no view to open (archived, removed, unreadable, window closing). Both halves of that decision are pinned here
/// - a receipt that is queued into the tab it opened, and a receipt that keeps its store row when nothing can take it.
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
                "「会话回复」子 Agent 的报告",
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
    public Task A_receipt_with_nothing_to_open_stays_a_store_row() => SharedUi.RunAsync(async () =>
    {
        var (store, tab) = await SessionAsync();
        try
        {
            var opened = false;
            var receipt = "「会话回复」子 Agent 的报告";
            var delivered = await MainWindowViewModel.DeliverReceiptAsync(
                tab.SessionId,
                receipt,
                find: static _ => null,
                findOrOpen: static _ => Task.FromResult<SessionWorkspaceViewModel?>(null),
                delivered: _ => opened = true,
                // The real fallback the window uses: the row a reopen replays as the receipt it is.
                keepInStore: () => store.AppendAsync(tab.SessionId, ChatMessage.User(receipt), null, CancellationToken.None));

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
            Assert.Single(userRows);
            Assert.Contains(
                userRows[0].Content.OfType<TextBlock>(),
                static block => block.Text.Contains("子 Agent 的报告", StringComparison.Ordinal));
        }
        finally
        {
            tab.Dispose();
            store.Dispose();
        }
    });

    private async Task<(SqliteSessionStore Store, SessionWorkspaceViewModel Tab)> SessionAsync()
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "receipt delivery"),
            CancellationToken.None);
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => new QuietProvider(),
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
