using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using AvaloniaEdit.Document;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Changes;
using Forge.App.Changes.Markdown;
using Forge.App.Editing;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Storage;
using Forge.Editor.Lsp;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a closed tab, a cleared transcript or a dismissed popup must stop holding. Each test names the object that used to
/// stay rooted — a card that kept calling itself selected, a decoded thumbnail, an approval title, a hover answer — and reads
/// it through state the product already exposes for its own use (the flag the copy command reads, the preview a row shows, the
/// title a card resolves). A counter would be smaller to write, but it would also be production code that exists only for this
/// file.
/// </summary>
[Collection("forge-app-ui")]
public sealed class RetentionTests
{
    /// <summary>The path cache holds fewer answers than this, so a probe of this length always evicts its own oldest one.</summary>
    private const int PathCacheProbe = 600;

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
        Assert.True(card.HasSelection);

        window.Content = null;
        SharedUi.Settle(window);

        // The card that left must stop calling itself selected: the selection it kept also pins the blocks it collected and,
        // through their data context, the closed transcript.
        Assert.False(card.HasSelection);
        window.Close();
        return Task.CompletedTask;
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
            var transcript = new TranscriptViewModel(collapseOlderTurns: false);
            transcript.AddUserMessage("look", DateTimeOffset.UnixEpoch, [new ImageBlock("image/png", OnePixelPng)]);
            var message = Assert.IsType<UserMessageViewModel>(transcript.Rounds[0].Rows[0]);
            var image = Assert.Single(message.Images);

            _ = image.Thumbnail;
            await image.Decoding!;
            Assert.NotNull(image.Thumbnail);

            transcript.Clear();

            Assert.Null(image.Thumbnail);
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
            var tool = Assert.Single(previous.Card.Blocks
                .OfType<TurnBarViewModel>()
                .SelectMany(bar => bar.Steps)
                .Select(step => step.Tool)
                .OfType<ToolRowViewModel>());
            _ = user.Images[0].Thumbnail;
            await user.Images[0].Decoding!;
            _ = tool.Images[0].Thumbnail;
            await tool.Images[0].Decoding!;
            Assert.NotNull(tool.Images[0].Thumbnail);

            transcript.Clear();

            Assert.Null(user.Images[0].Thumbnail);
            Assert.Null(tool.Images[0].Thumbnail);
        }
        finally
        {
            ImageThumbnailViewModel.Codec = codec;
        }
    });

    /// <summary>
    /// The path cache drops one answer when it is full. Dropping all of them also "fits", but the next hover then pays for every
    /// disk probe the session had already made — the entry the user is asking about included. Both halves are read off the
    /// answers: a path that appeared on disk is remembered as absent until its entry is the one evicted, and the newest answer
    /// is still served from the cache.
    /// </summary>
    [Fact]
    public Task A_full_path_cache_drops_one_answer_instead_of_all_of_them() => SharedUi.RunAsync(async () =>
    {
        var folder = Directory.CreateTempSubdirectory("forge-retention-paths-");
        try
        {
            var origin = new Border();
            var paths = new List<string>(PathCacheProbe);
            for (var index = 0; index < PathCacheProbe; index++)
            {
                var path = Path.Combine(folder.FullName, $"absent-{index}.txt");
                Assert.False(LinkLauncher.ExistsCached(origin, path));
                paths.Add(path);
            }

            // The probe is longer than the cache, so the first of its own answers is behind the bound and the last is not.
            var evicted = paths[0];
            var retained = paths[^1];
            await File.WriteAllTextAsync(evicted, "it exists now");
            await File.WriteAllTextAsync(retained, "it exists now");

            Assert.True(LinkLauncher.ExistsCached(origin, evicted));
            Assert.False(LinkLauncher.ExistsCached(origin, retained));
        }
        finally
        {
            folder.Delete(true);
        }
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
                Assert.NotNull(image.Thumbnail);

                session.Dispose();

                Assert.Null(image.Thumbnail);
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
            var agent = new SubAgentViewModel("root", "agent-1", "child-1", "explore", "read the log", "test-model", stopRequested: null);
            agent.Transcript.AddUserMessage("look", DateTimeOffset.UnixEpoch, [new ImageBlock("image/png", OnePixelPng)]);
            var message = Assert.IsType<UserMessageViewModel>(agent.Transcript.Rounds[0].Rows[0]);
            var image = Assert.Single(message.Images);
            _ = image.Thumbnail;
            await image.Decoding!;
            Assert.NotNull(image.Thumbnail);

            agent.Dispose();

            Assert.Null(image.Thumbnail);
        }
        finally
        {
            ImageThumbnailViewModel.Codec = codec;
        }
    });

    /// <summary>
    /// The file panel keeps living in the shell, so a view taken off the window must drop its subscription or the whole file
    /// tree stays reachable through the long-lived panel.
    /// </summary>
    [Fact]
    public Task A_files_view_taken_off_the_window_is_collected_while_its_panel_lives() => SharedUi.RunAsync(() =>
    {
        using var panel = new FilesPanelViewModel(new GitCli(), _ => { }, _ => { }, _ => { });
        var window = new Window { Width = 460, Height = 560 };
        window.Show();
        try
        {
            var viewRef = MountAndRemoveFilesView(window, panel);
            CollectUnreferenced();

            Assert.False(viewRef.IsAlive, "the files view stayed reachable after leaving the window");
            GC.KeepAlive(panel);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference MountAndRemoveFilesView(Window window, FilesPanelViewModel panel)
    {
        var view = new FilesToolView { DataContext = panel };
        window.Content = view;
        SharedUi.Settle(window);
        Assert.NotEmpty(view.GetVisualDescendants());
        window.Content = null;
        SharedUi.Settle(window);
        return new WeakReference(view);
    }

    /// <summary>
    /// The project tree belongs to the shell, not the view. A view taken off the window must stop listening to
    /// <c>ActiveRowChanged</c>, or the next panel instance is not the only project tree control tree kept alive.
    /// </summary>
    [Fact]
    public Task A_project_view_taken_off_the_window_is_collected_while_its_tree_lives() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-retention-tree-");
        var window = new Window { Width = 336, Height = 320 };
        ProjectTreeViewModel? tree = null;
        window.Show();
        try
        {
            tree = await ProjectTreeHarness.CreateAsync(root, []);
            var viewRef = MountAndRemoveProjectView(window, tree);
            CollectUnreferenced();

            Assert.False(viewRef.IsAlive, "the project view stayed reachable after leaving the window");
            GC.KeepAlive(tree);
        }
        finally
        {
            window.Close();
            tree?.Dispose();
            TempDirectories.Delete(root);
        }
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference MountAndRemoveProjectView(Window window, ProjectTreeViewModel tree)
    {
        var view = new ProjectView { DataContext = tree };
        window.Content = view;
        SharedUi.Settle(window);
        window.Content = null;
        SharedUi.Settle(window);
        return new WeakReference(view);
    }

    /// <summary>
    /// A Markdown tab shows one branch at a time: the preview is the only branch in the visual tree in preview mode, the editor
    /// is the only one in source mode, and the bridge/LSP plus the preview's rendered blocks are released when source replaces
    /// preview (and again when preview comes back, keeping the tree the same size).
    /// </summary>
    [Fact]
    public Task A_markdown_tab_keeps_only_the_active_branch_and_releases_the_other() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-retention-markdown-");
        var window = new Window { Width = 800, Height = 600 };
        FileDocumentViewModel? model = null;
        window.Show();
        try
        {
            var path = Path.Combine(root, "notes.md");
            await File.WriteAllTextAsync(path, "# Title\n\nA **bold** paragraph and `code`.\n\n```csharp\nvar x = 1;\n```");
            model = FileDocumentViewModel.Create();
            await model.LoadAsync(path, CancellationToken.None, discardEdits: true);
            Assert.True(model.IsMarkdownPreview);

            var view = new FileDocumentView { DataContext = model };
            window.Content = view;
            SharedUi.Settle(window);

            Assert.NotEmpty(view.GetVisualDescendants().OfType<MarkdownTextView>());
            Assert.DoesNotContain(view.GetVisualDescendants(), static visual => visual is AvaloniaEdit.TextEditor);
            Assert.Null(view.Folding);
            var previewVisuals = view.GetVisualDescendants().Count();
            var blockRefs = CaptureMarkdownBlocks(view);

            model.ToggleMarkdownPreviewCommand.Execute(null);
            SharedUi.Settle(window);

            Assert.Contains(view.GetVisualDescendants(), static visual => visual is AvaloniaEdit.TextEditor);
            Assert.Empty(view.GetVisualDescendants().OfType<MarkdownTextView>());
            Assert.NotNull(view.Folding);
            CollectUnreferenced();
            Assert.All(blockRefs, block => Assert.False(block.IsAlive, "the hidden markdown preview kept a rendered block"));

            model.ToggleMarkdownPreviewCommand.Execute(null);
            SharedUi.Settle(window);

            Assert.Null(view.Folding);
            Assert.DoesNotContain(view.GetVisualDescendants(), static visual => visual is AvaloniaEdit.TextEditor);
            Assert.NotEmpty(view.GetVisualDescendants().OfType<MarkdownTextView>());
            Assert.Equal(previewVisuals, view.GetVisualDescendants().Count());
        }
        finally
        {
            window.Content = null;
            window.Close();
            if (model is not null)
            {
                await model.ReleaseDocumentAsync();
            }

            TempDirectories.Delete(root);
        }
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> CaptureMarkdownBlocks(FileDocumentView view)
    {
        var blocks = view.GetVisualDescendants()
            .Where(static visual => visual is MarkdownTextBlock or MarkdownCodeBlock)
            .Select(static visual => new WeakReference(visual))
            .ToList();
        Assert.NotEmpty(blocks);
        return blocks;
    }

    /// <summary>
    /// The diff file header listens to its file item only while attached; the item outlives the view in the changes document,
    /// so a detached header must stop being rooted through that subscription.
    /// </summary>
    [Fact]
    public Task A_diff_file_header_taken_off_the_window_stops_listening_to_its_file() => SharedUi.RunAsync(() =>
    {
        var item = new FileDiffViewModel(new FileDiff("a.cs", "a.cs", FileDiffStatus.Modified, false, []));
        var window = new Window { Width = 420, Height = 120 };
        window.Show();
        try
        {
            var viewRef = MountAndRemoveDiffHeader(window, item);
            CollectUnreferenced();

            Assert.False(viewRef.IsAlive, "the diff file header stayed reachable through its file item");
            GC.KeepAlive(item);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference MountAndRemoveDiffHeader(Window window, FileDiffViewModel item)
    {
        var header = new DiffFileHeader { DataContext = item };
        window.Content = header;
        SharedUi.Settle(window);
        window.Content = null;
        SharedUi.Settle(window);
        return new WeakReference(header);
    }

    private static void CollectUnreferenced()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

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

/// <summary>The one retention fix that needs no UI thread: the approval title directory.</summary>
public sealed class RetentionWithoutUiTests
{
    /// <summary>
    /// Every session the process ever opened used to stay named in the approval directory. The newest titles are what a card can
    /// still ask for, so past its capacity the oldest registration falls back to the session id — and only the oldest: the entry
    /// at the edge of the window still knows its title.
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

        var oldestKept = total - ApprovalSessionDirectory.Capacity;
        Assert.Equal($"session-{oldestKept - 1}", directory.TitleOf($"session-{oldestKept - 1}"));
        Assert.Equal($"Title {oldestKept}", directory.TitleOf($"session-{oldestKept}"));
        Assert.Equal($"Title {total - 1}", directory.TitleOf($"session-{total - 1}"));
    }
}
