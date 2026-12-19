using Forge.Abstractions;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Media names and tool-result files survive the message log: recent text names an attachment by its MIME type and name,
/// and tool results may carry file blocks like OpenCode's tool content items.
/// </summary>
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
        Assert.Equal(result, Assert.Single(restored.Content));
        Assert.Contains("\"name\":\"photo.jpg\"", userJson, StringComparison.Ordinal);
        Assert.Equal(user.Content[0], Assert.Single(MessageJson.Deserialize(userJson).Content));
    }
}
