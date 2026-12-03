using Avalonia.Controls;
using Forge.App.Services;
using Forge.App.Views;
using Svg.Skia;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The control that draws a diagram owns a reference to its picture for as long as it shows it. Without that, the render
/// cache's eviction (now that it gives its own reference back) would dispose a picture a visible row is still drawing -
/// the diagram would silently disappear; and without the release on detach, a control kept by the row pool would hold
/// native memory for a diagram nobody sees.
/// </summary>
[Collection("forge-app-ui")]
public sealed class MermaidDiagramViewOwnershipTests
{
    [Fact]
    public Task The_view_keeps_the_picture_alive_while_it_shows_it() => SharedUi.RunAsync(() =>
    {
        var picture = Render();

        var view = new MermaidDiagramView();
        view.SetPicture(picture);   // the view's own reference
        picture.Release();          // the cache evicts the entry: the view's reference is now the only one

        Assert.True(picture.TryRetain(), "the picture under a visible diagram must stay alive");
        picture.Release();

        view.SetPicture(null);
        Assert.False(picture.TryRetain());
        return Task.CompletedTask;
    });

    [Fact]
    public Task Leaving_the_visual_tree_gives_the_picture_back() => SharedUi.RunAsync(() =>
    {
        var picture = Render();
        var view = new MermaidDiagramView { Width = 40, Height = 20 };
        var host = new Panel { Children = { view } };
        var window = new Window { Width = 200, Height = 120, Content = host };
        try
        {
            window.Show();
            SharedUi.Settle(window);
            view.SetPicture(picture);
            picture.Release();      // cache evicted; only the view holds it now

            host.Children.Remove(view);
            Assert.False(picture.TryRetain(), "a row that left the tree must not keep its diagram's native memory");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task A_picture_that_was_already_released_is_not_shown() => SharedUi.RunAsync(() =>
    {
        var picture = Render();
        picture.Release();          // cached, then evicted before the row attached: refs reach zero

        var view = new MermaidDiagramView();
        Assert.False(view.SetPicture(picture));

        Assert.Null(view.Picture);
        return Task.CompletedTask;
    });

    private static MermaidPicture Render()
    {
        var svg = SKSvg.CreateFromSvg(
            """<svg xmlns="http://www.w3.org/2000/svg" width="40" height="20"><rect width="40" height="20" fill="#123456"/></svg>""");
        return new MermaidPicture(svg);
    }
}
