using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A receipt queued behind a running turn lives in the persistent inbox (#5/#41) at the moment it is queued. A tab that
/// is taken over or closed gives up only its in-memory binding: the row stays exactly once, so reopening the session
/// hydrates the receipt again instead of losing it or duplicating it.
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
    public Task A_taken_over_and_closed_tab_both_leave_the_queued_receipt_row_once() =>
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
                tab.Draft = "first message";
                tab.SendCommand.Execute(null);
                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.True(tab.IsRunning);

                // The receipt waits behind the running turn and is durable at once: the store row is the source of truth.
                Assert.True(tab.TryQueueMessage(
                    ChatMessage.Synthetic("receipt text", description: "background", source: "background"),
                    receipt: true));
                Assert.Single(tab.Queued);
                await tab.FlushInboxAsync();
                var row = Assert.Single(await store.ListInboxAsync(root.Id, CancellationToken.None));
                Assert.Equal("receipt text", row.Text);
                Assert.Equal(SessionInboxKind.Synthetic, row.Kind);
                Assert.Equal("background", row.SyntheticSource);
                Assert.Equal("background", row.SyntheticDescription);
                Assert.True(row.Receipt);

                // Taken over: the queue belongs to the view that replaces this one, so the row is left untouched here.
                tab.EnterReadOnly(root);
                await tab.FlushInboxAsync();
                Assert.Single(tab.Queued);
                Assert.Single(await store.ListInboxAsync(root.Id, CancellationToken.None));

                // Closing the tab releases only its bindings: the row is what keeps the earlier "kept" true, exactly once.
                tab.Dispose();
                await tab.FlushInboxAsync();
                var kept = Assert.Single(await store.ListInboxAsync(root.Id, CancellationToken.None));
                Assert.Equal("receipt text", kept.Text);
                Assert.True(kept.Receipt);
            }
            finally
            {
                provider.Release();
            }
        });
}
