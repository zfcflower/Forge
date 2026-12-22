using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Forge.Mcp;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The manager's reconnect contract, driven by <see cref="ManualTimeProvider"/> so no case waits on the wall clock:
/// 3/6/12/24/48 s retry budget then a give-up hint, backoff reset only after a 60 s stable connection, and concurrent
/// callers sharing one connect attempt whose wait one of them may cancel without failing the rest.
/// </summary>
public sealed class McpConnectionStabilityTests
{
    [Fact]
    public async Task Failing_server_retries_at_3_6_12_24_48_seconds_then_gives_up_with_a_hint()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1), new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var attempts = Channel.CreateUnbounded<int>();
        var starts = 0;
        var healthy = false;

        await using var manager = new McpServerManager(
            new McpConfig([new McpServerConfig { Name = "down", Command = "fake" }], []),
            new McpServerManagerOptions
            {
                TimeProvider = clock,
                TransportFactory = _ => new ScriptedTransport(onStart: () =>
                {
                    attempts.Writer.TryWrite(Interlocked.Increment(ref starts));
                    if (!Volatile.Read(ref healthy))
                    {
                        throw new McpTransportException("down is down.");
                    }
                }),
            });

        var firstFailure = WaitForStateAsync(
            manager, state => state.Status == McpServerStatus.Failed && state.ConsecutiveFailures == 1, ct);
        await Assert.ThrowsAsync<McpTransportException>(() => manager.StartAsync("down", ct));
        var failed = await firstFailure;
        Assert.Equal("down is down.", failed.LastError);
        Assert.Equal(1, await ReadAttemptAsync(attempts.Reader, ct));

        int[] delays = [3, 6, 12, 24, 48];
        for (var i = 0; i < delays.Length; i++)
        {
            var expectedAttempt = i + 2;
            var last = i == delays.Length - 1;
            var settled = last
                ? WaitForStateAsync(
                    manager,
                    state => state.LastError is { } message && message.Contains("Automatic reconnect gave up", StringComparison.Ordinal),
                    ct)
                : WaitForStateAsync(
                    manager,
                    state => state.Status == McpServerStatus.Failed && state.ConsecutiveFailures == expectedAttempt,
                    ct);

            // One second short of the wait, nothing has been retried yet: the delay is exactly the expected backoff.
            await clock.WaitForTimerAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(delays[i] - 1));
            Assert.Equal(0, attempts.Reader.Count);

            clock.Advance(TimeSpan.FromSeconds(1));
            var state = await settled;
            Assert.Equal(expectedAttempt, state.ConsecutiveFailures);
            Assert.Equal(expectedAttempt, await ReadAttemptAsync(attempts.Reader, ct));
        }

        var givenUp = manager.GetState("down");
        Assert.Equal(McpServerStatus.Failed, givenUp.Status);
        Assert.Equal(
            "down is down. Automatic reconnect gave up after 5 attempts; restart the server to try again.",
            givenUp.LastError);
        Assert.Equal(0, clock.ArmedTimerCount);

        // A manual start is the way back: the give-up hint clears and the connection comes up on that attempt.
        Volatile.Write(ref healthy, true);
        var restarted = await manager.StartAsync("down", ct);
        Assert.Equal(McpServerStatus.Ready, restarted.Status);
        Assert.Null(restarted.LastError);
        Assert.Equal(7, await ReadAttemptAsync(attempts.Reader, ct));
    }

    [Fact]
    public async Task Give_up_cancels_a_pending_retry_and_a_manual_start_gets_a_fresh_budget()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1), new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var starts = 0;
        await using var manager = new McpServerManager(
            new McpConfig([new McpServerConfig { Name = "down", Command = "fake" }], []),
            new McpServerManagerOptions
            {
                TimeProvider = clock,
                MaxReconnectAttempts = 1,
                TransportFactory = _ => new ScriptedTransport(onStart: () =>
                {
                    Interlocked.Increment(ref starts);
                    throw new McpTransportException("down is down.");
                }),
            });

        var firstFailure = WaitForStateAsync(
            manager, state => state.Status == McpServerStatus.Failed && state.ConsecutiveFailures == 1, ct);
        await Assert.ThrowsAsync<McpTransportException>(() => manager.StartAsync("down", ct));
        await firstFailure;
        await clock.WaitForTimerAsync(ct);

        // A manual start before that retry fires spends the last attempt, gives up, and cancels the pending timer.
        var gaveUp = WaitForStateAsync(
            manager,
            state => state.LastError is { } message &&
                     message.EndsWith("Automatic reconnect gave up after 1 attempt; restart the server to try again.", StringComparison.Ordinal),
            ct);
        await Assert.ThrowsAsync<McpTransportException>(() => manager.StartAsync("down", ct));
        var givenUp = await gaveUp;
        Assert.Equal(2, givenUp.ConsecutiveFailures);
        Assert.Equal(0, clock.ArmedTimerCount);

        // Starting again after the hint starts a fresh budget: failure count 1, no hint, and the 3 s retry is armed.
        var freshFailure = WaitForStateAsync(
            manager, state => state.Status == McpServerStatus.Failed && state.ConsecutiveFailures == 1, ct);
        await Assert.ThrowsAsync<McpTransportException>(() => manager.StartAsync("down", ct));
        var fresh = await freshFailure;
        Assert.Equal("down is down.", fresh.LastError);
        await clock.WaitForTimerAsync(ct);
        Assert.Equal(3, Volatile.Read(ref starts));
    }

    [Fact]
    public async Task Backoff_resets_only_after_a_stable_connection_window()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1), new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var transport = new ScriptedTransport();
        await using var manager = new McpServerManager(
            new McpConfig([new McpServerConfig { Name = "flappy", Command = "fake" }], []),
            new McpServerManagerOptions
            {
                TimeProvider = clock,
                TransportFactory = _ => transport,
            });

        var ready = await manager.StartAsync("flappy", ct);
        Assert.Equal(McpServerStatus.Ready, ready.Status);

        // A drop inside the 60 s window does not start the backoff over: the first retry still waits 3 s.
        var dropped = WaitForStateAsync(
            manager, state => state.Status == McpServerStatus.Failed && state.ConsecutiveFailures == 1, ct);
        transport.Drop(new McpTransportException("pipe broken"));
        await dropped;
        var reconnected = WaitForStateAsync(manager, state => state.Status == McpServerStatus.Ready, ct);
        await clock.WaitForTimerAsync(ct);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, transport.StartCount);
        clock.Advance(TimeSpan.FromSeconds(1));
        await reconnected;
        Assert.Equal(2, transport.StartCount);

        // It died again immediately after the handshake: the next wait is 6 s, not 3 s.
        var droppedAgain = WaitForStateAsync(
            manager, state => state.Status == McpServerStatus.Failed && state.ConsecutiveFailures == 2, ct);
        transport.Drop(new McpTransportException("pipe broken"));
        await droppedAgain;
        var reconnectedAgain = WaitForStateAsync(manager, state => state.Status == McpServerStatus.Ready, ct);
        await clock.WaitForTimerAsync(ct);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2, transport.StartCount);
        clock.Advance(TimeSpan.FromSeconds(1));
        await reconnectedAgain;
        Assert.Equal(3, transport.StartCount);

        // Past the 60 s stable window the count starts over, so the next drop waits 3 s again.
        clock.Advance(TimeSpan.FromSeconds(60));
        var droppedAfterWindow = WaitForStateAsync(
            manager, state => state.Status == McpServerStatus.Failed && state.ConsecutiveFailures == 1, ct);
        transport.Drop(new McpTransportException("pipe broken"));
        await droppedAfterWindow;
        var reconnectedThird = WaitForStateAsync(manager, state => state.Status == McpServerStatus.Ready, ct);
        await clock.WaitForTimerAsync(ct);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(3, transport.StartCount);
        clock.Advance(TimeSpan.FromSeconds(1));
        await reconnectedThird;
        Assert.Equal(4, transport.StartCount);
    }

    [Fact]
    public async Task Concurrent_callers_share_one_connect_attempt_and_a_cancelled_wait_leaves_the_others_intact()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new ScriptedTransport(onStartAsync: async token =>
        {
            started.TrySetResult();
            await gate.Task.WaitAsync(token).ConfigureAwait(false);
        });
        await using var manager = new McpServerManager(
            new McpConfig([new McpServerConfig { Name = "srv", Command = "fake" }], []),
            new McpServerManagerOptions { TransportFactory = _ => transport });

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = manager.StartAsync("srv", cancelled.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var second = manager.StartAsync("srv", ct);
        Assert.Equal(1, transport.StartCount);

        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        gate.SetResult();
        var state = await second;
        Assert.Equal(McpServerStatus.Ready, state.Status);
        Assert.Equal(1, transport.StartCount);
    }

    [Fact]
    public async Task Http_get_stream_rejected_with_4xx_keeps_the_post_session_working()
    {
        var ct = TestContext.Current.CancellationToken;
        var gets = 0;
        using var handler = new ScriptedHttpHandler(async (request, requestCt) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref gets);
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (request.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            var body = await request.Content!.ReadAsStringAsync(requestCt).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("id", out var id))
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            var result = document.RootElement.GetProperty("method").GetString() switch
            {
                "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"srv","version":"1"}}""",
                "tools/list" => """{"tools":[{"name":"echo","inputSchema":{"type":"object"}}]}""",
                "tools/call" => """{"content":[{"type":"text","text":"ok"}]}""",
                _ => "{}",
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        await using var transport = new StreamableHttpTransport(new McpHttpOptions
        {
            Endpoint = new Uri("https://mcp.example.com/mcp"),
            HttpClient = http,
            ServerStreamRetryDelay = TimeSpan.Zero,
            MaxServerStreamRetries = 2,
        });
        await using var client = new McpClient(transport);
        var closedWith = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Closed += error => closedWith.TrySetResult(error);

        await client.ConnectAsync(ct);
        await transport.ServerStreamTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(1, Volatile.Read(ref gets));
        Assert.False(closedWith.Task.IsCompleted);
        var tools = await client.ListToolsAsync(ct);
        Assert.Equal("echo", Assert.Single(tools).Name);
        var call = await client.CallToolAsync("echo", "{}", ct);
        Assert.False(call.IsError);
        Assert.Equal("ok", call.Text);
    }

    private static async Task<int> ReadAttemptAsync(ChannelReader<int> reader, CancellationToken ct) =>
        await reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

    private static Task<McpServerState> WaitForStateAsync(
        McpServerManager manager,
        Func<McpServerState, bool> predicate,
        CancellationToken ct)
    {
        var completion = new TaskCompletionSource<McpServerState>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(McpServerState state)
        {
            if (predicate(state))
            {
                completion.TrySetResult(state);
            }
        }

        manager.StateChanged += Handler;
        _ = completion.Task.ContinueWith(
            _ => manager.StateChanged -= Handler,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    private sealed class ScriptedHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    /// <summary>An in-memory MCP server whose start can fail, block or succeed, and whose connection the test can drop.</summary>
    private sealed class ScriptedTransport(Action? onStart = null, Func<CancellationToken, Task>? onStartAsync = null) : IMcpTransport
    {
        private int startCount;
        private int connected;

        public string Name => "scripted";

        public bool IsConnected => Volatile.Read(ref connected) != 0;

        public int StartCount => Volatile.Read(ref startCount);

        public event Action<ReadOnlyMemory<byte>>? MessageReceived;

        public event Action<Exception?>? Closed;

        public async Task StartAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref startCount);
            onStart?.Invoke();
            if (onStartAsync is not null)
            {
                await onStartAsync(ct).ConfigureAwait(false);
            }

            Volatile.Write(ref connected, 1);
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct, long? requestId = null)
        {
            using var request = JsonDocument.Parse(payload);
            if (!request.RootElement.TryGetProperty("id", out var id))
            {
                return ValueTask.CompletedTask;
            }

            var result = request.RootElement.GetProperty("method").GetString() switch
            {
                "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"scripted","version":"1"}}""",
                "tools/list" => """{"tools":[]}""",
                _ => "{}",
            };
            MessageReceived?.Invoke(Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}"""));
            return ValueTask.CompletedTask;
        }

        public void Drop(Exception error)
        {
            Volatile.Write(ref connected, 0);
            Closed?.Invoke(error);
        }

        public Task StopAsync(CancellationToken ct)
        {
            Volatile.Write(ref connected, 0);
            Closed?.Invoke(null);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
