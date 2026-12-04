using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A long session's request body is written in chunks below the large object heap's threshold and sent chunk by chunk. What
/// reaches the server must still be the one document the adapter wrote, with a length the server can trust: a dropped or
/// repeated chunk, or a value larger than a chunk split wrong, is a request the server rejects or - worse - reads as a
/// different history. Small bodies fit one chunk, so only a body of several chunks guards the seams.
/// </summary>
[Collection(ProviderDegradationsCollection.Name)]
public sealed class ProviderBodyTests : IDisposable
{
    private readonly string id = "p-" + Guid.NewGuid().ToString("n");

    public void Dispose() => ProviderDegradations.Clear();

    private sealed class SocketHandler : HttpMessageHandler
    {
        public byte[] Sent { get; private set; } = [];

        public long? DeclaredLength { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // The way SocketsHttpHandler sends a body: the length from the headers first, then the content copied onto a stream.
            DeclaredLength = request.Content!.Headers.ContentLength;
            using var wire = new MemoryStream();
            await request.Content.CopyToAsync(wire, ct);
            Sent = wire.ToArray();
            return FakeSse.Ok(FakeSse.Body(
            [
                FakeSse.Frame("""{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""),
                FakeSse.Frame("""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}"""),
                FakeSse.Frame("""{"type":"message_stop"}"""),
            ]));
        }
    }

    [Fact]
    public async Task A_body_of_many_chunks_reaches_the_server_whole_and_with_its_true_length()
    {
        // ~1.5 MB of history in distinct messages, plus one value far larger than a chunk and full of characters that escape.
        var messages = new List<ChatMessage>();
        for (var i = 0; i < 300; i++)
        {
            var text = $"message {i}: " + new string((char)('a' + i % 26), 5_000);
            messages.Add(i % 2 == 0 ? ChatMessage.User(text) : ChatMessage.Assistant(text));
        }

        var huge = string.Concat(Enumerable.Repeat("line \"quoted\"\n\t", 40_000));
        messages.Add(ChatMessage.User(huge));
        var handler = new SocketHandler();
        var provider = new AnthropicProvider(new ProviderConfig(id, "anthropic", "https://gateway.example/v1", "k"), new HttpClient(handler));

        await foreach (var _ in provider.StreamAsync(new ChatRequest("sys", [], messages, new ModelSettings("claude-sonnet-5")), CancellationToken.None))
        {
        }

        Assert.Equal(handler.Sent.Length, handler.DeclaredLength);
        using var document = JsonDocument.Parse(handler.Sent);
        var texts = document.RootElement.GetProperty("messages").EnumerateArray()
            .SelectMany(message => message.GetProperty("content").EnumerateArray())
            .Select(block => block.GetProperty("text").GetString())
            .ToList();
        Assert.Equal(messages.Select(message => ((TextBlock)message.Content[0]).Text), texts);
    }
}
