using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Net;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Regression tests for provider streaming, framing, JSON serialization, DoH coalescing, and Happy Eyeballs network fallbacks.
/// </summary>
[Collection(ProviderDegradationsCollection.Name)]
public sealed class ProviderNetworkOptimizationTests : IDisposable
{
    public void Dispose() => ProviderDegradations.Clear();

    #region 2. IdleTimeoutStream

    [Fact]
    public async Task IdleTimeoutStream_sequential_reads_succeed_on_system_clock_and_manual_clock()
    {
        var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };

        // Test with TimeProvider.System
        {
            using var inner = new MemoryStream(payload);
            using var idleStream = new IdleTimeoutStream(inner, TimeSpan.FromSeconds(10), TimeProvider.System);
            var buffer = new byte[3];

            var read1 = await idleStream.ReadAsync(buffer.AsMemory(0, 3), TestContext.Current.CancellationToken);
            Assert.Equal(3, read1);
            Assert.Equal(payload[..3], buffer[..3]);

            var read2 = await idleStream.ReadAsync(buffer.AsMemory(0, 3), TestContext.Current.CancellationToken);
            Assert.Equal(3, read2);
            Assert.Equal(payload[3..6], buffer[..3]);

            var read3 = await idleStream.ReadAsync(buffer.AsMemory(0, 3), TestContext.Current.CancellationToken);
            Assert.Equal(2, read3);
            Assert.Equal(payload[6..8], buffer[..2]);

            var readEof = await idleStream.ReadAsync(buffer.AsMemory(0, 3), TestContext.Current.CancellationToken);
            Assert.Equal(0, readEof);
        }

        // Test with ManualTimeProvider (verifies CTS reuse does not break sequential reads)
        {
            var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
            using var inner = new MemoryStream(payload);
            using var idleStream = new IdleTimeoutStream(inner, TimeSpan.FromSeconds(30), clock);
            var buffer = new byte[4];

            var read1 = await idleStream.ReadAsync(buffer.AsMemory(0, 4), TestContext.Current.CancellationToken);
            Assert.Equal(4, read1);
            Assert.Equal(payload[..4], buffer[..4]);

            var read2 = await idleStream.ReadAsync(buffer.AsMemory(0, 4), TestContext.Current.CancellationToken);
            Assert.Equal(4, read2);
            Assert.Equal(payload[4..8], buffer[..4]);

            var readEof = await idleStream.ReadAsync(buffer.AsMemory(0, 4), TestContext.Current.CancellationToken);
            Assert.Equal(0, readEof);
        }
    }

    [Fact]
    public async Task IdleTimeoutStream_stalled_read_throws_TimeoutException_when_clock_advances()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var timeout = TimeSpan.FromSeconds(15);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var inner = new StalledReadStream(gate.Task);
        using var idleStream = new IdleTimeoutStream(inner, timeout, clock);

        var buffer = new byte[16];
        var readTask = idleStream.ReadAsync(buffer, TestContext.Current.CancellationToken).AsTask();

        await clock.WaitForTimerAsync(TestContext.Current.CancellationToken);
        clock.Advance(timeout);

        var exception = await Assert.ThrowsAsync<TimeoutException>(() => readTask);
        Assert.Contains(timeout.ToString(), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdleTimeoutStream_caller_cancellation_surfaces_OperationCanceledException()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var timeout = TimeSpan.FromSeconds(60);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callerCts = new CancellationTokenSource();

        using var inner = new StalledReadStream(gate.Task);
        using var idleStream = new IdleTimeoutStream(inner, timeout, clock);

        var buffer = new byte[16];
        var readTask = idleStream.ReadAsync(buffer, callerCts.Token).AsTask();

        await clock.WaitForTimerAsync(TestContext.Current.CancellationToken);
        callerCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readTask);
    }

    #endregion

    #region 3. SseReader UTF-8 & zero-copy framing

    [Fact]
    public async Task SseReader_framing_handles_split_utf8_bom_crlf_comments_multiline_data_and_done()
    {
        // Construct SSE stream text with:
        // 1. UTF-8 BOM
        // 2. Comment line
        // 3. Multi-line data joined by \n
        // 4. Well-known event name
        // 5. Mixed CRLF and LF
        // 6. Multi-byte UTF-8 emoji and CJK characters
        // 7. [DONE] terminal frame
        var sseText =
            "\uFEFF"                                       // UTF-8 BOM
            + ": comment before events\r\n"
            + "event: message_start\r\n"
            + "data: {\"type\":\"start\"}\r\n\r\n"
            + ": another comment\n"
            + "event: content_block_delta\n"
            + "data: line 1 \uD83D\uDC4B\n"                 // 👋 (4 bytes in UTF-8)
            + "data: line 2 \u4E16\u754C\n\n"               // 世界 (6 bytes in UTF-8)
            + "data: [DONE]\n\n";

        var rawBytes = Encoding.UTF8.GetBytes(sseText);

        // Read through small 3-byte chunks to force UTF-8 multibyte characters to straddle chunk boundaries
        using var chunkedStream1 = new FragmentedStream(rawBytes, chunkSize: 3);
        var reader1 = new SseReader(chunkedStream1);

        var events = new List<SseUtf8Event>();
        while (await reader1.ReadUtf8Async(TestContext.Current.CancellationToken) is { } evt)
        {
            // Copy payload memory because SseUtf8Event.Data buffer is reused across reads
            events.Add(new SseUtf8Event(evt.Event, evt.Data.ToArray()));
        }

        Assert.Equal(3, events.Count);

        // Event 1
        Assert.Equal("message_start", events[0].Event);
        Assert.Equal("{\"type\":\"start\"}", Encoding.UTF8.GetString(events[0].Data.Span));

        // Event 2
        Assert.Equal("content_block_delta", events[1].Event);
        Assert.Equal("line 1 \uD83D\uDC4B\nline 2 \u4E16\u754C", Encoding.UTF8.GetString(events[1].Data.Span));

        // Event 3
        Assert.Null(events[2].Event);
        Assert.Equal("[DONE]", Encoding.UTF8.GetString(events[2].Data.Span));
    }

    #endregion

    #region 4. ProviderJson.WriteDataUrl & WriteLongString

    [Fact]
    public void ProviderJson_WriteLongString_preserves_surrogate_pairs_at_boundary_and_escapes()
    {
        // 12 * 1024 = 12,288 chars is StringSegmentChars.
        // Place a surrogate pair so high surrogate is at index 12,287 and low surrogate is at 12,288.
        var prefix = new string('x', 12_287);
        var surrogatePair = "\uD83D\uDE00"; // 😀 Grinning face
        var specialChars = "\"\t\r\n\\control:\u0000\u001Fend";
        var suffix = new string('y', 14_000);
        var expectedString = prefix + surrogatePair + specialChars + suffix;
        Assert.True(expectedString.Length > 24 * 1024);

        using var memory = new MemoryStream();
        using (var writer = new Utf8JsonWriter(memory))
        {
            writer.WriteStartObject();
            ProviderJson.WriteLongString(writer, "content"u8, expectedString);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(memory.ToArray());
        var actualString = document.RootElement.GetProperty("content").GetString();
        Assert.Equal(expectedString, actualString);
    }

    [Fact]
    public void ProviderJson_WriteDataUrl_serializes_large_media_payload_without_corruption()
    {
        // Large base64 data > 24 KiB
        var largeBase64 = Convert.ToBase64String(new byte[20_000]);
        Assert.True(largeBase64.Length > 24 * 1024);

        using var memory = new MemoryStream();
        using (var writer = new Utf8JsonWriter(memory))
        {
            writer.WriteStartObject();
            ProviderJson.WriteDataUrl(writer, "data_url"u8, "image/png", largeBase64);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(memory.ToArray());
        var actualUrl = document.RootElement.GetProperty("data_url").GetString();
        Assert.Equal("data:image/png;base64," + largeBase64, actualUrl);
    }

    [Fact]
    public void ProviderJson_WriteRaw_preserves_nested_escapes_and_unicode()
    {
        var raw = "{\"text\":\"line\\n\\\"quoted\\\"\\\\slash\\/tab\\t\\u00e9\\uD83D\\uDE00\",\"n\":42,\"ok\":true,\"items\":[null,\"x\"]}";
        using var buffer = ProviderJson.Write(writer =>
        {
            writer.WritePropertyName("arguments");
            ProviderJson.WriteRaw(writer, raw);
        });
        using var wire = new MemoryStream();
        buffer.CopyTo(wire);
        using var document = JsonDocument.Parse(wire.ToArray());
        var arguments = document.RootElement.GetProperty("arguments");
        Assert.Equal("line\n\"quoted\"\\slash/tab\t\u00e9\uD83D\uDE00", arguments.GetProperty("text").GetString());
        Assert.Equal(42, arguments.GetProperty("n").GetInt32());
        Assert.True(arguments.GetProperty("ok").GetBoolean());
        Assert.Equal("x", arguments.GetProperty("items")[1].GetString());
    }

    [Fact]
    public async Task OpenAiCompatibleProvider_serializes_large_attachment_and_long_text_without_corruption()
    {
        var largeBase64 = Convert.ToBase64String(new byte[20_000]);
        var prefix = new string('a', 12_287);
        var surrogatePair = "\uD83D\uDE80"; // 🚀
        var suffix = new string('b', 14_000);
        var longText = prefix + surrogatePair + " \"quoted\"\t\r\n\\ " + suffix;

        var message = new ChatMessage(
            MessageRole.User,
            [
                new ImageBlock("image/png", largeBase64),
                new TextBlock(longText),
            ]);

        byte[] sentBody = [];
        var handler = new CapturingHandler(async req =>
        {
            using var stream = new MemoryStream();
            await req.Content!.CopyToAsync(stream, TestContext.Current.CancellationToken);
            sentBody = stream.ToArray();
            return FakeSse.Ok(FakeSse.Body([
                FakeSse.Frame("{\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}"),
                FakeSse.Done,
            ]));
        });

        var provider = new OpenAiCompatibleProvider(
            new ProviderConfig("test-p", "openai-compatible", "https://api.example/v1", "test-key"),
            new HttpClient(handler));

        var request = new ChatRequest("system prompt", [], [message], new ModelSettings("model-1"));
        await foreach (var _ in provider.StreamAsync(request, TestContext.Current.CancellationToken))
        {
        }

        Assert.NotEmpty(sentBody);
        using var doc = JsonDocument.Parse(sentBody);
        var messages = doc.RootElement.GetProperty("messages");

        // messages[0] is system prompt, messages[1] is the user message
        var userContent = messages[1].GetProperty("content");

        // First item in user content array is text, second item is image_url
        var text = userContent[0].GetProperty("text").GetString();
        Assert.Equal(longText, text);

        var imageUrl = userContent[1].GetProperty("image_url").GetProperty("url").GetString();
        Assert.Equal("data:image/png;base64," + largeBase64, imageUrl);
    }

    #endregion

    #region 5. WireDnsResolver singleflight coalescing

    [Fact]
    public async Task WireDnsResolver_coalesces_concurrent_cold_cache_queries_and_isolates_cancellation()
    {
        var queryCount = 0;
        var dohGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var dohHandler = new CapturingHandler(async req =>
        {
            Interlocked.Increment(ref queryCount);
            await dohGate.Task.WaitAsync(TestContext.Current.CancellationToken);

            var queryBytes = await req.Content!.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
            var decoded = DnsWire.Decode(queryBytes);
            var recordType = (DnsRecordType)decoded.QuestionType;
            var ip = recordType == DnsRecordType.A ? IPAddress.Parse("93.184.216.34") : IPAddress.Parse("2606:2800:220:1:248:1893:25c8:1946");
            var answerBytes = CreateDnsResponse(decoded.QuestionName!, recordType, ip);

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(answerBytes),
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
            return resp;
        });

        var resolver = new DohResolver(
            new Uri("https://dns.example.com/dns-query"),
            new HttpClient(dohHandler),
            cache: new DnsCache());

        const string targetHost = "coalesce.example.org";
        using var callerCts = new CancellationTokenSource();

        // Launch 4 concurrent resolve calls
        var task1 = resolver.ResolveAsync(targetHost, callerCts.Token).AsTask();
        var task2 = resolver.ResolveAsync(targetHost, TestContext.Current.CancellationToken).AsTask();
        var task3 = resolver.ResolveAsync(targetHost, TestContext.Current.CancellationToken).AsTask();
        var task4 = resolver.ResolveAsync(targetHost, TestContext.Current.CancellationToken).AsTask();

        // Cancel caller 1
        callerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task1);

        // Release DoH response
        dohGate.SetResult();

        var res2 = await task2;
        var res3 = await task3;
        var res4 = await task4;

        Assert.NotEmpty(res2);
        Assert.Equal(res2, res3);
        Assert.Equal(res2, res4);

        // Verify DoH endpoint was invoked once per record type (1 if IPv4 only, 2 if IPv6 supported)
        var expectedQueries = Socket.OSSupportsIPv6 ? 2 : 1;
        Assert.Equal(expectedQueries, queryCount);
    }

    #endregion

    #region 6. NetworkStack Happy Eyeballs

    [Fact]
    public async Task NetworkStack_HappyEyeballs_connects_when_first_candidate_refuses_and_second_succeeds()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // Accept connection in background and respond with HTTP 200
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            while (await reader.ReadLineAsync(TestContext.Current.CancellationToken) is { Length: > 0 })
            {
            }

            var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
            await stream.WriteAsync(response, TestContext.Current.CancellationToken);
            await stream.FlushAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        // 127.0.0.2 is loopback with no listener on this port (immediate ECONNREFUSED)
        // 127.0.0.1 is the active listener
        var settings = new NetworkSettings(DnsMode.System, [], null, ProxyMode.None, null, []);
        var stubResolver = new StubDnsResolver([IPAddress.Parse("127.0.0.2"), IPAddress.Loopback]);
        using var networkStack = new NetworkStack(settings, resolverFactory: _ => stubResolver);
        var handler = networkStack.CreateHandler(new NetworkHandlerOptions());
        using var client = new HttpClient(handler);

        var response = await client.GetStringAsync($"http://happy-eyeballs.test:{port}/", TestContext.Current.CancellationToken);
        Assert.Equal("ok", response);

        await serverTask;
    }

    [Fact]
    public async Task NetworkStack_throws_NetworkAddressRefusedException_when_all_addresses_are_filtered()
    {
        var settings = new NetworkSettings(DnsMode.System, [], null, ProxyMode.None, null, []);
        var stubResolver = new StubDnsResolver([IPAddress.Loopback]);
        using var networkStack = new NetworkStack(settings, resolverFactory: _ => stubResolver);
        var options = new NetworkHandlerOptions { AddressFilter = static _ => false };
        var handler = networkStack.CreateHandler(options);
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetStringAsync("http://refused.test:8080/", TestContext.Current.CancellationToken));

        Assert.IsType<NetworkAddressRefusedException>(ex.InnerException);
    }

    #endregion

    #region Helpers

    private static byte[] CreateDnsResponse(string name, DnsRecordType type, IPAddress address)
    {
        var queryLength = DnsWire.QueryLength(name);
        var query = new byte[queryLength];
        DnsWire.WriteQuery(query, 0, name, type);

        var addressBytes = address.GetAddressBytes();
        var recordLength = 2 + 2 + 2 + 4 + 2 + addressBytes.Length;
        var response = new byte[queryLength + recordLength];
        query.CopyTo(response, 0);

        // Flags: 0x8180 = Response, Recursion Desired, Recursion Available
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), 0x8180);
        // Answers count = 1
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(6), 1);

        var pos = queryLength;
        // Pointer to question name at offset 12
        response[pos++] = 0xC0;
        response[pos++] = 0x0C;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(pos), (ushort)type);
        pos += 2;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(pos), 1); // Class IN
        pos += 2;
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(pos), 300); // TTL 300s
        pos += 4;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(pos), (ushort)addressBytes.Length);
        pos += 2;
        addressBytes.CopyTo(response, pos);

        return response;
    }

    private sealed class StalledReadStream(Task gate) : Stream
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

    private sealed class FragmentedStream(byte[] data, int chunkSize) : Stream
    {
        private int offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (offset >= data.Length)
            {
                return ValueTask.FromResult(0);
            }

            var take = Math.Min(chunkSize, Math.Min(buffer.Length, data.Length - offset));
            data.AsMemory(offset, take).CopyTo(buffer);
            offset += take;
            return ValueTask.FromResult(take);
        }
    }

    private sealed class CapturingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handle(request);
    }

    private sealed class StubDnsResolver(IPAddress[] addresses) : IDnsResolver
    {
        public ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            ValueTask.FromResult(addresses);
    }

    #endregion
}
