using Forge.Abstractions;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

public sealed class MessageJsonMediaTests
{
    [Fact]
    public void Image_names_and_tool_result_files_round_trip()
    {
        var message = new ChatMessage(
            MessageRole.Tool,
            [
                new ToolResultBlock(
                    "c1",
                    [
                        new TextBlock("tool text"),
                        new ImageBlock("image/png", "AAAA") { Name = "shot.png" },
                        new FileBlock("application/pdf", "BBBB", "report.pdf"),
                    ]),
            ]);
        var user = new ChatMessage(MessageRole.User, [new ImageBlock("image/jpeg", "CCCC") { Name = "photo.jpg" }]);

        var toolJson = MessageJson.Serialize(message);
        var userJson = MessageJson.Serialize(user);

        Assert.Contains("\"name\":\"shot.png\"", toolJson, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"report.pdf\"", toolJson, StringComparison.Ordinal);
        var restored = MessageJson.Deserialize(toolJson);
        var result = Assert.IsType<ToolResultBlock>(Assert.Single(restored.Content));
        var image = Assert.IsType<ImageBlock>(result.Blocks[1]);
        var file = Assert.IsType<FileBlock>(result.Blocks[2]);
        Assert.Equal("shot.png", image.Name);
        Assert.Equal("report.pdf", file.Name);
        Assert.Equal(new FileBlock("application/pdf", "BBBB", "report.pdf"), file);
        Assert.Equal("c1", result.CallId);
        Assert.Equal(3, result.Blocks.Count);
        Assert.Contains("\"name\":\"photo.jpg\"", userJson, StringComparison.Ordinal);
        Assert.Equal(user.Content[0], Assert.Single(MessageJson.Deserialize(userJson).Content));
    }

    [Fact]
    public void External_media_references_round_trip_without_inline_data()
    {
        var imageRef = new MediaRef("a1b2c3", 12);
        var fileRef = new MediaRef("d4e5f6", 34);
        var message = new ChatMessage(
            MessageRole.Tool,
            [
                new ToolResultBlock(
                    "c1",
                    [
                        new ImageBlock("image/png", string.Empty) { Name = "shot.png", Media = imageRef },
                        new FileBlock("application/pdf", string.Empty, "report.pdf") { Media = fileRef },
                    ]),
            ]);

        var json = MessageJson.Serialize(message);
        Assert.Contains("\"media_id\":\"a1b2c3\"", json, StringComparison.Ordinal);
        Assert.Contains("\"media_size\":12", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"data\"", json, StringComparison.Ordinal);

        var restored = MessageJson.Deserialize(json);
        var result = Assert.IsType<ToolResultBlock>(Assert.Single(restored.Content));
        Assert.Equal(imageRef, Assert.IsType<ImageBlock>(result.Blocks[0]).Media);
        Assert.Equal(string.Empty, Assert.IsType<ImageBlock>(result.Blocks[0]).Data);
        Assert.Equal(fileRef, Assert.IsType<FileBlock>(result.Blocks[1]).Media);
        Assert.Equal(string.Empty, Assert.IsType<FileBlock>(result.Blocks[1]).Data);
        Assert.Equal(json, MessageJson.Serialize(restored));
    }
}
