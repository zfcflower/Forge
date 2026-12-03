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
    }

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
