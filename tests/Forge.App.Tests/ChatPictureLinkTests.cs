using Forge.App.Services;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A chat reply can point at anything with image syntax: a path that no longer exists, a scheme this app does not open
/// (`tauri://…`, `data:`), an anchor. <see cref="LinkTarget.Classify"/> answers <see cref="LinkTargetKind.None"/> for all of
/// them and <see cref="LinkTarget.None"/> is <c>default</c>, so its location is null. Loading one of those used to read the
/// null as a path and fault inside the fire-and-forget load the picture tile starts, which left the tile on its alt text with
/// nothing logged. Nothing to load is a normal answer, not a failure.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ChatPictureLinkTests
{
    [Theory]
    [InlineData("missing-picture.png")]
    [InlineData("tauri://localhost/logo.png")]
    [InlineData("#figure-1")]
    [InlineData("")]
    public Task A_link_that_classifies_to_nothing_loads_no_picture(string url) => SharedUi.RunAsync(async () =>
    {
        ChatPictures.ResetForTests();
        try
        {
            Assert.Equal(LinkTargetKind.None, LinkTarget.Classify(url, null).Kind);

            var picture = await ChatPictures.AcquireAsync(url, null);

            Assert.Null(picture);
            Assert.Equal(0, ChatPictures.CacheCount);
            Assert.Equal(0, ChatPictures.OrderCount);
        }
        finally
        {
            ChatPictures.ResetForTests();
        }
    });
}