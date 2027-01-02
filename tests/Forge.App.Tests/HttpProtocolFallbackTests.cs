using System.Net;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

public sealed class HttpProtocolFallbackTests
{
    private static readonly Uri Endpoint = new("https://api.example.com/v1/chat/completions");
    private static readonly ChatRequest Request = new("system", [], [ChatMessage.User("hi")], new ModelSettings("model"));

    [Fact]
    public void Two_consecutive_http2_drops_demote_to_http11_while_single_drop_then_success_resets()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var fallback = new HttpProtocolFallback(clock);

        var attempt1 = fallback.Acquire(Endpoint);
        Assert.Equal(HttpVersion.Version20, attempt1.Version);
        Assert.False(attempt1.IsProbe);

        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, attempt1, HttpRequestError.ResponseEnded);
        var attempt2 = fallback.Acquire(Endpoint);
        Assert.Equal(HttpVersion.Version20, attempt2.Version);

        // Clean completion resets the consecutive failure counter.
        fallback.ReportStreamCompleted(Endpoint, HttpVersion.Version20, attempt2);
        var attempt3 = fallback.Acquire(Endpoint);
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, attempt3, HttpRequestError.ResponseEnded);
        Assert.Equal(HttpVersion.Version20, fallback.Acquire(Endpoint).Version);

        // Second consecutive failure triggers HTTP/1.1 fallback.
        var attempt4 = fallback.Acquire(Endpoint);
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, attempt4, HttpRequestError.ResponseEnded);
        var demoted = fallback.Acquire(Endpoint);
        Assert.Equal(HttpVersion.Version11, demoted.Version);
        Assert.False(demoted.IsProbe);
    }

    [Fact]
    public void Http11_drops_never_demote_endpoint()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var fallback = new HttpProtocolFallback(clock);

        for (var i = 0; i < 4; i++)
        {
            var attempt = fallback.Acquire(Endpoint);
            fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version11, attempt, HttpRequestError.ResponseEnded);
        }

        Assert.Equal(HttpVersion.Version20, fallback.Acquire(Endpoint).Version);
    }

    [Fact]
    public void Cooldown_escalates_15m_30m_60m_with_single_flight_probe_and_clear_restores_http2()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var fallback = new HttpProtocolFallback(clock);

        // Trigger initial demotion -> 15 min cooldown.
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, fallback.Acquire(Endpoint), HttpRequestError.ResponseEnded);
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, fallback.Acquire(Endpoint), HttpRequestError.ResponseEnded);
        Assert.Equal(HttpVersion.Version11, fallback.Acquire(Endpoint).Version);

        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(HttpVersion.Version11, fallback.Acquire(Endpoint).Version);

        // At 15 min, exactly one probe is issued; concurrent requests stay on HTTP/1.1.
        clock.Advance(TimeSpan.FromMinutes(1));
        var probe1 = fallback.Acquire(Endpoint);
        Assert.Equal(HttpVersion.Version20, probe1.Version);
        Assert.True(probe1.IsProbe);
        var concurrent = fallback.Acquire(Endpoint);
        Assert.Equal(HttpVersion.Version11, concurrent.Version);
        Assert.False(concurrent.IsProbe);

        // Probe fails -> escalates to 30 min cooldown.
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, probe1, HttpRequestError.HttpProtocolError);
        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(HttpVersion.Version11, fallback.Acquire(Endpoint).Version);
        clock.Advance(TimeSpan.FromMinutes(1));
        var probe2 = fallback.Acquire(Endpoint);
        Assert.True(probe2.IsProbe);

        // Probe fails with non-H2 error -> releases probe slot without escalating.
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version11, probe2, HttpRequestError.ResponseEnded);
        var probe2Retry = fallback.Acquire(Endpoint);
        Assert.True(probe2Retry.IsProbe);

        // Probe fails with H2 error -> escalates to 60 min cooldown.
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, probe2Retry, HttpRequestError.ResponseEnded);
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(HttpVersion.Version11, fallback.Acquire(Endpoint).Version);
        clock.Advance(TimeSpan.FromMinutes(1));
        var probe3 = fallback.Acquire(Endpoint);
        Assert.True(probe3.IsProbe);

        // Probe succeeds -> restores HTTP/2.
        fallback.ReportStreamCompleted(Endpoint, HttpVersion.Version20, probe3);
        var restored = fallback.Acquire(Endpoint);
        Assert.Equal(HttpVersion.Version20, restored.Version);
        Assert.False(restored.IsProbe);

        // Demote again and verify Clear() resets immediately.
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, restored, HttpRequestError.ResponseEnded);
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, fallback.Acquire(Endpoint), HttpRequestError.ResponseEnded);
        Assert.Equal(HttpVersion.Version11, fallback.Acquire(Endpoint).Version);
        fallback.Clear();
        Assert.Equal(HttpVersion.Version20, fallback.Acquire(Endpoint).Version);
    }

    [Fact]
    public async Task End_to_end_two_http2_mid_stream_drops_fall_back_to_http11_on_third_attempt()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var fallback = new HttpProtocolFallback(clock);
        var requestedVersions = new List<Version>();
        var calls = 0;

        var handler = new VersionCapturingHandler(req =>
        {
            requestedVersions.Add(req.Version);
            calls++;
            if (calls <= 2)
            {
                var broken = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Version = HttpVersion.Version20,
                    Content = new StreamContent(new PartialThenThrowStream(
                        Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\n"),
                        new HttpIOException(HttpRequestError.ResponseEnded, "net_http_invalid_response_missing_frame"))),
                };
                broken.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return broken;
            }

            var ok = FakeSse.Ok(FakeSse.Body([
                FakeSse.Frame("{\"choices\":[{\"delta\":{\"content\":\"recovered\"},\"finish_reason\":\"stop\"}]}"),
                FakeSse.Done,
            ]));
            ok.Version = req.Version;
            return ok;
        });

        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var inner = new OpenAiCompatibleProvider(
            new ProviderConfig("gw", "openai-compatible", "https://api.example.com/v1", "k"),
            http,
            time: clock)
        {
            ProtocolFallback = fallback,
        };
        var retrying = new RetryingChatProvider(
            inner,
            rateLimiter: null,
            delayAsync: (_, _) => ValueTask.CompletedTask,
            jitter: static ceiling => ceiling);

        var waits = new List<RetryWait>();
        MessageCompleted? completed = null;
        await foreach (var evt in retrying.StreamAsync(Request, TestContext.Current.CancellationToken))
        {
            if (evt is RetryWait wait)
            {
                waits.Add(wait);
            }
            else if (evt is MessageCompleted done)
            {
                completed = done;
            }
        }

        Assert.Equal([HttpVersion.Version20, HttpVersion.Version20, HttpVersion.Version11], requestedVersions);
        Assert.Equal(2, waits.Count);
        Assert.All(waits, static w => Assert.True(w.ResetPartial));
        Assert.NotNull(completed);
        Assert.Equal("recovered", Assert.IsType<TextBlock>(completed.Message.Content[0]).Text);
    }

    [Fact]
    public async Task ChunkedBuffer_remains_intact_when_HttpRequestMessage_is_disposed_mid_upload()
    {
        var buffer = new ChunkedBuffer();
        var expected = new byte[200 * 1024];
        for (var i = 0; i < expected.Length; i++)
        {
            expected[i] = (byte)(i % 251);
        }

        buffer.Write(expected);

        var firstChunkWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var target = new PausedWriteStream(firstChunkWritten, resumeUpload);

        Task copyTask;
        using (var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = buffer.ToContent() })
        {
            copyTask = request.Content!.CopyToAsync(target, TestContext.Current.CancellationToken);
            await firstChunkWritten.Task.WaitAsync(TestContext.Current.CancellationToken);
        }

        // Request and HttpContent are now disposed (as after ResponseHeadersRead in HTTP/2); let the remaining chunks finish.
        resumeUpload.SetResult();
        await copyTask;

        Assert.Equal(expected, target.ToArray());
    }

    [Fact]
    public async Task OpenAiResponses_compact_endpoint_times_out_when_response_body_stalls()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeSse.Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StalledStream(gate.Task)),
        });

        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new OpenAiResponsesProvider(
            new ProviderConfig("oa", "openai-responses", "https://api.example.com/v1", "k"),
            http,
            idleTimeout: TimeSpan.FromSeconds(10),
            time: clock);

        var task = provider.CompactNativelyAsync(Request, trigger: false, onEvent: null, TestContext.Current.CancellationToken);
        await clock.WaitForTimerAsync(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(10));

        var ex = await Assert.ThrowsAsync<ProviderException>(() => task);
        Assert.True(ex.Retryable);
        Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Hot_path_Acquire_and_ReportStreamCompleted_allocate_zero_bytes()
    {
        var fallback = new HttpProtocolFallback();
        var attempt = fallback.Acquire(Endpoint);
        fallback.ReportStreamCompleted(Endpoint, HttpVersion.Version20, attempt);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var a = fallback.Acquire(Endpoint);
            fallback.ReportStreamCompleted(Endpoint, HttpVersion.Version20, a);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Concurrent_post_demotion_http2_failures_do_not_escalate_cooldown()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var fallback = new HttpProtocolFallback(clock);

        var a1 = fallback.Acquire(Endpoint);
        var a2 = fallback.Acquire(Endpoint);
        var a3 = fallback.Acquire(Endpoint);
        var a4 = fallback.Acquire(Endpoint);

        // First two demote to level 1 (15 min).
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, a1, HttpRequestError.ResponseEnded);
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, a2, HttpRequestError.ResponseEnded);
        Assert.Equal(HttpVersion.Version11, fallback.Acquire(Endpoint).Version);

        // Third and fourth were already in flight before demotion: must NOT escalate to 30 min.
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, a3, HttpRequestError.ResponseEnded);
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, a4, HttpRequestError.ResponseEnded);

        clock.Advance(TimeSpan.FromMinutes(15));
        var probe = fallback.Acquire(Endpoint);
        Assert.Equal(HttpVersion.Version20, probe.Version);
        Assert.True(probe.IsProbe);
    }

    [Fact]
    public async Task CreateRequest_throwing_during_probe_releases_probe_slot()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var fallback = new HttpProtocolFallback(clock);

        // Demote endpoint and advance past cooldown so next attempt is a probe.
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, fallback.Acquire(Endpoint), HttpRequestError.ResponseEnded);
        fallback.ReportStreamTransportFailure(Endpoint, HttpVersion.Version20, fallback.Acquire(Endpoint), HttpRequestError.ResponseEnded);
        clock.Advance(TimeSpan.FromMinutes(15));

        var handler = new VersionCapturingHandler(_ => FakeSse.Ok(FakeSse.Body([FakeSse.Done])));
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var throwingProvider = new ThrowingCreateRequestProvider(http, clock) { ProtocolFallback = fallback };

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in throwingProvider.StreamAsync(Request, TestContext.Current.CancellationToken))
            {
            }
        });

        // Probe slot must have been released so the very next Acquire can probe HTTP/2 again.
        var next = fallback.Acquire(Endpoint);
        Assert.Equal(HttpVersion.Version20, next.Version);
        Assert.True(next.IsProbe);
    }

    private sealed class ThrowingCreateRequestProvider(HttpClient http, TimeProvider time)
        : HttpChatProvider(
            new ProviderConfig("gw", "openai-compatible", "https://api.example.com/v1", "k"),
            http,
            time: time)
    {
        protected override string Endpoint => "chat/completions";

        protected override void ApplyAuth(HttpRequestMessage request)
        {
        }

        protected override void ApplyRequestHeaders(HttpRequestMessage message, ChatRequest request) =>
            throw new InvalidOperationException("boom in ApplyRequestHeaders");

        private protected override ChunkedBuffer BuildBody(ChatRequest request) => new();

        protected override async IAsyncEnumerable<ChatStreamEvent> ParseAsync(
            SseReader reader,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class VersionCapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handle(request));
    }

    private sealed class PartialThenThrowStream(byte[] firstChunk, Exception failure) : Stream
    {
        private bool sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!sent)
            {
                sent = true;
                firstChunk.CopyTo(buffer);
                return ValueTask.FromResult(firstChunk.Length);
            }

            return ValueTask.FromException<int>(failure);
        }
    }

    private sealed class StalledStream(Task gate) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class PausedWriteStream(TaskCompletionSource firstChunkWritten, TaskCompletionSource resumeUpload) : Stream
    {
        private readonly MemoryStream inner = new();
        private bool paused;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            inner.Write(buffer.Span);
            if (!paused)
            {
                paused = true;
                firstChunkWritten.TrySetResult();
                await resumeUpload.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public byte[] ToArray() => inner.ToArray();
    }
}
