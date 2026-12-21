using System.Text;
using Forge.Abstractions;
using Forge.Core.Providers;

namespace Forge.Bench;

/// <summary>
/// One model request end to end through the adapter, against a handler that reads the request body the way a socket does and
/// answers with the shortest complete stream. A long session resends its whole history on every tool step, so the body is
/// the largest buffer a turn builds, and on the large object heap it lives until a full collection. <c>provider.request</c>
/// sizes the history at ~1 MiB of text (a long session's) and reports the bytes allocated per request; the body itself is
/// a floor of about its own size.
/// </summary>
internal static class ProviderScenarios
{
    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return Request("provider.request.1MiB", messages: 160, charsPerMessage: 6_500);
        yield return Request("provider.request.small", messages: 4, charsPerMessage: 200);
        yield return SystemUpdatesRequest("provider.request.anthropic.system-updates", anthropic: true);
        yield return SystemUpdatesRequest("provider.request.openai-chat.system-updates", anthropic: false);
        yield return MultimodalRequest("provider.request.multimodal", base64Chars: 512 * 1024);
        yield return SseStream("provider.sse.stream", deltaEvents: 1_000, readChunkBytes: 128);
    }

    /// <summary>
    /// Request lowering with chronological system updates and tools on the two adapters that changed: eight updates among
    /// 120 messages, with eight tool definitions and cache markers, against the same socket-reading handler as the other
    /// request scenarios.
    /// </summary>
    private static BenchScenario SystemUpdatesRequest(string name, bool anthropic) =>
        new(
            name,
            "provider",
            Heavy: false,
            PrepareAsync: _ =>
            {
                const int messageCount = 120;
                const int updateCount = 8;
                var text = new string('x', 1_000);
                var history = new List<ChatMessage>(messageCount + updateCount);
                for (var i = 0; i < messageCount; i++)
                {
                    if (i > 0 && i % (messageCount / updateCount) == 0)
                    {
                        history.Add(new ChatMessage(MessageRole.System, [new TextBlock($"workspace: session {i} is active")]));
                    }

                    history.Add(i % 2 == 0 ? ChatMessage.User(i + ": " + text) : ChatMessage.Assistant(i + ": " + text));
                }

                var tools = new ToolDefinition[8];
                for (var i = 0; i < tools.Length; i++)
                {
                    tools[i] = new ToolDefinition(
                        "tool_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        "bench tool " + i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        """{"type":"object","properties":{"path":{"type":"string"}}}""");
                }

                var request = new ChatRequest(
                    "sys",
                    tools,
                    history,
                    new ModelSettings(anthropic ? "claude-sonnet-5" : "deepseek-v4.1-flash"),
                    new CacheHint(CacheSystemAndTools: true, CacheThroughMessageIndex: history.Count - 1, Ttl: "1h"));
                HttpClient http;
                IChatProvider provider;
                Func<long> bodyLength;
                if (anthropic)
                {
                    var handler = new DrainingHandler();
                    http = new HttpClient(handler);
                    provider = new AnthropicProvider(new ProviderConfig("bench-anth-sys", "anthropic", "https://bench.invalid", "k"), http);
                    bodyLength = () => handler.LastLength;
                }
                else
                {
                    var handler = new OpenAiDrainingHandler();
                    http = new HttpClient(handler);
                    provider = new OpenAiCompatibleProvider(
                        new ProviderConfig("bench-oai-sys", "openai-compatible", "https://bench.invalid/v1", "k"),
                        http);
                    bodyLength = () => handler.LastLength;
                }

                return Task.FromResult(new BenchCase
                {
                    Warmup = 10,
                    Iterations = 50,
                    ProcessWideAllocation = true,
                    Note = $"120 messages + 8 system updates + 8 tools; {(anthropic ? "Anthropic BuildMessages" : "OpenAI Chat lower/WriteMessages")}",
                    Run = async ct =>
                    {
                        await foreach (var _ in provider.StreamAsync(request, ct).ConfigureAwait(false))
                        {
                        }

                        var length = bodyLength();
                        return new OpResult(Items: 1, Signature: length, Observation: $"body {length / 1024} KiB");
                    },
                    Cleanup = () =>
                    {
                        http.Dispose();
                        return ValueTask.CompletedTask;
                    },
                });
            });

    private static BenchScenario Request(string name, int messages, int charsPerMessage) =>
        new(
            name,
            "provider",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var text = new string('x', charsPerMessage);
                var history = new List<ChatMessage>();
                for (var i = 0; i < messages; i++)
                {
                    history.Add(i % 2 == 0 ? ChatMessage.User(i + ": " + text) : ChatMessage.Assistant(i + ": " + text));
                }

                history.Add(ChatMessage.User("the turn in flight"));
                var request = new ChatRequest("sys", [], history, new ModelSettings("claude-sonnet-5"), new CacheHint(true, history.Count - 1, "5m"));
                var handler = new DrainingHandler();
                var provider = new AnthropicProvider(new ProviderConfig("bench", "anthropic", "https://bench.invalid", "k"), new HttpClient(handler));
                return Task.FromResult(new BenchCase
                {
                    Warmup = 5,
                    Iterations = 40,
                    ProcessWideAllocation = true,
                    Note = $"{messages} messages x {charsPerMessage} chars; bytes allocated per request (the body read by the handler as a socket would)",
                    Run = async ct =>
                    {
                        await foreach (var _ in provider.StreamAsync(request, ct).ConfigureAwait(false))
                        {
                        }

                        return new OpResult(Items: 1, Signature: handler.LastLength, Observation: $"body {handler.LastLength / 1024} KiB");
                    },
                });
            });

    private static BenchScenario MultimodalRequest(string name, int base64Chars) =>
        new(
            name,
            "provider",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var imageData = new string('A', base64Chars);
                var history = new List<ChatMessage>
                {
                    new(MessageRole.User, [new TextBlock("describe this screenshot"), new ImageBlock("image/png", imageData)]),
                };
                var request = new ChatRequest("sys", [], history, new ModelSettings("gpt-5"));
                var handler = new OpenAiDrainingHandler();
                var provider = new OpenAiCompatibleProvider(
                    new ProviderConfig("bench-oai", "openai-compatible", "https://bench.invalid/v1", "k"),
                    new HttpClient(handler));
                return Task.FromResult(new BenchCase
                {
                    Warmup = 5,
                    Iterations = 40,
                    ProcessWideAllocation = true,
                    Note = $"OpenAI-compatible request with {base64Chars / 1024} KiB base64 image DataUrl",
                    Run = async ct =>
                    {
                        await foreach (var _ in provider.StreamAsync(request, ct).ConfigureAwait(false))
                        {
                        }

                        return new OpResult(Items: 1, Signature: handler.LastLength, Observation: $"body {handler.LastLength / 1024} KiB");
                    },
                });
            });

    private static BenchScenario SseStream(string name, int deltaEvents, int readChunkBytes) =>
        new(
            name,
            "provider",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var sseBuilder = new StringBuilder(deltaEvents * 96);
                sseBuilder.Append("event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":100}}}\n\n");
                for (var i = 0; i < deltaEvents; i++)
                {
                    sseBuilder.Append("event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"token \"}}\n\n");
                }

                sseBuilder.Append("event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":1000}}\n\n");
                sseBuilder.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
                var payload = Encoding.UTF8.GetBytes(sseBuilder.ToString());
                var request = new ChatRequest("sys", [], [ChatMessage.User("stream")], new ModelSettings("claude-sonnet-5"));
                var handler = new ChunkedResponseHandler(payload, readChunkBytes);
                var provider = new AnthropicProvider(
                    new ProviderConfig("bench-sse", "anthropic", "https://bench.invalid", "k"),
                    new HttpClient(handler));
                return Task.FromResult(new BenchCase
                {
                    Warmup = 5,
                    Iterations = 40,
                    ProcessWideAllocation = true,
                    Note = $"{deltaEvents} SSE text_delta events read in {readChunkBytes}-byte chunks via IdleTimeoutStream + SseReader",
                    Run = async ct =>
                    {
                        var events = 0;
                        await foreach (var _ in provider.StreamAsync(request, ct).ConfigureAwait(false))
                        {
                            events++;
                        }

                        return new OpResult(Items: events, Signature: events, Observation: $"{events} events, {payload.Length / 1024} KiB");
                    },
                });
            });

    private sealed class OpenAiDrainingHandler : HttpMessageHandler
    {
        private static readonly byte[] Response = Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n"
            + "data: [DONE]\n\n");

        public long LastLength { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var socket = new CountingStream();
            await request.Content!.CopyToAsync(socket, cancellationToken).ConfigureAwait(false);
            LastLength = socket.Length;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(Response) };
        }
    }

    private sealed class ChunkedResponseHandler(byte[] payload, int chunkBytes) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var socket = new CountingStream();
            await request.Content!.CopyToAsync(socket, cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StreamContent(new ChunkedReadStream(payload, chunkBytes)),
            };
        }
    }

    private sealed class ChunkedReadStream(byte[] payload, int chunkBytes) : Stream
    {
        private int position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var take = Math.Min(Math.Min(count, chunkBytes), payload.Length - position);
            if (take <= 0)
            {
                return 0;
            }

            Buffer.BlockCopy(payload, position, buffer, offset, take);
            position += take;
            return take;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var take = Math.Min(Math.Min(buffer.Length, chunkBytes), payload.Length - position);
            if (take <= 0)
            {
                return ValueTask.FromResult(0);
            }

            payload.AsSpan(position, take).CopyTo(buffer.Span);
            position += take;
            return ValueTask.FromResult(take);
        }
    }

    private sealed class DrainingHandler : HttpMessageHandler
    {
        private static readonly byte[] Response = Encoding.UTF8.GetBytes(
            "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5}}}\n\n"
            + "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":3}}\n\n"
            + "data: {\"type\":\"message_stop\"}\n\n");

        public long LastLength { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Copied out the way SocketsHttpHandler sends a body: the content serialises itself onto the connection's stream.
            var socket = new CountingStream();
            await request.Content!.CopyToAsync(socket, cancellationToken).ConfigureAwait(false);
            var length = socket.Length;
            LastLength = length;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(Response) };
        }
    }

    private sealed class CountingStream : Stream
    {
        private long written;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => written;
        public override long Position { get => written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => written += count;
        public override void Write(ReadOnlySpan<byte> buffer) => written += buffer.Length;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            written += buffer.Length;
            return ValueTask.CompletedTask;
        }
    }
}
