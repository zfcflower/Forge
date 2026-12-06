using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.App.Review;
using Forge.App.ViewModels;
using Forge.App.ViewModels.Preview;
using Forge.App.Views.Preview;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The region comment a person actually writes, from the surface to the row the review store holds: the composer opens on the
/// selection, the card closes when the selection is dropped, and what lands in <c>review_comments</c> carries a workspace-relative
/// path (so it joins the file's own group, fingerprint and review chat) and the hash of the bytes that were on disk at the moment
/// the selection was made.
/// <para>This is the path round 3 of the external review found broken in a way the build could not see: a binding compiled against
/// the wrong data context, and a card declared under the cells that were drawn over it.</para>
/// </summary>
[Collection("forge-app-ui")]
public sealed class RegionCommentTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-region-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(root);
    }

    private static (ReviewServices Services, ReviewOwner Owner) Services(ReviewStore store, string workspace) =>
        (new ReviewServices(store, static (_, _, _) => true, static () => { }), new ReviewOwner(workspace, "s1"));

    [Fact]
    public Task The_composer_opens_on_a_table_selection_and_the_comment_lands_relative() => SharedUi.RunAsync(() =>
    {
        var workspace = Path.Combine(root, "repo");
        Directory.CreateDirectory(workspace);
        var file = Path.Combine(workspace, "data.csv");
        File.WriteAllText(file, "a,b\n1,2\n");

        var store = new ReviewStore(Path.Combine(root, "reviews"));
        var (services, owner) = Services(store, workspace);
        var preview = TableFilePreviewViewModel.Build(file, new FileInfo(file).Length, 100, ',', 8);
        preview.ConfigureRegionReview(services, owner);
        Assert.True(preview.CanCommentOnRegion);

        var view = new TablePreviewView { DataContext = preview };
        var window = new Window { Width = 900, Height = 600, Content = view };
        window.Show();
        SharedUi.Settle(window);

        var card = window.GetVisualDescendants().OfType<RegionCommentView>().Single();
        Assert.False(card.IsVisible);

        preview.RegionReview.SelectTableBlock(0, 0, 1, 1);
        SharedUi.Settle(window);
        Assert.True(card.IsVisible);
        Assert.Same(preview.RegionReview, card.DataContext);

        preview.RegionReview.Body = "the second column is swapped";
        Assert.True(preview.RegionReview.WriteAsync(send: false, CancellationToken.None).GetAwaiter().GetResult());
        SharedUi.Settle(window);

        // A written selection closes the card again.
        Assert.False(card.IsVisible);
        window.Close();

        var stored = store.QueryAsync(new ReviewQuery { WorkspacePath = workspace, SessionId = "s1", Limit = 10 })
            .GetAwaiter().GetResult();
        var comment = Assert.Single(stored);
        Assert.Equal("data.csv", comment.FilePath);
        Assert.True(comment.IsRegion);
        Assert.Equal(0, comment.NewLineStart);
        Assert.Equal(ReviewRegionKind.Table, comment.Region!.Kind);
        // The anchor is the bytes on disk when the selection was made, which is what makes "outdated" mean something later.
        Assert.Equal(FilePreviewViewModel.ContentHashOf(file), comment.Region.ContentHash);
        Assert.False(comment.Region.IsOutdatedAgainst(FilePreviewViewModel.ContentHashOf(file)));
        return Task.CompletedTask;
    });

    [Fact]
    public Task Dropping_a_selection_closes_the_composer() => SharedUi.RunAsync(() =>
    {
        var workspace = Path.Combine(root, "repo");
        Directory.CreateDirectory(workspace);
        var file = Path.Combine(workspace, "notes.ipynb");
        File.WriteAllText(file, """{"cells":[],"nbformat":4,"nbformat_minor":5,"metadata":{}}""");

        var store = new ReviewStore(Path.Combine(root, "reviews"));
        var (services, owner) = Services(store, workspace);
        var preview = NotebookFilePreviewViewModel.Build(file, new FileInfo(file).Length, 1000, decoder: null);
        preview.ConfigureRegionReview(services, owner);

        var view = new NotebookPreviewView { DataContext = preview };
        var window = new Window { Width = 900, Height = 600, Content = view };
        window.Show();
        SharedUi.Settle(window);

        var card = window.GetVisualDescendants().OfType<RegionCommentView>().Single();
        preview.RegionReview.SelectNotebookCell(0);
        SharedUi.Settle(window);
        Assert.True(card.IsVisible);

        // Cancel is the surface's own decision; the card must follow it, or it stays over the file with dead buttons.
        preview.RegionReview.Discard();
        SharedUi.Settle(window);
        Assert.False(card.IsVisible);

        window.Close();
        return Task.CompletedTask;
    });
}
