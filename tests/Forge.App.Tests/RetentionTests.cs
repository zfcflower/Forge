using Avalonia.Controls;
using Avalonia.Media.Imaging;
using AvaloniaEdit.Document;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Editing;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Storage;
using Forge.Editor.Lsp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a closed tab, a cleared transcript or a dismissed popup must stop holding. Each test names the object that used to
/// stay rooted — the card holding a selection, the picture cache's entry order, a decoded thumbnail, a completion item's
/// cancellation sources, an approval title, a hover answer, a follower's overlays — and reads it through the counter the
/// product exposes for it (<c>SelectionHolder</c>, <c>OrderCount</c>, <c>LiveDecodedCount</c>, <c>LiveSourceCount</c>,
/// <c>Count</c>, <c>CachedCount</c>), the same shape as <c>RowControlPool.Count</c>: a leak is invisible in a behavioural
/// assertion and obvious in a count.
/// </summary>
[Collection("forge-app-ui")]
public sealed class RetentionTests
{
    private const string OnePixelPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    /// <summary>
    /// A card that leaves the window must stop being the selection holder: the static field otherwise keeps the card, the block
    /// controls it collected and — through their data context — the closed transcript, until the user happens to press another card.
    /// </summary>
    [Fact]
    public Task A_card_that_leaves_the_window_lets_go_of_its_selection() => SharedUi.RunAsync(() =>
    {
        var card = new SelectableCard { Child = new SelectableBlock { Text = "the selected line" } };
        var window = new Window { Width = 420, Height = 220, Content = card };
        window.Show();
        SharedUi.Settle(window);

        card.SelectAll();
        Assert.Same(card, SelectableCard.SelectionHolder);

        window.Content = null;
        SharedUi.Settle(window);

        Assert.Null(SelectableCard.SelectionHolder);
        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>
    /// A picture whose stamp changes is reloaded; each replacement used to add another key to the cache's order without ever
    /// taking one out, so the order grew with every re-render while the cache itself held one entry.
    /// </summary>
    [Fact]
    public Task Reloading_one_picture_keeps_one_key_in_the_cache_order() => SharedUi.RunAsync(async () =>
    {
        ChatPictures.ResetForTests();
        var folder = Directory.CreateTempSubdirectory("forge-retention-");
        try
        {
            // A real one-pixel PNG, re-stamped each round: the load succeeds and the cache hits on a changed stamp, which is the
            // replacement path that used to add a key per reload.
            var picture = Path.Combine(folder.FullName, "changing.png");
            await File.WriteAllBytesAsync(picture, Convert.FromBase64String(OnePixelPng));
            var written = File.GetLastWriteTimeUtc(picture);
            for (var attempt = 0; attempt < 100; attempt++)
            {
                File.SetLastWriteTimeUtc(picture, written.AddSeconds(attempt + 1));
                await ChatPictures.AcquireAsync(picture, null);
                await DrainAsync();
            }

            Assert.Equal(1, ChatPictures.CacheCount);
            Assert.Equal(1, ChatPictures.OrderCount);
        }
        finally
        {
            ChatPictures.ResetForTests();
            folder.Delete(true);
        }
    });

    /// <summary>
    /// A cleared transcript owns the thumbnails its rows decoded; nothing else disposes them, so the pixels of a closed session
    /// stayed resident until Skia's finalizer ran.
    /// </summary>
    [Fact]
    public Task Clearing_a_transcript_releases_the_thumbnails_it_decoded() => SharedUi.RunAsync(async () =>
    {
        var codec = ImageThumbnailViewModel.Codec;
        ImageThumbnailViewModel.Codec = new TestCodec();
        try
        {
            var before = ImageThumbnailViewModel.LiveDecodedCount;
            var transcript = new TranscriptViewModel(collapseOlderTurns: false);
            transcript.AddUserMessage("look", DateTimeOffset.UnixEpoch, [new ImageBlock("image/png", OnePixelPng)]);
            var message = Assert.IsType<UserMessageViewModel>(transcript.Rounds[0].Rows[0]);
            var image = Assert.Single(message.Images);

            _ = image.Thumbnail;
            await image.Decoding!;
            Assert.Equal(before + 1, ImageThumbnailViewModel.LiveDecodedCount);

            transcript.Clear();

            Assert.Equal(before, ImageThumbnailViewModel.LiveDecodedCount);
        }
        finally
        {
            ImageThumbnailViewModel.Codec = codec;
        }
    });

    /// <summary>
    /// A sub-agent transcript collapses every finished turn when the next begins, and a collapsed turn's rows leave the list —
    /// the card keeps them. Releasing only what the list shows would keep every tool image of every finished turn decoded.
    /// </summary>
    [Fact]
    public Task Clearing_a_collapsed_turn_releases_the_images_its_card_still_holds() => SharedUi.RunAsync(async () =>
    {
        var codec = ImageThumbnailViewModel.Codec;
        ImageThumbnailViewModel.Codec = new TestCodec();
        try
        {
            var before = ImageThumbnailViewModel.LiveDecodedCount;
            var transcript = new TranscriptViewModel(collapseOlderTurns: true);
            transcript.AddUserMessage("look", DateTimeOffset.UnixEpoch, [new ImageBlock("image/png", OnePixelPng)]);
            var call = new ToolCall("call-1", "read", "{}");
            var card = transcript.BeginTurn(DateTimeOffset.UnixEpoch);
            card.AddTool(call);
            card.CompleteTool(call, new ToolResult([new ImageBlock("image/png", OnePixelPng)]));

            // The turn ends and the next one starts: a sub-agent transcript folds everything but its newest turn.
            transcript.EndIsolatedTurn(TimeSpan.FromSeconds(1), null);
            transcript.AddUserMessage("again", DateTimeOffset.UnixEpoch.AddMinutes(1));
            transcript.BeginTurn(DateTimeOffset.UnixEpoch.AddMinutes(1));

            var previous = transcript.Rounds[0];
            Assert.False(previous.Card!.IsExpanded);
            Assert.DoesNotContain(previous.Rows, row => row is ToolRowViewModel);

            var user = Assert.IsType<UserMessageViewModel>(previous.Rows[0]);
            var tool = Assert.Single(previous.Card.Blocks.OfType<TurnToolGroupViewModel>().SelectMany(group => group.Tools));
            _ = user.Images[0].Thumbnail;
            await user.Images[0].Decoding!;
            _ = tool.Images[0].Thumbnail;
            await tool.Images[0].Decoding!;
            Assert.Equal(before + 2, ImageThumbnailViewModel.LiveDecodedCount);

            transcript.Clear();

            Assert.Equal(before, ImageThumbnailViewModel.LiveDecodedCount);
        }
        finally
        {
            ImageThumbnailViewModel.Codec = codec;
        }
    });

    /// <summary>
    /// The path cache drops one answer when it is full. Dropping all of them also "fits", but the next hover then pays for every
    /// disk probe the session had already made — the entry the user is asking about included.
    /// </summary>
    [Fact]
    public Task A_full_path_cache_drops_one_answer_instead_of_all_of_them() => SharedUi.RunAsync(() =>
    {
        LinkLauncher.ResetForTests();
        var origin = new Border();
        for (var index = 0; index < LinkLauncher.CacheLimit; index++)
        {
            LinkLauncher.ExistsCached(origin, $"absent-{index}.txt");
        }

        Assert.Equal(LinkLauncher.CacheLimit, LinkLauncher.CachedCount);

        LinkLauncher.ExistsCached(origin, $"absent-{LinkLauncher.CacheLimit}.txt");

        Assert.Equal(LinkLauncher.CacheLimit, LinkLauncher.CachedCount);
        LinkLauncher.ResetForTests();
        return Task.CompletedTask;
    });

    /// <summary>
    /// Closing a tab is the path a user actually hits: the session's own `Dispose` has to release what its transcript decoded,
    /// not only `Transcript.Clear()` (which has no production caller). The wiring is easy to lose — it disappeared once while
    /// another change rewrote the same method — so it is asserted at the session level, not through the transcript.
    /// </summary>
    [Fact]
    public Task Disposing_a_session_releases_the_thumbnails_its_transcript_decoded() => SharedUi.RunAsync(async () =>
    {
        var codec = ImageThumbnailViewModel.Codec;
        ImageThumbnailViewModel.Codec = new TestCodec();
        var directory = TempDirectories.Create("forge-retention-session-");
        try
        {
            var before = ImageThumbnailViewModel.LiveDecodedCount;
            var session = await SessionAsync(directory);
            try
            {
                session.Transcript.AddUserMessage("look", DateTimeOffset.UnixEpoch, [new ImageBlock("image/png", OnePixelPng)]);
                var message = session.Transcript.Rounds
                    .SelectMany(round => round.Rows)
                    .OfType<UserMessageViewModel>()
                    .Single();
                var image = Assert.Single(message.Images);
                _ = image.Thumbnail;
                await image.Decoding!;
                Assert.Equal(before + 1, ImageThumbnailViewModel.LiveDecodedCount);

                session.Dispose();

                Assert.Equal(before, ImageThumbnailViewModel.LiveDecodedCount);
            }
            finally
            {
                session.Dispose();
            }
        }
        finally
        {
            ImageThumbnailViewModel.Codec = codec;
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    });

    /// <summary>
    /// A sub-agent's transcript outlives its tab (a retired row can be resumed), so its pictures are released where the row's
    /// resources end — `SubAgentViewModel.Dispose`, which the session calls for every live and finished child when it closes.
    /// </summary>
    [Fact]
    public Task Disposing_a_sub_agent_releases_the_pictures_its_transcript_decoded() => SharedUi.RunAsync(async () =>
    {
        var codec = ImageThumbnailViewModel.Codec;
        ImageThumbnailViewModel.Codec = new TestCodec();
        try
        {
            var before = ImageThumbnailViewModel.LiveDecodedCount;
            var agent = new SubAgentViewModel("root", "agent-1", "child-1", "explore", "read the log", "test-model", stopRequested: null);
            agent.Transcript.AddUserMessage("look", DateTimeOffset.UnixEpoch, [new ImageBlock("image/png", OnePixelPng)]);
            var message = Assert.IsType<UserMessageViewModel>(agent.Transcript.Rounds[0].Rows[0]);
            var image = Assert.Single(message.Images);
            _ = image.Thumbnail;
            await image.Decoding!;
            Assert.Equal(before + 1, ImageThumbnailViewModel.LiveDecodedCount);

            agent.Dispose();

            Assert.Equal(before, ImageThumbnailViewModel.LiveDecodedCount);
        }
        finally
        {
            ImageThumbnailViewModel.Codec = codec;
        }
    });

    /// <summary>A session whose runtime runs no turn: the transcript it owns is the whole subject.</summary>
    private static async Task<SessionWorkspaceViewModel> SessionAsync(string directory)
    {
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "retention"), CancellationToken.None);
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: static _ => throw new InvalidOperationException("no turn is run here"),
                HostClient: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        using var http = new HttpClient();
        return new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store: TempDirectories.Sessions(directory),
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));
    }

    private static async Task DrainAsync()
    {
        for (var pass = 0; pass < 64; pass++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Yield();
        }
    }

    /// <summary>Decodes through Avalonia's own reader, the way the production codec does, without its size bound.</summary>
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
}

/// <summary>
/// The two retention fixes that need no UI thread: a completion item's cancellation sources and the approval title directory.
/// </summary>
public sealed class RetentionWithoutUiTests
{
    /// <summary>
    /// A dismissed popup item used to keep its cancellation root (and its prefetch's linked one) until the GC ran, with the
    /// <c>CancelAfter</c> timer that root carries still queued behind it.
    /// </summary>
    [Fact]
    public void A_completion_item_gives_its_cancellation_sources_back_when_it_is_done()
    {
        var document = new TextDocument("x");
        using var log = new EditorLspChangeLog(document);
        var item = new EditorLspCompletionItem(
            "label",
            "label",
            CompletionItemKind.Text,
            null,
            null,
            "sort",
            new EditorLspEdit(0, 0, "label"),
            [],
            new CompletionItem("label", CompletionItemKind.Text, null, null, null, null, null));
        var before = EditorLspCompletionData.LiveSourceCount;
        var data = new EditorLspCompletionData(item, 0, log, static () => { }, static (_, _) => Task.FromResult<EditorLspEdit[]?>(null));

        data.Prefetch();
        Assert.Equal(before + 2, EditorLspCompletionData.LiveSourceCount);

        data.Release();

        Assert.Equal(before, EditorLspCompletionData.LiveSourceCount);
    }

    /// <summary>
    /// Every session the process ever opened used to stay named in the approval directory. The newest titles are what a card can
    /// still ask for, so past its capacity the oldest registration falls back to the session id.
    /// </summary>
    [Fact]
    public void The_approval_directory_keeps_the_newest_titles_and_forgets_the_oldest()
    {
        var directory = new ApprovalSessionDirectory();
        var total = ApprovalSessionDirectory.Capacity + 200;
        for (var index = 0; index < total; index++)
        {
            directory.Register($"session-{index}", $"Title {index}");
        }

        Assert.Equal(ApprovalSessionDirectory.Capacity, directory.Count);
        Assert.Equal("session-0", directory.TitleOf("session-0"));
        Assert.Equal($"Title {total - 1}", directory.TitleOf($"session-{total - 1}"));
    }
}
