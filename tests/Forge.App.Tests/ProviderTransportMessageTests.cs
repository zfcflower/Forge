using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a transport failure reads like in the transcript. The framework names its failures with resource keys, and a
/// release build (<c>UseSystemResourceKeys</c>) hands those keys out as the message text, so a turn that died because the
/// gateway closed the connection used to explain itself as <c>net_http_invalid_response_missing_frame</c> — unreadable and
/// unrelated to what happened. The sentence now says what broke and keeps the framework's code beside it.
/// </summary>
public sealed class ProviderTransportMessageTests
{
    private static readonly ChatRequest Request = new("system", [], [ChatMessage.User("hi")], new ModelSettings("model"));

    private static readonly HttpIOException MissingFrame =
        new(HttpRequestError.ResponseEnded, "net_http_invalid_response_missing_frame");

    [Fact]
    public async Task A_connection_closed_before_the_response_says_so_instead_of_naming_a_resource_key()
    {
        var handler = new FakeSse.Handler(_ => throw MissingFrame);
        var provider = Provider(handler);

        var failure = await Assert.ThrowsAsync<ProviderException>(() => DrainAsync(provider));

        Assert.Equal(
            "opencode: request failed: the endpoint closed the connection before the response was complete (ResponseEnded)",
            failure.Message);
        Assert.True(failure.Retryable);
    }

    [Fact]
    public async Task A_connection_closed_mid_stream_says_the_same_thing_beside_the_bytes_that_arrived()
    {
        var handler = new FakeSse.Handler(_ => FakeSse.Ok(new BreakingStream(MissingFrame)));
        var provider = Provider(handler);

        var failure = await Assert.ThrowsAsync<ProviderException>(() => DrainAsync(provider));

        Assert.Equal(
            "opencode: response stream failed (after 0.0s, 0 bytes): the endpoint closed the connection before the response was complete (ResponseEnded)",
            failure.Message);
        Assert.True(failure.Retryable);
    }

    [Fact]
    public async Task A_failure_with_no_framework_code_keeps_its_own_message()
    {
        // The mapping is a translation, not a replacement: a failure the framework did not classify (a bare IOException, a
        // default HttpRequestException) has to keep the text it came with instead of degrading to "Unknown".
        var handler = new FakeSse.Handler(_ => throw new IOException("The response ended prematurely."));
        var provider = Provider(handler);

        var failure = await Assert.ThrowsAsync<ProviderException>(() => DrainAsync(provider));

        Assert.Equal("opencode: request failed: The response ended prematurely.", failure.Message);
        Assert.True(failure.Retryable);
    }

    [Fact]
    public async Task An_http2_mid_stream_response_ended_with_socket_reset_reports_protocol_and_socket_code()
    {
        var failureEx = new HttpIOException(
            HttpRequestError.ResponseEnded,
            "net_http_invalid_response_missing_frame",
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset));
        var handler = new FakeSse.Handler(_ =>
        {
            var response = FakeSse.Ok(new BreakingStream(failureEx));
            response.Version = System.Net.HttpVersion.Version20;
            return response;
        });
        var provider = Provider(handler);

        var failure = await Assert.ThrowsAsync<ProviderException>(() => DrainAsync(provider));

        Assert.Equal(
            "opencode: response stream failed (after 0.0s, 0 bytes, HTTP/2): the endpoint closed the connection before the response was complete (ResponseEnded, ConnectionReset)",
            failure.Message);
        Assert.True(failure.Retryable);
    }

    [Fact]
    public async Task A_wrapped_io_exception_resolves_inner_http_request_error()
    {
        var wrapped = new IOException("outer wrapper", MissingFrame);
        var handler = new FakeSse.Handler(_ => FakeSse.Ok(new BreakingStream(wrapped)));
        var provider = Provider(handler);

        var failure = await Assert.ThrowsAsync<ProviderException>(() => DrainAsync(provider));

        Assert.Equal(
            "opencode: response stream failed (after 0.0s, 0 bytes): the endpoint closed the connection before the response was complete (ResponseEnded)",
            failure.Message);
        Assert.True(failure.Retryable);
    }

    private static OpenAiCompatibleProvider Provider(HttpMessageHandler handler) => new(
        new ProviderConfig("opencode", "openai-compatible", "https://opencode.ai/inference/go/openai/v1", "k"),
        new HttpClient(handler),
        time: new ManualTimeProvider(TimeSpan.Zero));

    private static async Task DrainAsync(IChatProvider provider)
    {
        await foreach (var _ in provider.StreamAsync(Request, TestContext.Current.CancellationToken))
        {
        }
    }

    /// <summary>A response body whose first read dies the way a dropped HTTP/2 connection does.</summary>
    private sealed class BreakingStream(Exception failure) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw failure;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(failure);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException<int>(failure);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
