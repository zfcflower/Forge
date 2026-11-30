using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The attachments waiting in the composer are previewable, not only removable: the whole tile opens the attachment through
/// the very opener a sent message uses — an image or a text file in FORGE's own preview, a PDF, an audio track or a video in
/// the system's application — while the remove button stays a control of its own, because "open" and "drop" must never be
/// one target.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ComposerAttachmentTests : IDisposable
{
    /// <summary>A one-pixel PNG: enough for the image attachment and small enough to inline.</summary>
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly string directory = TempDirectories.Create("forge-composer-attachment-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_waiting_attachment_is_a_tile_that_opens_it_and_a_separate_button_that_drops_it() => SharedUi.RunAsync(async () =>
    {
        var edited = new List<string>();
        var opened = new List<string>();
        var editor = EditorFileOpener.Handler;
        var system = SystemFileOpener.Handler;
        EditorFileOpener.Handler = edited.Add;
        SystemFileOpener.Handler = opened.Add;
        try
        {
            var session = await SessionAsync();
            var image = new ImageBlock("image/png", Convert.ToBase64String(Png));
            var pdf = new FileBlock("application/pdf", Convert.ToBase64String("%PDF-1.4 the report"u8), "quarterly.pdf");
            var notes = TextAttachment.Create("notes.md", "# the attached heading");
            session.Composer.RestoreAttachments([image, pdf, notes]);

            var view = new SessionView { DataContext = session };
            var window = new Window { Width = 900, Height = 640, Content = view };
            window.Show();
            SharedUi.Settle(window);

            // The picture's tile and the two chips' tiles all carry their own attachment's click.
            var imageTile = Assert.Single(Tiles(view, "composer-attachment-open"));
            Assert.Same(session.Composer.Attachments[0].OpenCommand, imageTile.Command);
            Assert.Equal(AttachmentStrings.SessionAttachmentsOpenImage, AutomationProperties.GetName(imageTile));

            var fileTiles = Tiles(view, "composer-file-open");
            Assert.Equal(
                [session.Composer.Files[0].OpenCommand, session.Composer.Files[1].OpenCommand],
                fileTiles.Select(static tile => tile.Command));
            Assert.All(fileTiles, tile => Assert.Equal(AttachmentStrings.SessionAttachmentsOpen, AutomationProperties.GetName(tile)));

            // Removing is its own button beside the tile, never a button inside the one that opens the file.
            var removals = view.GetVisualDescendants()
                .OfType<Button>()
                .Where(button => AutomationProperties.GetAutomationId(button) is "composer-file-remove" or "composer-attachment-remove")
                .ToArray();
            Assert.Equal(3, removals.Length);
            Assert.All(removals, removal => Assert.DoesNotContain(
                removal.GetVisualAncestors().OfType<Button>(),
                button => button.Classes.Contains("attachment-tile")));

            // Clicking a chip's tile files it the way a sent attachment is filed: the PDF to the system, the text to the editor.
            await AttachmentOpener.OpenAsync(session.Composer.Files[0]);
            Assert.Empty(edited);
            Assert.EndsWith("-quarterly.pdf", Assert.Single(opened), StringComparison.Ordinal);

            await AttachmentOpener.OpenAsync(session.Composer.Files[1]);
            Assert.EndsWith("-notes.md", Assert.Single(edited), StringComparison.Ordinal);
            Assert.Single(opened);

            session.Dispose();
            window.Close();
        }
        finally
        {
            EditorFileOpener.Handler = editor;
            SystemFileOpener.Handler = system;
        }
    });

    private static Button[] Tiles(Visual view, string automationId) => view.GetVisualDescendants()
        .OfType<Button>()
        .Where(button => AutomationProperties.GetAutomationId(button) == automationId)
        .ToArray();

    [Fact]
    public Task A_queued_message_draws_its_attachments_as_tiles_that_open_them() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        var image = new ImageBlock("image/png", Convert.ToBase64String(Png));
        var pdf = new FileBlock("application/pdf", Convert.ToBase64String("%PDF-1.4 the report"u8), "quarterly.pdf");

        // The carried-composer path is how a queued message reaches a live view ("continue"), so the chip under test is the
        // one the product builds.
        session.RestoreComposerState(new ComposerCarry(
            string.Empty,
            [new ComposerPrompt("have a look at these", [image, pdf])],
            []));

        var view = new SessionView { DataContext = session };
        var window = new Window { Width = 900, Height = 640, Content = view };
        window.Show();
        SharedUi.Settle(window);

        var queued = Assert.Single(session.Queued);
        Assert.True(queued.HasImages);
        Assert.True(queued.HasFiles);

        // The count that used to be one line of text is now the attachments themselves, each tile carrying its own click.
        var tiles = Tiles(view, "composer-queued-attachment-open");
        Assert.Equal(2, tiles.Length);
        Assert.Same(queued.Images[0].OpenCommand, tiles[0].Command);
        Assert.Equal(AttachmentStrings.SessionAttachmentsOpenImage, AutomationProperties.GetName(tiles[0]));
        Assert.Same(queued.Files[0].OpenCommand, tiles[1].Command);
        Assert.Equal(AttachmentStrings.SessionAttachmentsOpen, AutomationProperties.GetName(tiles[1]));

        // Taking the message back is the chip's own button, beside the tiles rather than inside one of them.
        var withdraw = Assert.Single(Tiles(view, "composer-chip-withdraw"));
        Assert.Same(queued.WithdrawCommand, withdraw.Command);
        Assert.DoesNotContain(withdraw.GetVisualAncestors().OfType<Button>(), button => button.Classes.Contains("attachment-tile"));

        session.Dispose();
        window.Close();
    });

    private async Task<SessionWorkspaceViewModel> SessionAsync()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "attachments"), CancellationToken.None);
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                // Nothing sends here: the composer's attachment strip is the whole subject.
                ProviderFactory: static _ => throw new InvalidOperationException("no turn is run here"),
                HostClient: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        return new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store: TempDirectories.Sessions(directory),
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));
    }
}
