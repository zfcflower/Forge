using Forge.App.Services;
using MermaidKinds = Mermaider.Models.DiagramTypes;
using Svg.Skia;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A Mermaid picture is reference counted, and every holder of a picture the render cache may evict has to own a
/// reference (forge-app "转录区" rendering): the cache gives its own back on eviction and on a theme purge, so a picture
/// nobody shows is released instead of waiting for a finalizer, while one still on screen stays drawable.
/// </summary>
public sealed class MermaidPictureOwnershipTests
{
    [Fact]
    public async Task Clearing_the_cache_releases_the_picture_it_held()
    {
        var service = new MermaidRenderService();
        var request = new MermaidRenderRequest(
            "graph TD\n  A --> B",
            MermaidPalette.Fallback,
            MermaidKinds.Flowchart,
            TimeSpan.FromSeconds(10));

        var rendered = await service.RenderAsync(request, TestContext.Current.CancellationToken);
        Assert.NotNull(rendered.Picture);
        var picture = rendered.Picture!;

        service.ClearCache();

        Assert.False(picture.TryRetain());
    }

    [Fact]
    public void Releasing_a_finished_entry_frees_its_picture()
    {
        var (result, picture) = Render();
        var entry = new Lazy<Task<MermaidRenderResult>>(() => Task.FromResult(result));
        _ = entry.Value;   // the cache got this far, so the entry owns a picture

        MermaidRenderService.Release(entry);

        Assert.False(picture.TryRetain());
    }

    [Fact]
    public void Releasing_an_entry_whose_render_is_still_running_releases_it_when_it_finishes()
    {
        // No RunContinuationsAsynchronously: ExecuteSynchronously in the release continuation then runs inline with SetResult,
        // so the assertion after it is deterministic.
        var source = new TaskCompletionSource<MermaidRenderResult>();
        var (result, picture) = Render();
        var entry = new Lazy<Task<MermaidRenderResult>>(() => source.Task);
        _ = entry.Value;

        MermaidRenderService.Release(entry);
        Assert.True(picture.TryRetain(), "the render had not finished, so its picture must still be alive");
        picture.Release();

        source.SetResult(result);
        Assert.False(picture.TryRetain());
    }

    [Fact]
    public void Releasing_an_entry_that_never_rendered_does_nothing()
    {
        var entry = new Lazy<Task<MermaidRenderResult>>(() => throw new InvalidOperationException("should not run"));

        MermaidRenderService.Release(entry);

        Assert.False(entry.IsValueCreated);
    }

    private static (MermaidRenderResult Result, MermaidPicture Picture) Render()
    {
        var svg = SKSvg.CreateFromSvg(
            """<svg xmlns="http://www.w3.org/2000/svg" width="40" height="20"><rect width="40" height="20" fill="#123456"/></svg>""");
        var picture = new MermaidPicture(svg);
        return (MermaidRenderResult.Rendered(picture), picture);
    }
}
