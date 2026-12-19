using System.IO.Compression;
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

    private sealed class SocketHandler(Func<HttpResponseMessage>? response = null) : HttpMessageHandler
    {
        public byte[] Sent { get; private set; } = [];

        public long? DeclaredLength { get; private set; }

        public string? ContentEncoding { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // The way SocketsHttpHandler sends a body: the length from the headers first, then the content copied onto a stream.
            DeclaredLength = request.Content!.Headers.ContentLength;
            ContentEncoding = request.Content.Headers.ContentEncoding.SingleOrDefault();
            using var wire = new MemoryStream();
            await request.Content.CopyToAsync(wire, ct);
            Sent = wire.ToArray();
            return response?.Invoke() ?? FakeSse.Ok(FakeSse.Body(
            [
                FakeSse.Frame("""{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""),
                FakeSse.Frame("""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}"""),
                FakeSse.Frame("""{"type":"message_stop"}"""),
            ]));
        }
    }

    private static HttpResponseMessage OpenAiCompleted() =>
        FakeSse.Ok(FakeSse.Body(
        [
            FakeSse.Frame("""{"choices":[{"delta":{"content":"ok"}}]}"""),
            FakeSse.Frame("""{"choices":[{"delta":{},"finish_reason":"stop"}]}"""),
            FakeSse.Done,
        ]));

    [Fact]
    public async Task Opencode_gateway_requests_use_gzip_and_decode_to_the_same_json()
    {
        var handler = new SocketHandler(OpenAiCompleted);
        var provider = new OpenAiCompatibleProvider(
            new ProviderConfig("opencode-go", "openai-compatible", "https://opencode.ai/inference/go/openai/v1", "k"),
            new HttpClient(handler));
        var prompt = new string('a', 20_000);
        var request = new ChatRequest("sys", [], [ChatMessage.User(prompt)], new ModelSettings("deepseek-v4.1-flash"));

        await foreach (var _ in provider.StreamAsync(request, TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal("gzip", handler.ContentEncoding);
        Assert.Equal(handler.Sent.Length, handler.DeclaredLength);
        Assert.True(handler.Sent.Length < prompt.Length);
        using var compressed = new MemoryStream(handler.Sent);
        await using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var document = await JsonDocument.ParseAsync(gzip, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("deepseek-v4.1-flash", document.RootElement.GetProperty("model").GetString());
        Assert.Equal(prompt, document.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Opencode_provider_outside_opencode_host_stays_plain_json()
    {
        var handler = new SocketHandler(OpenAiCompleted);
        var provider = new OpenAiCompatibleProvider(
            new ProviderConfig("opencode-go", "openai-compatible", "https://gateway.example/v1", "k"),
            new HttpClient(handler));

        await foreach (var _ in provider.StreamAsync(
                           new ChatRequest("sys", [], [ChatMessage.User("hi")], new ModelSettings("deepseek-v4.1-flash")),
                           TestContext.Current.CancellationToken))
        {
        }

        Assert.Null(handler.ContentEncoding);
        Assert.Equal(handler.Sent.Length, handler.DeclaredLength);
        using var document = JsonDocument.Parse(handler.Sent);
        Assert.Equal("deepseek-v4.1-flash", document.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public void Chunked_buffer_counts_utf16_code_units_the_way_javascript_string_length_does()
    {
        const string sample = "aé中😀";
        var small = new ChunkedBuffer();
        small.Write(System.Text.Encoding.UTF8.GetBytes(sample));
        Assert.Equal(sample.Length, small.Utf16Length());
        Assert.True(small.Utf16Length(sample.Length - 1) > sample.Length - 1);
        Assert.Equal(sample.Length, small.Utf16Length(sample.Length));

        // Cross the 80 KiB chunk boundary to exercise the segmented walk and surrogate pairs.
        var large = string.Concat(Enumerable.Repeat(sample, 50_000));
        var buffer = new ChunkedBuffer();
        buffer.Write(System.Text.Encoding.UTF8.GetBytes(large));
        Assert.True(buffer.Length > 80 * 1024);
        Assert.Equal(large.Length, buffer.Utf16Length());
    }

    [Theory]
    [InlineData("opencode-go", "https://opencode.ai/inference/go/openai/v1", null, true)]
    [InlineData("opencode", "https://api.opencode.ai/v1", null, true)]
    [InlineData("opencode-go", "http://opencode.ai/v1", null, false)]
    [InlineData("opencode-go", "https://gateway.example/v1", null, false)]
    [InlineData("other", "https://opencode.ai/v1", null, false)]
    [InlineData("opencode-go", "https://opencode.ai/inference/go/openai/v1", "TRUE", false)]
    [InlineData("opencode-go", "https://opencode.ai/inference/go/openai/v1", "0", true)]
    public void Gzip_default_matches_opencode_providers_and_host(string id, string url, string? disabled, bool expected) =>
        Assert.Equal(expected, HttpChatProvider.DefaultRequestGzip(id, url, disabled));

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
