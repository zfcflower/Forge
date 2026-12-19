using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A receipt queued behind a running turn is the seam's promise that it was kept (forge-core "回程回执"). Two ways a tab can stop
/// being the one that runs it: it is <em>taken over</em> and its queue travels into the rebuilt live view (so nothing may be
/// written, or the same receipt runs twice), or it <em>closes</em> and the queue is gone (so the row must be written). This pins
/// both, because the wrong side of that line is a duplicated receipt or a lost one.
/// </summary>
[Collection("forge-app-ui")]
public sealed class DroppedReceiptTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-dropped-receipt-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    /// <summary>Holds the first request until the test releases it, so the tab is genuinely running while a receipt is queued.</summary>
    private sealed class GatedProvider : IChatProvider
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "gated-dropped-receipt";

        public void Release() => release.TrySetResult();

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            FirstRequest.TrySetResult();
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    [Fact]
    public Task A_taken_over_tab_keeps_a_queued_receipt_and_a_closing_tab_hands_it_back_once() =>
        SharedUi.RunAsync(async () =>
        {
            var store = TempDirectories.Sessions(directory);
            var root = await ((ISessionCatalog)store).CreateAsync(
                new SessionCreate(directory, "root session"),
                CancellationToken.None);
            var provider = new GatedProvider();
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
            using var tab = new SessionWorkspaceViewModel(
                root,
                runtime,
                checkpoints: null,
                store,
                new ProviderServices(Path.Combine(directory, "settings.json"), directory, http))
            {
                AutoResumeDelay = TimeSpan.FromMinutes(5),
            };
            var dropped = new List<ChatMessage>();
            tab.DroppedReceipt += dropped.Add;

            try
            {
                tab.Draft = "first message";
                tab.SendCommand.Execute(null);
                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.True(tab.IsRunning);

                // The receipt waits behind the running turn - which is exactly the state the seam answered "kept" for.
                Assert.True(tab.TryQueueMessage(
                    ChatMessage.Synthetic("receipt text", description: "background", source: "background"),
                    receipt: true));
                Assert.Single(tab.Queued);

                // Taken over: the queue belongs to the view that replaces this one, so the receipt must not be written here -
                // writing it and then running it again is the duplicate this asserts against.
                tab.EnterReadOnly(root);
                Assert.Empty(dropped);
                Assert.Single(tab.Queued);

                // Closing takes the queue with it, so the row is what keeps the earlier "kept" true. Exactly once.
                tab.Dispose();
                var droppedReceipt = Assert.Single(dropped);
                Assert.Equal("receipt text", SessionRuntime.MessageText(droppedReceipt));
                Assert.Equal(MessageKind.Synthetic, droppedReceipt.Kind);
                Assert.Equal("background", droppedReceipt.Source);
                Assert.Equal("background", droppedReceipt.Description);
            }
            finally
            {
                provider.Release();
            }
        });
}
