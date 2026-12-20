using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Forge.Worker.Contracts;

/// <summary>A protocol violation, malformed frame, or closed channel.</summary>
public class WorkerProtocolException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A request answered with an error envelope by the remote side.</summary>
public sealed class WorkerRpcException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// A request cancelled by its caller. <see cref="RemoteCompleted"/> is true only when the worker acknowledged that the
/// request stopped (or answered normally) within the cancellation grace window, so retaining the worker is safe.
/// </summary>
public sealed class WorkerRequestCanceledException(bool remoteCompleted, CancellationToken ct)
    : OperationCanceledException("The worker request was cancelled.", ct)
{
    public bool RemoteCompleted { get; } = remoteCompleted;
}

/// <summary>Settings for one worker channel; <see cref="Name"/> only appears in diagnostics.</summary>
public sealed record WorkerChannelOptions
{
    public int MaxFrameBytes { get; init; } = WorkerProtocol.DefaultMaxFrameBytes;

    public string Name { get; init; } = "worker";
}

/// <summary>
/// Full-duplex request/response channel over any stream. One frame is an 8-byte little-endian prefix (header byte
/// length then payload byte length), a small UTF-8 JSON header (<see cref="WorkerEnvelope"/>) and the UTF-8 JSON payload
/// serialized directly from the typed message. Keeping the payload raw lets the sender write the request once and the
/// receiver deserialize it once into the typed DTO without a <see cref="JsonElement"/> round trip. Outbound requests may
/// run concurrently with inbound requests; the reader dispatches inbound requests without waiting for their handlers so
/// a worker tool callback can be answered while the script request is still executing.
/// </summary>
public sealed class WorkerChannel : IAsyncDisposable
{
    private const int FramePrefixBytes = 8;
    private const int MaxHeaderBytes = 64 * 1024;

    private readonly Stream stream;
    private readonly bool ownsStream;
    private readonly WorkerChannelOptions options;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource<Exception?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, PendingRequest> pending = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> inboundCancellations = new();
    private readonly byte[] framePrefix = new byte[FramePrefixBytes];
    private Func<string, WorkerPayload, CancellationToken, Task<WorkerPayload>>? handler;
    private Action<Exception>? errorSink;
    private Action<Exception?>? closed;
    private long nextId;
    private int started;
    private int closeRaised;
    private int disposed;
    private Task? readLoop;

    public WorkerChannel(Stream stream, bool ownsStream = false, WorkerChannelOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        this.stream = stream;
        this.ownsStream = ownsStream;
        this.options = options ?? new WorkerChannelOptions();
        if (this.options.MaxFrameBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxFrameBytes must be positive.");
        }
    }

    public WorkerChannelOptions Options => options;

    public bool IsClosed => Volatile.Read(ref closeRaised) != 0;

    /// <summary>Completes when the read loop ends; the result is the transport/protocol failure, or null for a clean close.</summary>
    public Task<Exception?> Completion => completion.Task;

    public event Action<Exception?>? Closed
    {
        add => closed += value;
        remove => closed -= value;
    }

    /// <summary>Installs the request handler; it must be called before <see cref="StartAsync"/>.</summary>
    public void SetRequestHandler(Func<string, WorkerPayload, CancellationToken, Task<WorkerPayload>> requestHandler)
    {
        ArgumentNullException.ThrowIfNull(requestHandler);
        if (Volatile.Read(ref started) != 0)
        {
            throw new InvalidOperationException("The request handler must be installed before the channel starts.");
        }

        handler = requestHandler;
    }

    /// <summary>Installs the sink for background protocol/handler failures observed by the read loop.</summary>
    public void SetErrorSink(Action<Exception> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        errorSink = sink;
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref started, 1) != 0)
        {
            throw new InvalidOperationException("The channel has already been started.");
        }

        readLoop = Task.Run(ReadLoopAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>Sends one typed request and waits for its typed response, throwing <see cref="WorkerRpcException"/> on an error envelope.</summary>
    public async Task<TResponse> RequestAsync<TRequest, TResponse>(
        string type,
        TRequest payload,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(requestInfo);
        ArgumentNullException.ThrowIfNull(responseInfo);
        ct.ThrowIfCancellationRequested();
        var encoded = WorkerPayload.From(payload, requestInfo);
        try
        {
            return await SendRequestAsync(type, encoded, responseInfo, ct).ConfigureAwait(false);
        }
        finally
        {
            encoded.Release();
        }
    }

    /// <summary>Sends one already-encoded payload; the channel takes ownership of <paramref name="payload"/>.</summary>
    public async Task<TResponse> RequestPayloadAsync<TResponse>(
        string type,
        WorkerPayload payload,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(responseInfo);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await SendRequestAsync(type, payload, responseInfo, ct).ConfigureAwait(false);
        }
        finally
        {
            payload.Release();
        }
    }

    /// <summary>
    /// Sends one typed request and, if <paramref name="ct"/> cancels, sends a cancel frame and waits up to
    /// <paramref name="grace"/> for the worker to acknowledge that the request stopped before throwing
    /// <see cref="WorkerRequestCanceledException"/>.
    /// </summary>
    public async Task<TResponse> RequestWithCancellationGraceAsync<TRequest, TResponse>(
        string type,
        TRequest payload,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan grace,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(requestInfo);
        ArgumentNullException.ThrowIfNull(responseInfo);
        ct.ThrowIfCancellationRequested();
        var encoded = WorkerPayload.From(payload, requestInfo);
        long id = 0;
        PendingRequest<TResponse>? request = null;
        try
        {
            id = Interlocked.Increment(ref nextId);
            request = new PendingRequest<TResponse>(this, id, type, responseInfo);
            if (!pending.TryAdd(id, request))
            {
                throw new WorkerProtocolException($"Request id {id} collided with an in-flight request.");
            }

            var header = new WorkerEnvelope
            {
                Kind = WorkerProtocol.KindRequest,
                Type = type,
                Id = id,
            };
            try
            {
                await SendFrameAsync(header, encoded, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new WorkerRequestCanceledException(remoteCompleted: false, ct);
            }

            var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var notification = new CancelNotification(this, id, type, canceled);
            using var registration = ct.Register(static state => ((CancelNotification)state!).Notify(), notification);
            var winner = await Task.WhenAny(request.ResponseTask, canceled.Task).ConfigureAwait(false);
            if (ReferenceEquals(winner, request.ResponseTask))
            {
                return await request.ResponseTask.ConfigureAwait(false);
            }

            try
            {
                _ = await request.ResponseTask.WaitAsync(grace, CancellationToken.None).ConfigureAwait(false);
                throw new WorkerRequestCanceledException(remoteCompleted: true, ct);
            }
            catch (TimeoutException)
            {
                throw new WorkerRequestCanceledException(remoteCompleted: false, ct);
            }
            catch (WorkerRpcException exception) when (string.Equals(exception.Code, "cancelled", StringComparison.Ordinal))
            {
                throw new WorkerRequestCanceledException(remoteCompleted: true, ct);
            }
            catch (WorkerRpcException)
            {
                throw new WorkerRequestCanceledException(remoteCompleted: false, ct);
            }
            catch (WorkerProtocolException)
            {
                throw new WorkerRequestCanceledException(remoteCompleted: false, ct);
            }
        }
        finally
        {
            if (request is not null)
            {
                pending.TryRemove(id, out _);
                request.Dispose();
            }

            encoded.Release();
        }
    }

    private async Task<TResponse> SendRequestAsync<TResponse>(
        string type,
        WorkerPayload payload,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken ct)
    {
        var id = Interlocked.Increment(ref nextId);
        var request = new PendingRequest<TResponse>(this, id, type, responseInfo);
        if (!pending.TryAdd(id, request))
        {
            throw new WorkerProtocolException($"Request id {id} collided with an in-flight request.");
        }

        using var registration = ct.Register(static state => ((PendingRequest)state!).Cancel(), request);
        try
        {
            var header = new WorkerEnvelope
            {
                Kind = WorkerProtocol.KindRequest,
                Type = type,
                Id = id,
            };
            await SendFrameAsync(header, payload, ct).ConfigureAwait(false);
            return await request.ResponseTask.ConfigureAwait(false);
        }
        finally
        {
            request.Dispose();
            pending.TryRemove(id, out _);
        }
    }

    private async Task SendFrameAsync(WorkerEnvelope header, WorkerPayload payload, CancellationToken ct)
    {
        var frame = new PooledBufferWriter(192);
        try
        {
            frame.Advance(FramePrefixBytes);
            using (var headerWriter = new Utf8JsonWriter(frame))
            {
                JsonSerializer.Serialize(headerWriter, header, WorkerJsonContext.Default.WorkerEnvelope);
            }

            var headerLength = frame.WrittenLength - FramePrefixBytes;
            var payloadLength = payload.Bytes.Length;
            var frameLength = (long)headerLength + payloadLength;
            if (headerLength > MaxHeaderBytes || frameLength > options.MaxFrameBytes)
            {
                throw new WorkerProtocolException(
                    $"The outbound '{header.Type}' frame is {frameLength} bytes (header {headerLength}); the limit is {options.MaxFrameBytes}.");
            }

            frame.PatchInt32(0, headerLength);
            frame.PatchInt32(4, payloadLength);
            await writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(frame.WrittenMemory, ct).ConfigureAwait(false);
                if (!payload.IsEmpty)
                {
                    await stream.WriteAsync(payload.Bytes, ct).ConfigureAwait(false);
                }

                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                writeGate.Release();
            }
        }
        finally
        {
            frame.Dispose();
        }
    }

    private async Task<ReceivedFrame?> ReadFrameAsync(CancellationToken ct)
    {
        var first = await stream.ReadAsync(framePrefix.AsMemory(0, 1), ct).ConfigureAwait(false);
        if (first == 0)
        {
            return null;
        }

        await stream.ReadExactlyAsync(framePrefix.AsMemory(1), ct).ConfigureAwait(false);
        var headerLength = BinaryPrimitives.ReadInt32LittleEndian(framePrefix.AsSpan(0, 4));
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(framePrefix.AsSpan(4, 4));
        if (headerLength <= 0 || headerLength > MaxHeaderBytes || payloadLength < 0 ||
            (long)headerLength + payloadLength > options.MaxFrameBytes)
        {
            throw new WorkerProtocolException(
                $"The inbound frame declares header {headerLength} and payload {payloadLength} bytes; the limit is {options.MaxFrameBytes}.");
        }

        WorkerEnvelope header;
        var headerBuffer = ArrayPool<byte>.Shared.Rent(headerLength);
        try
        {
            await stream.ReadExactlyAsync(headerBuffer.AsMemory(0, headerLength), ct).ConfigureAwait(false);
            try
            {
                header = JsonSerializer.Deserialize(headerBuffer.AsSpan(0, headerLength), WorkerJsonContext.Default.WorkerEnvelope)
                    ?? throw new WorkerProtocolException("The worker envelope is null.");
            }
            catch (JsonException exception)
            {
                throw new WorkerProtocolException($"Invalid worker envelope: {exception.Message}", exception);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBuffer);
        }

        WorkerPayload payload = default;
        if (payloadLength > 0)
        {
            var payloadBuffer = ArrayPool<byte>.Shared.Rent(payloadLength);
            try
            {
                await stream.ReadExactlyAsync(payloadBuffer.AsMemory(0, payloadLength), ct).ConfigureAwait(false);
                payload = WorkerPayload.Owned(payloadBuffer, payloadLength);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(payloadBuffer);
                throw;
            }
        }

        return new ReceivedFrame(header, payload);
    }

    private async Task ReadLoopAsync()
    {
        Exception? failure = null;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var frame = await ReadFrameAsync(lifetime.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }

                var envelope = frame.Value.Header;
                var payload = frame.Value.Payload;
                try
                {
                    if (envelope is null || string.IsNullOrWhiteSpace(envelope.Type))
                    {
                        throw new WorkerProtocolException("The worker envelope carries no type.");
                    }

                    switch (envelope.Kind)
                    {
                        case WorkerProtocol.KindResponse:
                        case WorkerProtocol.KindError:
                            if (pending.TryRemove(envelope.Id, out var request))
                            {
                                request.Complete(envelope, payload);
                                payload = default;
                            }

                            break;
                        case WorkerProtocol.KindRequest:
                            DispatchInbound(envelope, payload);
                            payload = default;
                            break;
                        case WorkerProtocol.KindCancel:
                            if (inboundCancellations.TryGetValue(envelope.Id, out var inboundCancellation))
                            {
                                try
                                {
                                    inboundCancellation.Cancel();
                                }
                                catch (ObjectDisposedException)
                                {
                                    // The handler completed while the cancel frame was being dispatched.
                                }
                            }

                            break;
                        default:
                            throw new WorkerProtocolException($"Unknown worker envelope kind '{envelope.Kind}'.");
                    }
                }
                finally
                {
                    payload.Release();
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or WorkerProtocolException)
        {
            failure = ex;
        }

        CompleteClosed(failure);
    }

    private void DispatchInbound(WorkerEnvelope envelope, WorkerPayload payload)
    {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        inboundCancellations[envelope.Id] = cancellation;
        _ = HandleInboundAsync(envelope, payload, cancellation);
    }

    private async Task HandleInboundAsync(
        WorkerEnvelope request,
        WorkerPayload requestPayload,
        CancellationTokenSource requestCancellation)
    {
        var responsePayload = default(WorkerPayload);
        try
        {
            WorkerEnvelope response;
            try
            {
                if (handler is null)
                {
                    throw new WorkerRpcException("unsupported_operation", $"No request handler is installed for '{request.Type}'.");
                }

                responsePayload = await handler(request.Type, requestPayload, requestCancellation.Token).ConfigureAwait(false);
                response = new WorkerEnvelope
                {
                    Kind = WorkerProtocol.KindResponse,
                    Type = request.Type,
                    Id = request.Id,
                };
            }
            catch (WorkerRpcException ex)
            {
                response = new WorkerEnvelope
                {
                    Kind = WorkerProtocol.KindError,
                    Type = request.Type,
                    Id = request.Id,
                    ErrorCode = ex.Code,
                    ErrorMessage = ex.Message,
                };
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
            {
                response = new WorkerEnvelope
                {
                    Kind = WorkerProtocol.KindError,
                    Type = request.Type,
                    Id = request.Id,
                    ErrorCode = "cancelled",
                    ErrorMessage = "The request was cancelled.",
                };
            }
            catch (Exception ex)
            {
                errorSink?.Invoke(ex);
                response = new WorkerEnvelope
                {
                    Kind = WorkerProtocol.KindError,
                    Type = request.Type,
                    Id = request.Id,
                    ErrorCode = "internal_error",
                    ErrorMessage = $"{ex.GetType().Name}: {ex.Message}",
                };
            }

            if (response.Kind == WorkerProtocol.KindError)
            {
                responsePayload.Release();
                responsePayload = default;
            }

            try
            {
                await SendFrameAsync(response, responsePayload, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or WorkerProtocolException)
            {
                if (!lifetime.IsCancellationRequested)
                {
                    errorSink?.Invoke(ex);
                }
            }
        }
        finally
        {
            inboundCancellations.TryRemove(request.Id, out _);
            requestCancellation.Dispose();
            requestPayload.Release();
            responsePayload.Release();
        }
    }

    private async Task SendCancelAsync(long id, string type)
    {
        if (lifetime.IsCancellationRequested || string.IsNullOrWhiteSpace(type))
        {
            return;
        }

        try
        {
            var header = new WorkerEnvelope
            {
                Kind = WorkerProtocol.KindCancel,
                Type = type,
                Id = id,
            };
            await SendFrameAsync(header, WorkerPayload.Empty, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or WorkerProtocolException)
        {
            if (!lifetime.IsCancellationRequested)
            {
                errorSink?.Invoke(ex);
            }
        }
    }

    private void CompleteClosed(Exception? cause)
    {
        if (Interlocked.Exchange(ref closeRaised, 1) != 0)
        {
            return;
        }

        if (cause is not null)
        {
            errorSink?.Invoke(cause);
        }

        if (!lifetime.IsCancellationRequested)
        {
            lifetime.Cancel();
        }

        completion.TrySetResult(cause);

        foreach (var pair in pending)
        {
            if (pending.TryRemove(pair.Key, out var request))
            {
                request.Fail(cause);
            }
        }

        closed?.Invoke(cause);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        await lifetime.CancelAsync().ConfigureAwait(false);
        if (ownsStream)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }

        if (readLoop is not null)
        {
            try
            {
                await readLoop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                errorSink?.Invoke(ex);
            }
        }

        CompleteClosed(null);
        writeGate.Dispose();
        lifetime.Dispose();
    }

    private readonly record struct ReceivedFrame(WorkerEnvelope Header, WorkerPayload Payload);

    private sealed class CancelNotification(WorkerChannel channel, long id, string type, TaskCompletionSource canceled)
    {
        public void Notify()
        {
            canceled.TrySetResult();
            _ = channel.SendCancelAsync(id, type);
        }
    }

    private abstract class PendingRequest(WorkerChannel channel, long id, string type)
    {
        protected WorkerChannel Channel { get; } = channel;

        protected string Type { get; } = type;

        public long Id { get; } = id;

        public abstract void Complete(WorkerEnvelope header, WorkerPayload payload);

        public abstract void Cancel();

        public abstract void Fail(Exception? cause);

        public virtual void Dispose()
        {
        }
    }

    private sealed class PendingRequest<TResponse> : PendingRequest
    {
        private readonly TaskCompletionSource<TResponse> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly JsonTypeInfo<TResponse> responseInfo;

        public PendingRequest(WorkerChannel channel, long id, string type, JsonTypeInfo<TResponse> responseInfo)
            : base(channel, id, type)
        {
            this.responseInfo = responseInfo;
        }

        public Task<TResponse> ResponseTask => completion.Task;

        public override void Complete(WorkerEnvelope header, WorkerPayload payload)
        {
            try
            {
                if (string.Equals(header.Kind, WorkerProtocol.KindError, StringComparison.Ordinal))
                {
                    completion.TrySetException(new WorkerRpcException(
                        header.ErrorCode ?? "remote_error",
                        header.ErrorMessage ?? $"The remote side failed '{Type}'."));
                    return;
                }

                if (payload.IsEmpty)
                {
                    throw new WorkerProtocolException($"The response to '{Type}' carries no payload.");
                }

                completion.TrySetResult(payload.Deserialize(responseInfo));
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
            finally
            {
                payload.Release();
            }
        }

        public override void Cancel()
        {
            if (Channel.pending.TryRemove(Id, out _))
            {
                completion.TrySetCanceled();
                _ = Channel.SendCancelAsync(Id, Type);
            }
        }

        public override void Fail(Exception? cause)
        {
            completion.TrySetException(cause is null
                ? new WorkerProtocolException("The worker channel closed before the request was answered.")
                : new WorkerProtocolException($"The worker channel failed: {cause.Message}", cause));
        }
    }
}
