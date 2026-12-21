using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading.Channels;

namespace Forge.Mcp;

/// <summary>
/// JSON-RPC 2.0 peer over an <see cref="IMcpTransport"/>: correlates concurrent requests by id, applies a
/// per-request timeout, cancels in-flight work on the wire, and answers server-initiated requests.
/// </summary>
internal sealed class JsonRpcPeer : IAsyncDisposable
{
    /// <summary>
    /// How many server-to-client requests may wait for an answer. The producer is the server, so the queue is bounded: a
    /// server that keeps pushing while the client is still answering would otherwise grow this process's heap at a rate
    /// the server chooses (forge-mcp“服务端请求的等待队列有固定上限(64)”). A request pushed while the queue is full is dropped,
    /// never queued.
    /// </summary>
    internal const int MaxQueuedServerRequests = 64;

    private readonly IMcpTransport transport;
    private readonly TimeSpan requestTimeout;
    private readonly ConcurrentDictionary<long, Pending> pending = new();
    private readonly Channel<JsonDocument> serverRequests = Channel.CreateBounded<JsonDocument>(
        new BoundedChannelOptions(MaxQueuedServerRequests)
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task pump;
    private long nextId;
    private int closed;
    private int disposed;
    private long droppedServerRequests;
    private long lateResponsesDropped;

    public JsonRpcPeer(IMcpTransport transport, TimeSpan requestTimeout)
    {
        this.transport = transport;
        this.requestTimeout = requestTimeout > TimeSpan.Zero && requestTimeout != Timeout.InfiniteTimeSpan
            ? requestTimeout
            : Timeout.InfiniteTimeSpan;
        transport.MessageReceived += OnMessage;
        transport.Closed += OnTransportClosed;
        pump = Task.Run(PumpServerRequestsAsync);
    }

    /// <summary>Handles a server-initiated request; returning null answers with "method not found".</summary>
    public Func<string, JsonElement, string?>? ServerRequestHandler { get; set; }

    /// <summary>Receives server notifications; the element is only valid inside the call.</summary>
    public Action<string, JsonElement>? NotificationHandler { get; set; }

    public event Action<Exception?>? Closed;

    public bool IsClosed => Volatile.Read(ref closed) != 0;

    /// <summary>Server-to-client requests waiting for an answer; never above <see cref="MaxQueuedServerRequests"/>.</summary>
    internal int QueuedServerRequests => serverRequests.Reader.Count;

    /// <summary>How many server-to-client requests were dropped because the queue was full; the overload check.</summary>
    internal long DroppedServerRequests => Interlocked.Read(ref droppedServerRequests);

    /// <summary>Replies that arrived after their caller stopped waiting and were released instead of kept; the late-reply check.</summary>
    internal long LateResponsesDropped => Interlocked.Read(ref lateResponsesDropped);

    /// <summary>Requests this peer has sent and is still waiting for a reply on; zero once every call returned (the leak check).</summary>
    internal int PendingRequestCount => pending.Count;

    public async ValueTask NotifyAsync(string method, Action<Utf8JsonWriter>? writeParams, CancellationToken ct)
    {
        ThrowIfClosed(method);
        await transport.SendAsync(RpcJson.Notification(method, writeParams), ct).ConfigureAwait(false);
    }

    public async ValueTask<JsonDocument> RequestAsync(string method, Action<Utf8JsonWriter>? writeParams, CancellationToken ct)
    {
        ThrowIfClosed(method);

        var id = Interlocked.Increment(ref nextId);
        using var deadline = requestTimeout == Timeout.InfiniteTimeSpan ? null : new CancellationTokenSource(requestTimeout);
        using var linked = CreateLinkedToken(deadline, lifetime.Token, ct);
        var token = linked?.Token ?? lifetime.Token;
        var request = new Pending(method);
        pending[id] = request;
        var sent = false;
        try
        {
            await transport.SendAsync(RpcJson.Request(id, method, writeParams), token, id).ConfigureAwait(false);
            sent = true;
            await request.WaitAsync(token).ConfigureAwait(false);
            // Ownership moves to the caller here, before the request's end runs: `End` only disposes a reply nobody took.
            return request.Take();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The notification only goes out once the request reached the wire; a cancellation that
            // preempted the send refers to an id the server has never seen.
            if (sent && !IsClosed)
            {
                SendCancellation(id, method, "cancelled by client");
            }

            throw;
        }
        catch (OperationCanceledException)
        {
            if (IsClosed)
            {
                // The connection closed while waiting, but a reply that still made it belongs to the caller: losing it here
                // would turn a successful call into an unexplained tool failure.
                if (request.TryTake(out var replied))
                {
                    return replied;
                }

                throw new McpConnectionClosedException(
                    $"The MCP connection closed before '{method}' completed.", null);
            }

            if (deadline?.IsCancellationRequested == true)
            {
                if (sent)
                {
                    SendCancellation(id, method, "request timed out");
                }

                throw new McpTimeoutException(method, requestTimeout);
            }

            throw;
        }
        finally
        {
            pending.TryRemove(id, out _);
            transport.RequestSettled(id);
            // A reply that was stored but never taken (the caller's deadline, a cancellation, a closed connection) is
            // released here; one that arrives after this point meets `ended` in `Store` and is released there. Neither
            // path leaves a JsonDocument - and the pooled buffer it rents - to the garbage collector.
            if (request.End())
            {
                Interlocked.Increment(ref lateResponsesDropped);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        transport.MessageReceived -= OnMessage;
        transport.Closed -= OnTransportClosed;
        OnTransportClosed(null);
        try
        {
            await pump.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The pump ends as part of the dispose that is already running: whatever it reports is the reason we are here.
        }

        lifetime.Dispose();
    }

    private void ThrowIfClosed(string method)
    {
        if (IsClosed)
        {
            throw new McpConnectionClosedException($"The MCP transport is closed; '{method}' was not sent.");
        }
    }

    private void OnMessage(ReadOnlyMemory<byte> payload)
    {
        JsonDocument document;
        try
        {
            // The transport reuses its buffer as soon as this callback returns (IMcpTransport), and a JsonDocument reads from
            // the memory it was parsed out of for its whole life - so the document needs a copy of its own. The frame bytes
            // are therefore copied once here, not twice: Parse keeps this array instead of copying it again.
            document = JsonDocument.Parse(payload.ToArray());
        }
        catch (JsonException)
        {
            return;
        }

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            return;
        }

        var hasId = root.TryGetProperty("id"u8, out var idElement) &&
                    idElement.ValueKind is JsonValueKind.Number or JsonValueKind.String;
        var hasMethod = root.TryGetProperty("method"u8, out var methodElement) &&
                        methodElement.ValueKind == JsonValueKind.String;

        if (!hasId)
        {
            if (hasMethod)
            {
                DispatchNotification(document, methodElement.GetString()!);
            }
            else
            {
                document.Dispose();
            }

            return;
        }

        if (!hasMethod)
        {
            DispatchResponse(document, idElement);
            return;
        }

        if (!serverRequests.Writer.TryWrite(document))
        {
            // Full: the server is pushing faster than this client answers. Dropping is the backpressure - queueing it is
            // what would let the server decide how much memory this process holds.
            document.Dispose();
            Interlocked.Increment(ref droppedServerRequests);
        }
    }

    private void DispatchResponse(JsonDocument document, JsonElement idElement)
    {
        if (!TryReadId(idElement, out var id) || !pending.TryRemove(id, out var entry))
        {
            document.Dispose();
            return;
        }

        transport.RequestSettled(id);
        if (document.RootElement.TryGetProperty("error"u8, out var error) && error.ValueKind == JsonValueKind.Object)
        {
            var code = error.TryGetProperty("code"u8, out var codeElement) && codeElement.TryGetInt32(out var parsed)
                ? parsed
                : McpErrorCodes.InternalError;
            var message = error.TryGetProperty("message"u8, out var messageElement) && messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString()!
                : "unknown error";
            var data = error.TryGetProperty("data"u8, out var dataElement) ? dataElement.GetRawText() : null;
            document.Dispose();
            entry.Fail(new McpProtocolException(entry.Method, code, message, data));
            return;
        }

        if (!entry.Store(document))
        {
            Interlocked.Increment(ref lateResponsesDropped);
        }
    }

    private void DispatchNotification(JsonDocument document, string method)
    {
        try
        {
            if (NotificationHandler is not { } handler)
            {
                return;
            }

            var parameters = document.RootElement.TryGetProperty("params"u8, out var value) ? value : default;
            handler(method, parameters);
        }
        catch (Exception)
        {
            // A subscriber handler is isolated: a throwing callback must not stop the peer from dispatching the next one.
        }
        finally
        {
            document.Dispose();
        }
    }

    private async Task PumpServerRequestsAsync()
    {
        var reader = serverRequests.Reader;
        try
        {
            while (await reader.WaitToReadAsync(lifetime.Token).ConfigureAwait(false))
            {
                while (reader.TryRead(out var document))
                {
                    await AnswerServerRequestAsync(document).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task AnswerServerRequestAsync(JsonDocument document)
    {
        try
        {
            var root = document.RootElement;
            var method = root.GetProperty("method"u8).GetString() ?? string.Empty;
            var idElement = root.GetProperty("id"u8);
            var parameters = root.TryGetProperty("params"u8, out var value) ? value : default;

            string? result;
            try
            {
                result = ServerRequestHandler?.Invoke(method, parameters);
            }
            catch (Exception ex)
            {
                await SendErrorAsync(idElement, McpErrorCodes.InternalError, ex.Message).ConfigureAwait(false);
                return;
            }

            if (result is null)
            {
                await SendErrorAsync(idElement, McpErrorCodes.MethodNotFound, $"Method not supported by this client: {method}").ConfigureAwait(false);
                return;
            }

            await transport.SendAsync(RpcJson.Result(idElement, result), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Nothing left to send: the reply channel just failed, and the request that expected it ends by close or timeout.
        }
        finally
        {
            document.Dispose();
        }
    }

    private async Task SendErrorAsync(JsonElement idElement, int code, string message)
    {
        try
        {
            await transport.SendAsync(RpcJson.Error(idElement, code, message), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort error reply: a peer whose transport refuses the error has already failed the request.
        }
    }

    private void SendCancellation(long id, string method, string reason)
    {
        if (IsClosed || string.Equals(method, McpProtocol.Initialize, StringComparison.Ordinal))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await transport.SendAsync(
                    RpcJson.Notification(McpProtocol.Cancelled, writer =>
                    {
                        writer.WriteNumber("requestId", id);
                        writer.WriteString("reason", reason);
                    }),
                    timeout.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The cancel notification is fire-and-forget; a transport that cannot carry it is already broken and the cancellation stands.
            }
        });
    }

    private void OnTransportClosed(Exception? error)
    {
        if (Interlocked.Exchange(ref closed, 1) != 0)
        {
            return;
        }

        try
        {
            Closed?.Invoke(error);
        }
        catch (Exception)
        {
            // The Closed event is raised on a peer that is already going away; a subscriber failing inside it is its own business.
        }

        foreach (var id in pending.Keys)
        {
            if (pending.TryRemove(id, out var removed))
            {
                removed.Fail(new McpConnectionClosedException(
                    $"The MCP connection closed before '{removed.Method}' completed.", error));
            }

            transport.RequestSettled(id);
        }

        serverRequests.Writer.TryComplete();
        while (serverRequests.Reader.TryRead(out var document))
        {
            document.Dispose();
        }

        lifetime.Cancel();
    }

    private static CancellationTokenSource? CreateLinkedToken(CancellationTokenSource? deadline, CancellationToken lifetimeToken, CancellationToken ct)
    {
        if (deadline is null)
        {
            return ct.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(ct, lifetimeToken) : null;
        }

        return ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token, lifetimeToken)
            : CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, lifetimeToken);
    }

    /// <summary>Ids correlate by JSON type and exact value: a client request id is a JSON integer and nothing else.</summary>
    private static bool TryReadId(JsonElement element, out long id)
    {
        id = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out id);
    }

    /// <summary>
    /// One request in flight: the reply it is waiting for, held under its own lock so ownership moves exactly once - from
    /// the reader (`Store`) to the caller (`Take`) or, when the caller has already gone, to the request's end (`End`).
    /// A reply stored after the end (a late answer) is released by `Store` itself, so no `JsonDocument` - and no pooled
    /// buffer behind it - outlives the decision.
    /// </summary>
    private sealed class Pending(string method)
    {
        private readonly Lock gate = new();
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private JsonDocument? reply;
        private bool ended;

        public string Method { get; } = method;

        public Task WaitAsync(CancellationToken ct) => completion.Task.WaitAsync(ct);

        /// <summary>Stores the reply and wakes the caller; false (and the document disposed here) once the request ended.</summary>
        public bool Store(JsonDocument document)
        {
            lock (gate)
            {
                if (ended)
                {
                    document.Dispose();
                    return false;
                }

                reply = document;
                completion.TrySetResult();
                return true;
            }
        }

        /// <summary>Ends the wait with the connection's failure; a stored reply stays available to <see cref="TryTake"/>.</summary>
        public void Fail(Exception error)
        {
            lock (gate)
            {
                completion.TrySetException(error);
            }
        }

        /// <summary>The stored reply, or null when there is none; the caller owns it from here on.</summary>
        public bool TryTake([NotNullWhen(true)] out JsonDocument? document)
        {
            lock (gate)
            {
                if (reply is null)
                {
                    document = null;
                    return false;
                }

                document = reply;
                reply = null;
                return true;
            }
        }

        /// <summary>The stored reply; only legal after <see cref="WaitAsync"/> completed, which is what stores it.</summary>
        public JsonDocument Take()
        {
            if (TryTake(out var document))
            {
                return document;
            }

            throw new InvalidOperationException($"No reply was stored for '{Method}', so there is nothing to take.");
        }

        /// <summary>Ends the request; a reply the caller never took is disposed here. True when this call disposed one.</summary>
        public bool End()
        {
            JsonDocument? drop;
            lock (gate)
            {
                ended = true;
                drop = reply;
                reply = null;
            }

            if (drop is null)
            {
                return false;
            }

            drop.Dispose();
            return true;
        }
    }
}
