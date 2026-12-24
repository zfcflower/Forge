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
/// The desktop composer queue is a projection of the persistent inbox (#5): queueing writes the row at once, withdrawing
/// removes it again, and a reopened tab hydrates what is still pending as a paused queue that runs once resumed.
/// </summary>
[Collection("forge-app-ui")]
public sealed class InboxLifecycleTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-inbox-lifecycle-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_queued_prompt_is_durable_until_taken_and_withdraw_removes_its_row() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "inbox queue"), CancellationToken.None);
        var provider = new GatedProvider();
        using var tab = CreateTab(store, root, provider);
        try
        {
            tab.Draft = "running";
            tab.SendCommand.Execute(null);
            await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            Assert.True(tab.IsRunning);

            Assert.True(tab.TryQueueMessage("follow up"));
            Assert.Single(tab.Queued);
            await tab.FlushInboxAsync();
            var row = Assert.Single(await store.ListInboxAsync(root.Id, CancellationToken.None));
            Assert.Equal("follow up", row.Text);
            Assert.Equal(SessionInboxKind.User, row.Kind);
            Assert.Equal(SessionInboxDelivery.Queue, row.Delivery);

            Assert.Single(tab.Queued).WithdrawCommand.Execute(null);
            Assert.Empty(tab.Queued);
            Assert.Equal("follow up", tab.Draft);
            await tab.FlushInboxAsync();
            Assert.Empty(await store.ListInboxAsync(root.Id, CancellationToken.None));
        }
        finally
        {
            provider.Release();
            store.Dispose();
        }
    });

    [Fact]
    public Task A_persisted_user_prompt_reopens_as_a_paused_queue_and_runs_on_resume() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "inbox reopen"), CancellationToken.None);
        await store.EnqueueAsync(
            new SessionInboxItem(
                "pending-user",
                root.Id,
                SessionInboxKind.User,
                SessionInboxDelivery.Queue,
                "ask later",
                EnqueuedAt: DateTimeOffset.UtcNow),
            CancellationToken.None);
        var provider = new CountingProvider();
        using var tab = CreateTab(store, root, provider);
        try
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => ended.TrySetResult();

            await tab.LoadHistoryAsync(CancellationToken.None);
            Assert.True(tab.QueuePaused);
            Assert.Single(tab.Queued);
            Assert.False(tab.IsRunning);
            Assert.Equal(0, provider.Calls);

            tab.ResumeRemoteQueue();
            await ended.Task.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            await tab.FlushInboxAsync();

            Assert.Equal(1, provider.Calls);
            Assert.False(tab.QueuePaused);
            Assert.Empty(tab.Queued);
            Assert.Empty(await store.ListInboxAsync(root.Id, CancellationToken.None));
            Assert.Contains(
                tab.Transcript.Rounds.SelectMany(static round => round.Rows).OfType<UserMessageViewModel>(),
                static row => row.Text == "ask later");
        }
        finally
        {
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

    private sealed class GatedProvider : IChatProvider
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;

        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "gated-inbox";

        public void Release() => release.TrySetResult();

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                FirstRequest.TrySetResult();
                await release.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class CountingProvider : IChatProvider
    {
        public int Calls { get; private set; }

        public string Id => "counting-inbox";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            Calls++;
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
