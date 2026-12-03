using System.Text;
using Forge.Mcp;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The peer's memory guards: server-to-client requests wait in a bounded queue (forge-mcp "服务端请求的等待队列有固定上限(64)"),
/// and a reply its caller no longer waits for is released instead of kept (forge-mcp "请求生命周期"). Both are driven from
/// the transport side - the party whose behaviour they defend against - and none of the assertions depends on a timer.
/// </summary>
public sealed class McpPeerMemoryTests
{
    // forge-mcp/R3
    [Fact]
    public async Task Server_requests_beyond_the_bound_are_dropped_instead_of_queued()
    {
        var transport = new ScriptedTransport();
        var ct = TestContext.Current.CancellationToken;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        await using var peer = new JsonRpcPeer(transport, TimeSpan.FromSeconds(30));
        peer.ServerRequestHandler = (_, _) =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30), ct);
            return "{}";
        };

        // The first request occupies the pump, so nothing drains the queue while the flood below is written.
        transport.PushRequest(0, "roots/list");
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), ct), "the server-request pump never started");

        var bound = JsonRpcPeer.MaxQueuedServerRequests;
        for (var id = 1; id <= bound; id++)
        {
            transport.PushRequest(id, "roots/list");
        }

        Assert.Equal(bound, peer.QueuedServerRequests);
        Assert.Equal(0, peer.DroppedServerRequests);

        for (var id = bound + 1; id <= bound + 5; id++)
        {
            transport.PushRequest(id, "roots/list");
        }

        // A full queue drops, and the bound still holds: a server cannot decide how much memory this process carries.
        Assert.Equal(bound, peer.QueuedServerRequests);
        Assert.Equal(5, peer.DroppedServerRequests);

        // Let the parked handler return so the pump can drain and the peer can close.
        release.Set();
    }

    [Fact]
    public async Task A_reply_that_arrives_after_the_caller_left_is_released()
    {
        // The window the guard closes is narrow and real: the reader removes the request from the pending table, then the
        // caller stops waiting before the reply is stored. Parking the reply in the transport (between those two steps) and
        // cancelling the caller there makes the window deterministic - no deadline, no timer.
        var transport = new ScriptedTransport();
        var ct = TestContext.Current.CancellationToken;
        using var settled = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        transport.FirstSettled = _ =>
        {
            settled.Set();
            release.Wait(TimeSpan.FromSeconds(30), ct);
        };

        await using var peer = new JsonRpcPeer(transport, TimeSpan.FromSeconds(30));
        var request = peer.RequestAsync("ping", null, cancel.Token).AsTask();

        var pushed = Task.Run(() => transport.PushResponse(1, "{}"), ct);
        Assert.True(settled.Wait(TimeSpan.FromSeconds(10), ct), "the reply was never looked up");

        // The reply exists but its caller is gone: it must be released, not stored where nobody observes it.
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Equal(0, peer.PendingRequestCount);

        release.Set();
        await pushed;
        Assert.Equal(1, peer.LateResponsesDropped);
        Assert.Equal(0, peer.PendingRequestCount);
    }

    // forge-mcp/R4
    [Fact]
    public async Task A_reply_that_arrived_before_the_connection_closed_still_reaches_the_caller()
    {
        // One of the two orders this has to hold in: the reply is stored, then the connection closes before the caller's
        // continuation runs. Delivering it is what keeps a successful call from turning into an unexplained tool failure.
        var transport = new ScriptedTransport();
        await using var peer = new JsonRpcPeer(transport, TimeSpan.FromSeconds(30));

        var request = peer.RequestAsync("ping", null, TestContext.Current.CancellationToken).AsTask();
        transport.PushResponse(1, """{"text":"kept"}""");
        transport.RaiseClosed();

        using var reply = await request;
        Assert.Equal("kept", reply.RootElement.GetProperty("result").GetProperty("text").GetString());
        Assert.Equal(0, peer.LateResponsesDropped);
    }

    [Fact]
    public async Task A_reply_keeps_its_bytes_after_the_transport_reuses_its_buffer()
    {
        // The reply document outlives the transport callback (the caller awaits it, then reads it), while IMcpTransport only
        // guarantees its payload for the duration of the call. One array, overwritten by the next inbound message before the
        // caller resumes, is what tells an owned copy from an alias.
        var transport = new ScriptedTransport();
        await using var peer = new JsonRpcPeer(transport, TimeSpan.FromSeconds(30));

        var request = peer.RequestAsync("echo", null, TestContext.Current.CancellationToken).AsTask();
        transport.PushIntoReusedBuffer("""{"jsonrpc":"2.0","id":1,"result":{"text":"first"}}""");
        transport.PushIntoReusedBuffer("""{"jsonrpc":"2.0","method":"next","params":{"text":"second"}}""");

        using var reply = await request;
        Assert.Equal("first", reply.RootElement.GetProperty("result").GetProperty("text").GetString());
    }

    /// <summary>An in-memory MCP transport: inbound frames are pushed by the test, outbound frames are recorded.</summary>
    private sealed class ScriptedTransport : IMcpTransport
    {
        private readonly List<string> sent = [];
        private readonly byte[] buffer = new byte[256];
        private int settledCalls;

        public string Name => "scripted";

        public bool IsConnected => true;

        /// <summary>Runs on the first <see cref="RequestSettled"/> - the step between looking a reply up and storing it.</summary>
        public Action<long>? FirstSettled { get; set; }

        public IReadOnlyList<string> Sent
        {
            get
            {
                lock (sent)
                {
                    return [.. sent];
                }
            }
        }

        public event Action<ReadOnlyMemory<byte>>? MessageReceived;

        public event Action<Exception?>? Closed;

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct, long? requestId = null)
        {
            lock (sent)
            {
                sent.Add(Encoding.UTF8.GetString(payload.Span));
            }

            return ValueTask.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct)
        {
            Closed?.Invoke(null);
            return Task.CompletedTask;
        }

        public void RequestSettled(long requestId)
        {
            if (FirstSettled is { } hook && Interlocked.Increment(ref settledCalls) == 1)
            {
                hook(requestId);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>Raises the transport's closed event, as a pipe dropping would.</summary>
        public void RaiseClosed(Exception? error = null) => Closed?.Invoke(error);

        public void PushRequest(long id, string method) =>
            Push($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}"}""");

        public void PushResponse(long id, string resultJson) =>
            Push($$"""{"jsonrpc":"2.0","id":{{id}},"result":{{resultJson}}}""");

        public void PushIntoReusedBuffer(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            bytes.CopyTo(buffer, 0);
            MessageReceived?.Invoke(buffer.AsMemory(0, bytes.Length));
        }

        private void Push(string json) => MessageReceived?.Invoke(Encoding.UTF8.GetBytes(json));
    }
}
