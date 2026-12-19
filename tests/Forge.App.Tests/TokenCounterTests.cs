using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The shared estimate matches OpenCode's <c>Token.estimate</c>: four UTF-16 characters per token for every script,
/// rounded to nearest, so CJK text and Latin text count alike and the value agrees with the compaction arithmetic.
/// </summary>
public class TokenCounterTests
{
    private readonly ApproximateTokenCounter counter = new();

    [Fact]
    public void Every_script_counts_four_utf16_characters_per_token_rounded_to_nearest()
    {
        Assert.Equal(40, counter.Count(new string('a', 160)));
        Assert.Equal(40, counter.Count(new string('中', 160)));
        Assert.Equal(40, counter.Count(new string('あ', 160)));
        Assert.Equal(40, counter.Count(new string('한', 160)));

        Assert.Equal(0, counter.Count(string.Empty));
        Assert.Equal(0, counter.Count("1"));
        Assert.Equal(1, counter.Count("12"));
        Assert.Equal(1, counter.Count("123"));
        Assert.Equal(1, counter.Count("1234"));
        Assert.Equal(1, counter.Count("12345"));
        Assert.Equal(2, counter.Count("123456"));
        Assert.Equal(1, counter.Count("abc中"));
    }

    [Fact]
    public void A_message_sums_its_blocks_without_a_wrapper_overhead_and_sizes_media_by_kind()
    {
        Assert.Equal(40, counter.Count([ChatMessage.User(new string('中', 160))]));
        Assert.Equal(40, counter.Count([ChatMessage.User(new string('a', 160))]));

        var mixed = new ChatMessage(
            MessageRole.User,
            [
                new TextBlock(new string('x', 40)),
                new ImageBlock("image/png", "AAAA"),
                new FileBlock("application/pdf", "AAAA"),
                new FileBlock("video/mp4", new string('a', 3_000_000)),
                new FileBlock("audio/mpeg", new string('a', 650_000)),
            ]);
        Assert.Equal(10 + 1_500 + 2_000 + 6_000 + 1_000, counter.Count([mixed]));
    }

    [Fact]
    public void A_tool_definition_is_counted_as_its_concatenated_length()
    {
        const string name = "中文_read";
        const string description = "读取文件内容，最多 1 MB。";
        const string schema = """{"type":"object"}""";
        var expected = counter.Count(string.Concat(name, description, schema));

        Assert.Equal(expected, ApproximateTokenCounter.Count(name, description, schema));
        Assert.Equal(
            new UsageSize(name.Length + description.Length + schema.Length, expected),
            UsageSize.OfTool(new ToolDefinition(name, description, schema)));
    }
}
