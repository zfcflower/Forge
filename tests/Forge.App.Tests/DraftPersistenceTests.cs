using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// An unsent composer draft survives a restart through <c>ui_state</c>: the text and its attachments come back when the
/// same session tab is built again, while a cleared composer removes the stored row.
/// </summary>
[Collection("forge-app-ui")]
public sealed class DraftPersistenceTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly string directory = TempDirectories.Create("forge-draft-persistence-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_draft_with_attachments_round_trips_through_ui_state_and_empty_clears_it() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Sessions(directory);
        var uiState = TempDirectories.Own(directory, new SqliteUiStateStore(directory));
        var root = await store.CreateAsync(new SessionCreate(directory, "draft persistence"), CancellationToken.None);
        var key = "draft:" + root.Id;
        var image = new ImageBlock("image/png", Convert.ToBase64String(Png)) { Name = "shot.png" };
        var file = new FileBlock("application/pdf", Convert.ToBase64String("%PDF-1.4 draft"u8), "spec.pdf");

        UiStateEntry stored;
        using (var runtime = Runtime(root, store))
        using (var writer = Workspace(root, runtime, store, uiState))
        {
            writer.Draft = "half-written prompt";
            writer.Composer.RestoreAttachments([image, file]);
            await writer.FlushDraftAsync();
            stored = Assert.IsType<UiStateEntry>(await uiState.GetAsync(key, CancellationToken.None));
        }

        Assert.Equal(1, stored.Version);

        using var reopenedRuntime = Runtime(root, store);
        using var reopened = Workspace(root, reopenedRuntime, store, uiState);
        await reopened.LoadHistoryAsync(CancellationToken.None);
        Assert.Equal("half-written prompt", reopened.Draft);
        Assert.Equal(image, Assert.Single(reopened.Composer.Attachments).Block);
        Assert.Equal(file, Assert.Single(reopened.Composer.Files).Block);

        reopened.Draft = string.Empty;
        Assert.Equal(2, reopened.Composer.TakeAttachments().Count);
        await reopened.FlushDraftAsync();
        Assert.Null(await uiState.GetAsync(key, CancellationToken.None));
    });

    [Fact]
    public Task A_carried_draft_wins_over_the_stored_one() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Sessions(directory);
        var uiState = TempDirectories.Own(directory, new SqliteUiStateStore(directory));
        var root = await store.CreateAsync(new SessionCreate(directory, "draft carry"), CancellationToken.None);
        await uiState.PutAsync("draft:" + root.Id, 1, """{"text":"stored"}""", CancellationToken.None);

        using var runtime = Runtime(root, store);
        using var session = Workspace(root, runtime, store, uiState);
        session.RestoreComposerState(("carried", Array.Empty<string>()));
        await session.LoadHistoryAsync(CancellationToken.None);

        Assert.Equal("carried", session.Draft);
    });

    private SessionRuntime Runtime(SessionInfo session, SqliteSessionStore store) =>
        new(
            new AgentRuntimeServices(
                ProviderFactory: static _ => throw new InvalidOperationException("no turn is run here"),
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            session);

    private SessionWorkspaceViewModel Workspace(
        SessionInfo session, SessionRuntime runtime, SqliteSessionStore store, IUiStateStore uiState) =>
        new(
            session,
            runtime,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http),
            uiState: uiState);
}
