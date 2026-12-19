using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Memory reclamation for history that the store can rebuild: an inactive read-only session drops its replayed transcript
/// and replays the newest page on its next activation, and a finished sub-agent past its reuse window drops its transcript
/// while its finished-menu row stays (opening it replays from the store).
/// </summary>
[Collection("forge-app-ui")]
public sealed class MemoryReclamationTests : IDisposable
{
    private const string OnePixelPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    private readonly string directory = TempDirectories.Create("forge-memory-reclaim-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task An_inactive_read_only_tab_drops_its_transcript_and_replays_the_newest_page_on_activation()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        const int turns = 60;
        for (var turn = 1; turn <= turns; turn++)
        {
            await store.AppendAsync(root.Id, ChatMessage.User($"question {turn}"), null, CancellationToken.None);
            await store.AppendAsync(root.Id, ChatMessage.Assistant($"answer {turn}"), null, CancellationToken.None);
        }

        var session = ReadOnlySession(root, store);
        await session.EnsureHistoryAsync(CancellationToken.None);
        static List<int> Cards(TranscriptViewModel transcript) =>
            [.. transcript.Rounds.Where(round => round.Card is not null).Select(round => round.Card!.Round)];
        var loaded = Cards(session.Transcript);
        Assert.Equal(SessionWorkspaceViewModel.HistoryPageMessages / 2, loaded.Count);
        Assert.Equal(11, loaded[0]);
        Assert.True(session.HasOlderHistory);

        Assert.True(session.UnloadHistoryForReuse());
        Assert.Empty(Cards(session.Transcript));
        Assert.False(session.HasOlderHistory);
        Assert.False(session.UnloadHistoryForReuse());

        // The next activation replays the same newest page: same round numbers, paging state back; the roster is kept.
        await session.EnsureHistoryAsync(CancellationToken.None);
        Assert.Equal(loaded, Cards(session.Transcript));
        Assert.True(session.HasOlderHistory);
        session.Dispose();
    }

    [Fact]
    public async Task An_active_transcript_stops_loading_older_pages_at_the_page_limit()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        const int turns = 450;
        for (var turn = 1; turn <= turns; turn++)
        {
            await store.AppendAsync(root.Id, ChatMessage.User($"question {turn}"), null, CancellationToken.None);
            await store.AppendAsync(root.Id, ChatMessage.Assistant($"answer {turn}"), null, CancellationToken.None);
        }

        var session = ReadOnlySession(root, store);
        await session.EnsureHistoryAsync(CancellationToken.None);
        static List<int> Cards(TranscriptViewModel transcript) =>
            [.. transcript.Rounds.Where(round => round.Card is not null).Select(round => round.Card!.Round)];

        var loaded = 0;
        while (session.HasOlderHistory && loaded < 20)
        {
            Assert.Equal(SessionWorkspaceViewModel.OlderPageLoad.Loaded, await session.LoadOlderHistoryAsync(CancellationToken.None));
            loaded++;
        }

        // 8 pages x 100 messages = 800 messages = 400 turns; the newest page is page one, so 7 older pages load.
        Assert.Equal(SessionWorkspaceViewModel.HistoryPageLimit - 1, loaded);
        var rounds = Cards(session.Transcript);
        Assert.Equal(400, rounds.Count);
        Assert.Equal(51, rounds[0]);
        Assert.Equal(450, rounds[^1]);
        Assert.False(session.HasOlderHistory);
        Assert.Equal(SessionWorkspaceViewModel.OlderPageLoad.Exhausted, await session.LoadOlderHistoryAsync(CancellationToken.None));
        session.Dispose();
    }

    [Fact]
    public async Task An_in_flight_older_page_read_blocks_unloading_and_does_not_duplicate_rounds()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        const int turns = 60;
        for (var turn = 1; turn <= turns; turn++)
        {
            await store.AppendAsync(root.Id, ChatMessage.User($"question {turn}"), null, CancellationToken.None);
            await store.AppendAsync(root.Id, ChatMessage.Assistant($"answer {turn}"), null, CancellationToken.None);
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = ReadOnlySession(root, new GatedStore(store, gate.Task, entered));
        await session.EnsureHistoryAsync(CancellationToken.None);
        static List<int> Cards(TranscriptViewModel transcript) =>
            [.. transcript.Rounds.Where(round => round.Card is not null).Select(round => round.Card!.Round)];
        var newestPage = Cards(session.Transcript);
        Assert.Equal(50, newestPage.Count);
        Assert.True(session.HasOlderHistory);

        var loading = session.LoadOlderHistoryAsync(CancellationToken.None);
        await entered.Task;

        // Pressure must not unload the transcript while the older page is being read: the late page would prepend into an
        // empty transcript and the next replay would add the newest page on top, duplicating the page later.
        Assert.False(session.UnloadHistoryForReuse());
        Assert.Equal(newestPage, Cards(session.Transcript));
        gate.SetResult();
        Assert.Equal(SessionWorkspaceViewModel.OlderPageLoad.Loaded, await loading);

        Assert.Equal(Enumerable.Range(1, turns), Cards(session.Transcript));
        Assert.False(session.HasOlderHistory);
        session.Dispose();
    }

    [Fact]
    public Task An_offscreen_thumbnail_view_releases_its_bitmap_and_redecodes_when_attached_again() => SharedUi.RunAsync(async () =>
    {
        var codec = ImageThumbnailViewModel.Codec;
        ImageThumbnailViewModel.Codec = new TestCodec();
        var window = new Window { Width = 200, Height = 200 };
        try
        {
            var image = new MessageImageViewModel(new ImageBlock("image/png", OnePixelPng));
            var view = new ThumbnailImageView { DataContext = image };
            window.Content = view;
            window.Show();
            SharedUi.Settle(window);
            Assert.NotNull(image.Decoding);
            await image.Decoding!;
            SharedUi.Settle(window);
            Assert.NotNull(image.Thumbnail);
            Assert.NotNull(view.Source);

            // Leaving the visual tree (a virtualized row scrolled out, a closed drawer, an inactive tab) disposes the bitmap.
            window.Content = null;
            SharedUi.Settle(window);
            Assert.Null(image.Thumbnail);
            Assert.Null(view.Source);

            // Attaching again decodes from the stored block on demand.
            var second = new ThumbnailImageView { DataContext = image };
            window.Content = second;
            SharedUi.Settle(window);
            Assert.NotNull(image.Decoding);
            await image.Decoding!;
            SharedUi.Settle(window);
            Assert.NotNull(image.Thumbnail);
            Assert.NotNull(second.Source);
        }
        finally
        {
            window.Close();
            ImageThumbnailViewModel.Codec = codec;
        }
    });

    [Fact]
    public Task A_finished_sub_agent_past_its_reuse_window_drops_its_transcript() => SharedUi.RunAsync(() =>
    {
        var clock = new Clock();
        var session = Session(clock);
        var startedAt = clock.GetUtcNow();
        session.OnAgentEvent(new AgentSubAgentStarted("root", "Worker-1", "Worker", "Do the thing.", "test-model", "child-1", startedAt));
        Pump();
        var agent = Assert.Single(session.SubAgents);
        Assert.False(agent.Transcript.IsEmpty);

        session.OnAgentEvent(new AgentSubAgentFinished("Worker-1", SubAgentStatus.Completed, TokenUsage.Empty, TimeSpan.FromMinutes(1), null, startedAt.AddMinutes(1)));
        Pump();
        clock.Now = startedAt.AddMinutes(30);
        session.Tick();
        Assert.Same(agent, Assert.Single(session.SubAgents));
        Assert.False(agent.Transcript.IsEmpty);

        // Past the reuse window the row moves to the finished menu and its in-memory transcript goes with it.
        clock.Now = startedAt.AddHours(2);
        session.Tick();
        Assert.Empty(session.SubAgents);
        Assert.Same(agent, Assert.Single(session.Finished));
        Assert.True(agent.Transcript.IsEmpty);
        session.Dispose();
        return Task.CompletedTask;
    });

    private SessionWorkspaceViewModel ReadOnlySession(SessionInfo info, ISessionStore store) =>
        new(
            info,
            runtime: null,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));

    private SessionWorkspaceViewModel Session(TimeProvider clock)
    {
        Directory.CreateDirectory(directory);
        using var store = new SqliteSessionStore(directory);
        var root = store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None).GetAwaiter().GetResult();
        return new SessionWorkspaceViewModel(
            root,
            runtime: null,
            checkpoints: null,
            store: TempDirectories.Sessions(directory),
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http))
        {
            Clock = clock,
        };
    }

    private static void Pump()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestCodec : IImageCodec
    {
        public PreparedImage Prepare(byte[] data, string mediaType) => new(mediaType, data, null);

        public Bitmap? Thumbnail(byte[] data)
        {
            using var stream = new MemoryStream(data);
            return new Bitmap(stream);
        }

        public Bitmap? Thumbnail(byte[] data, int maxLongEdge) => Thumbnail(data);
    }

    /// <summary>
    /// A store whose older-page read can be held open until the test releases it, so unloading during a read is exercised
    /// deterministically instead of racing SQLite.
    /// </summary>
    private sealed class GatedStore(ISessionStore inner, Task gate, TaskCompletionSource entered) : ISessionStore
    {
        public Task<SessionInfo> CreateSessionAsync(string workspacePath, string title, CancellationToken ct) =>
            inner.CreateSessionAsync(workspacePath, title, ct);

        public Task<SessionInfo?> GetSessionAsync(string sessionId, CancellationToken ct) =>
            inner.GetSessionAsync(sessionId, ct);

        public Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string? workspacePath, CancellationToken ct) =>
            inner.ListSessionsAsync(workspacePath, ct);

        public Task<long> AppendAsync(
            string sessionId,
            ChatMessage message,
            TokenUsage? usage,
            CancellationToken ct,
            string? modelKey = null,
            int injectedTokens = 0) =>
            inner.AppendAsync(sessionId, message, usage, ct, modelKey, injectedTokens);

        public IAsyncEnumerable<StoredMessage> ReadAsync(string sessionId, long fromSeq, long? toSeq, CancellationToken ct) =>
            inner.ReadAsync(sessionId, fromSeq, toSeq, ct);

        public Task<long> LastSeqAsync(string sessionId, CancellationToken ct) => inner.LastSeqAsync(sessionId, ct);

        public Task<SessionPage> ReadTailAsync(string sessionId, long beforeSeq, int maxMessages, CancellationToken ct) =>
            inner.ReadTailAsync(sessionId, beforeSeq, maxMessages, ct);

        public async Task<SessionPage> ReadTailAsync(
            string sessionId,
            long beforeSeq,
            int maxMessages,
            long? turnsAboveBeforeSeq,
            CancellationToken ct)
        {
            if (beforeSeq != long.MaxValue)
            {
                entered.TrySetResult();
                await gate.ConfigureAwait(false);
            }

            return await inner.ReadTailAsync(sessionId, beforeSeq, maxMessages, turnsAboveBeforeSeq, ct).ConfigureAwait(false);
        }

        public Task<long> AppendCompactionAsync(string sessionId, CompactionRecord record, CancellationToken ct) =>
            inner.AppendCompactionAsync(sessionId, record, ct);

        public Task UpdateCompactionAsync(CompactionRecord record, CancellationToken ct) => inner.UpdateCompactionAsync(record, ct);

        public Task<IReadOnlyList<CompactionRecord>> GetCompactionsAsync(string sessionId, CancellationToken ct) =>
            inner.GetCompactionsAsync(sessionId, ct);
    }
}
