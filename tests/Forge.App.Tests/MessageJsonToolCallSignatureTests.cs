using Forge.Abstractions;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A tool call's provider signature survives the message log: Gemini's thought signature has to come back on the next
/// request exactly as it arrived, a row an older build wrote reads as "no signature", and a call without one keeps the
/// bytes it always had.
/// </summary>
public sealed class MessageJsonToolCallSignatureTests
{
    // forge-core-providers/R5
    [Fact]
    public void A_tool_call_signature_round_trips()
    {
        var message = Call(new ToolCallBlock("call_1", "read", """{"path":"a.cs"}""", "AY8Bx9K"));

        var json = MessageJson.Serialize(message);

        Assert.Contains("\"signature\":\"AY8Bx9K\"", json, StringComparison.Ordinal);
        var read = Assert.IsType<ToolCallBlock>(Assert.Single(MessageJson.Deserialize(json).Content));
        Assert.Equal("call_1", read.Id);
        Assert.Equal("read", read.Name);
        Assert.Equal("""{"path":"a.cs"}""", read.ArgumentsJson);
        Assert.Equal("AY8Bx9K", read.Signature);
    }

    [Fact]
    public void A_row_without_the_field_reads_as_no_signature()
    {
        var message = MessageJson.Deserialize(
            """{"role":"assistant","content":[{"type":"tool_call","id":"call_1","name":"read","arguments":"{}"}]}""");

        Assert.Equal(
            new ToolCallBlock("call_1", "read", "{}"),
            Assert.IsType<ToolCallBlock>(Assert.Single(message.Content)));
    }

    // forge-core-providers/R5
    [Fact]
    public void An_empty_signature_is_written_as_no_signature_and_reads_back_as_none()
    {
        var json = MessageJson.Serialize(Call(new ToolCallBlock("c1", "read", "{}") { Signature = "" }));

        Assert.DoesNotContain("signature", json, StringComparison.Ordinal);
        Assert.Null(Assert.IsType<ToolCallBlock>(Assert.Single(MessageJson.Deserialize(json).Content)).Signature);
    }

    [Fact]
    public void A_row_carrying_an_empty_signature_reads_as_no_signature()
    {
        var message = MessageJson.Deserialize(
            """{"role":"assistant","content":[{"type":"tool_call","id":"c1","name":"read","arguments":"{}","signature":""}]}""");

        Assert.Null(Assert.IsType<ToolCallBlock>(Assert.Single(message.Content)).Signature);
    }

    /// <summary>
    /// The receipt is an init property: a consumer compiled against the three-argument constructor and the three-value
    /// <c>Deconstruct</c> keeps working (forge-abstractions is the plugin SDK).
    /// </summary>
    [Fact]
    public void The_old_constructor_and_three_value_deconstruct_still_exist()
    {
        ToolCallBlock call = new("c1", "read", "{}") { Signature = "sig-1" };

        var (id, name, arguments) = call;

        Assert.Equal(("c1", "read", "{}"), (id, name, arguments));
        Assert.Equal("sig-1", call.Signature);
    }

    // forge-core-providers/R5
    [Fact]
    public void A_call_without_a_signature_serializes_to_the_old_bytes()
    {
        Assert.Equal(
            """{"role":"assistant","content":[{"type":"tool_call","id":"c1","name":"read","arguments":"{}"}]}""",
            MessageJson.Serialize(Call(new ToolCallBlock("c1", "read", "{}"))));
    }

    private static ChatMessage Call(ToolCallBlock call) => new(MessageRole.Assistant, [call]);
}