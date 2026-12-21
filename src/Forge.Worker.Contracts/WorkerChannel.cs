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
    private const int ReadBufferSize = 8 * 1024;
    private const int CoalescePayloadThreshold = 32 * 1024;
    private const int MaxRetainedWriteBufferBytes = 64 * 1024;
    private const int MaxPooledCts = 16;

    private static readonly JsonEncodedText KindProperty = JsonEncodedText.Encode("kind");
    private static readonly JsonEncodedText TypeProperty = JsonEncodedText.Encode("type");
    private static readonly JsonEncodedText IdProperty = JsonEncodedText.Encode("id");
    private static readonly JsonEncodedText ErrorCodeProperty = JsonEncodedText.Encode("errorCode");
    private static readonly JsonEncodedText ErrorMessageProperty = JsonEncodedText.Encode("errorMessage");

    private readonly Stream stream;
    private readonly bool ownsStream;
    private readonly bool isPipeStream;
    private readonly WorkerChannelOptions options;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource<Exception?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, PendingRequest> pending = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> inboundCancellations = new();
    private readonly ConcurrentBag<CancellationTokenSource> ctsPool = [];
    private int ctsPoolCount;
    private readonly byte[] readBuffer = new byte[ReadBufferSize];
    private int readOffset;
    private int readCount;
    private ArrayBufferWriter<byte>? writeBuffer;
    private Utf8JsonWriter? writeJsonWriter;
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
        isPipeStream = stream is System.IO.Pipes.PipeStream;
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

            var header = new FrameHeader(WorkerProtocol.KindRequest, type, id);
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

        CancellationTokenRegistration registration = default;
        if (ct.CanBeCanceled)
        {
            registration = ct.Register(static state => ((PendingRequest)state!).Cancel(), request);
        }

        try
        {
            var header = new FrameHeader(WorkerProtocol.KindRequest, type, id);
            await SendFrameAsync(header, payload, ct).ConfigureAwait(false);
            return await request.ResponseTask.ConfigureAwait(false);
        }
        finally
        {
            registration.Dispose();
            request.Dispose();
            pending.TryRemove(id, out _);
        }
    }

    private async Task SendFrameAsync(FrameHeader header, WorkerPayload payload, CancellationToken ct)
    {
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var buffer = writeBuffer;
            if (buffer is null || buffer.Capacity > MaxRetainedWriteBufferBytes)
            {
                buffer = new ArrayBufferWriter<byte>(512);
                writeBuffer = buffer;
            }
            else
            {
                buffer.ResetWrittenCount();
            }

            var prefixSpan = buffer.GetSpan(FramePrefixBytes);
            buffer.Advance(FramePrefixBytes);

            var headerWriter = writeJsonWriter;
            if (headerWriter is null)
            {
                headerWriter = new Utf8JsonWriter(buffer);
                writeJsonWriter = headerWriter;
            }
            else
            {
                headerWriter.Reset(buffer);
            }

            WriteHeader(headerWriter, in header);
            headerWriter.Flush();

            var headerLength = buffer.WrittenCount - FramePrefixBytes;
            var payloadLength = payload.Bytes.Length;
            var frameLength = (long)headerLength + payloadLength;
            if (headerLength > MaxHeaderBytes || frameLength > options.MaxFrameBytes)
            {
                throw new WorkerProtocolException(
                    $"The outbound '{header.Type}' frame is {frameLength} bytes (header {headerLength}); the limit is {options.MaxFrameBytes}.");
            }

            var coalesce = payloadLength > 0 && payloadLength <= CoalescePayloadThreshold;
            if (coalesce)
            {
                var target = buffer.GetSpan(payloadLength);
                payload.Bytes.Span.CopyTo(target);
                buffer.Advance(payloadLength);
            }

            // Patch the 8-byte prefix directly in the backing array (WrittenMemory may have reallocated during writes).
            var writtenMemory = buffer.WrittenMemory;
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(writtenMemory, out var segment) && segment.Array is { } backing)
            {
                BinaryPrimitives.WriteInt32LittleEndian(backing.AsSpan(segment.Offset, 4), headerLength);
                BinaryPrimitives.WriteInt32LittleEndian(backing.AsSpan(segment.Offset + 4, 4), payloadLength);
            }
            else
            {
                BinaryPrimitives.WriteInt32LittleEndian(prefixSpan[..4], headerLength);
                BinaryPrimitives.WriteInt32LittleEndian(prefixSpan[4..8], payloadLength);
            }

            await stream.WriteAsync(writtenMemory, ct).ConfigureAwait(false);
            if (payloadLength > 0 && !coalesce)
            {
                await stream.WriteAsync(payload.Bytes, ct).ConfigureAwait(false);
            }

            if (!isPipeStream)
            {
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            writeGate.Release();
        }
    }

    private async ValueTask<bool> ReadAtLeastAsync(int needed, bool allowCleanEof, CancellationToken ct)
    {
        if (readCount >= needed)
        {
            return true;
        }

        if (readOffset > 0)
        {
            if (readCount > 0)
            {
                Buffer.BlockCopy(readBuffer, readOffset, readBuffer, 0, readCount);
            }

            readOffset = 0;
        }

        while (readCount < needed)
        {
            var n = await stream.ReadAsync(readBuffer.AsMemory(readCount, readBuffer.Length - readCount), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (allowCleanEof && readCount == 0)
                {
                    return false;
                }

                throw new EndOfStreamException();
            }

            readCount += n;
        }

        return true;
    }

    private async Task<ReceivedFrame?> ReadFrameAsync(CancellationToken ct)
    {
        if (!await ReadAtLeastAsync(FramePrefixBytes, allowCleanEof: true, ct).ConfigureAwait(false))
        {
            return null;
        }

        var headerLength = BinaryPrimitives.ReadInt32LittleEndian(readBuffer.AsSpan(readOffset, 4));
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(readBuffer.AsSpan(readOffset + 4, 4));
        readOffset += FramePrefixBytes;
        readCount -= FramePrefixBytes;

        if (headerLength <= 0 || headerLength > MaxHeaderBytes || payloadLength < 0 ||
            (long)headerLength + payloadLength > options.MaxFrameBytes)
        {
            throw new WorkerProtocolException(
                $"The inbound frame declares header {headerLength} and payload {payloadLength} bytes; the limit is {options.MaxFrameBytes}.");
        }

        FrameHeader header;
        if (headerLength <= readBuffer.Length)
        {
            await ReadAtLeastAsync(headerLength, allowCleanEof: false, ct).ConfigureAwait(false);
            try
            {
                header = ReadHeader(readBuffer.AsSpan(readOffset, headerLength));
            }
            catch (JsonException exception)
            {
                throw new WorkerProtocolException($"Invalid worker envelope: {exception.Message}", exception);
            }
            finally
            {
                readOffset += headerLength;
                readCount -= headerLength;
            }
        }
        else
        {
            var headerBuffer = ArrayPool<byte>.Shared.Rent(headerLength);
            try
            {
                var copied = Math.Min(readCount, headerLength);
                if (copied > 0)
                {
                    Buffer.BlockCopy(readBuffer, readOffset, headerBuffer, 0, copied);
                    readOffset += copied;
                    readCount -= copied;
                }

                if (copied < headerLength)
                {
                    await stream.ReadExactlyAsync(headerBuffer.AsMemory(copied, headerLength - copied), ct).ConfigureAwait(false);
                }

                try
                {
                    header = ReadHeader(headerBuffer.AsSpan(0, headerLength));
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
        }

        WorkerPayload payload = default;
        if (payloadLength > 0)
        {
            var payloadBuffer = ArrayPool<byte>.Shared.Rent(payloadLength);
            try
            {
                var copied = Math.Min(readCount, payloadLength);
                if (copied > 0)
                {
                    Buffer.BlockCopy(readBuffer, readOffset, payloadBuffer, 0, copied);
                    readOffset += copied;
                    readCount -= copied;
                }

                if (copied < payloadLength)
                {
                    await stream.ReadExactlyAsync(payloadBuffer.AsMemory(copied, payloadLength - copied), ct).ConfigureAwait(false);
                }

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
                    if (string.IsNullOrWhiteSpace(envelope.Type))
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

    private CancellationTokenSource RentCancellationSource()
    {
        if (ctsPool.TryTake(out var pooled))
        {
            Interlocked.Decrement(ref ctsPoolCount);
            return pooled;
        }

        return new CancellationTokenSource();
    }

    private void ReturnCancellationSource(CancellationTokenSource cts)
    {
        if (Volatile.Read(ref disposed) == 0 && cts.TryReset() && Interlocked.Increment(ref ctsPoolCount) <= MaxPooledCts)
        {
            ctsPool.Add(cts);
            return;
        }

        if (Volatile.Read(ref disposed) == 0)
        {
            Interlocked.Decrement(ref ctsPoolCount);
        }

        cts.Dispose();
    }

    private void DispatchInbound(FrameHeader envelope, WorkerPayload payload)
    {
        var cancellation = RentCancellationSource();
        inboundCancellations[envelope.Id] = cancellation;
        if (Volatile.Read(ref closeRaised) != 0 || lifetime.IsCancellationRequested)
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _ = HandleInboundAsync(envelope, payload, cancellation);
    }

    private async Task HandleInboundAsync(
        FrameHeader request,
        WorkerPayload requestPayload,
        CancellationTokenSource requestCancellation)
    {
        var responsePayload = default(WorkerPayload);
        try
        {
            FrameHeader response;
            try
            {
                if (handler is null)
                {
                    throw new WorkerRpcException("unsupported_operation", $"No request handler is installed for '{request.Type}'.");
                }

                responsePayload = await handler(request.Type, requestPayload, requestCancellation.Token).ConfigureAwait(false);
                response = new FrameHeader(WorkerProtocol.KindResponse, request.Type, request.Id);
            }
            catch (WorkerRpcException ex)
            {
                response = new FrameHeader(WorkerProtocol.KindError, request.Type, request.Id, ex.Code, ex.Message);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
            {
                response = new FrameHeader(WorkerProtocol.KindError, request.Type, request.Id, "cancelled", "The request was cancelled.");
            }
            catch (Exception ex)
            {
                errorSink?.Invoke(ex);
                response = new FrameHeader(WorkerProtocol.KindError, request.Type, request.Id, "internal_error", $"{ex.GetType().Name}: {ex.Message}");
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
            ReturnCancellationSource(requestCancellation);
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
            var header = new FrameHeader(WorkerProtocol.KindCancel, type, id);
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

        foreach (var pair in inboundCancellations)
        {
            try
            {
                pair.Value.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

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
        await writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            writeJsonWriter?.Dispose();
            writeJsonWriter = null;
            writeBuffer = null;
        }
        finally
        {
            writeGate.Release();
        }

        while (ctsPool.TryTake(out var pooled))
        {
            pooled.Dispose();
        }

        writeGate.Dispose();
        lifetime.Dispose();
    }

    private static void WriteHeader(Utf8JsonWriter writer, in FrameHeader header)
    {
        writer.WriteStartObject();
        writer.WriteString(KindProperty, header.Kind);
        writer.WriteString(TypeProperty, header.Type);
        writer.WriteNumber(IdProperty, header.Id);
        if (header.ErrorCode is not null)
        {
            writer.WriteString(ErrorCodeProperty, header.ErrorCode);
        }

        if (header.ErrorMessage is not null)
        {
            writer.WriteString(ErrorMessageProperty, header.ErrorMessage);
        }

        writer.WriteEndObject();
    }

    private static FrameHeader ReadHeader(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read())
        {
            throw new WorkerProtocolException("The worker envelope is empty.");
        }

        if (reader.TokenType == JsonTokenType.Null)
        {
            throw new WorkerProtocolException("The worker envelope is null.");
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new WorkerProtocolException("The worker envelope must be a JSON object.");
        }

        var kind = WorkerProtocol.KindRequest;
        var type = string.Empty;
        long id = 0;
        string? errorCode = null;
        string? errorMessage = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return new FrameHeader(kind, type, id, errorCode, errorMessage);
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new WorkerProtocolException("Invalid worker envelope property.");
            }

            if (reader.ValueTextEquals("kind"u8) || reader.ValueTextEquals("Kind"u8))
            {
                ReadExpectedValue(ref reader);
                kind = reader.TokenType == JsonTokenType.Null ? string.Empty : ReadInternedKind(ref reader);
            }
            else if (reader.ValueTextEquals("type"u8) || reader.ValueTextEquals("Type"u8))
            {
                ReadExpectedValue(ref reader);
                type = reader.TokenType == JsonTokenType.Null ? string.Empty : ReadInternedType(ref reader);
            }
            else if (reader.ValueTextEquals("id"u8) || reader.ValueTextEquals("Id"u8))
            {
                ReadExpectedValue(ref reader);
                id = reader.GetInt64();
            }
            else if (reader.ValueTextEquals("errorCode"u8) || reader.ValueTextEquals("ErrorCode"u8))
            {
                ReadExpectedValue(ref reader);
                errorCode = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            }
            else if (reader.ValueTextEquals("errorMessage"u8) || reader.ValueTextEquals("ErrorMessage"u8))
            {
                ReadExpectedValue(ref reader);
                errorMessage = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            }
            else
            {
                ReadExpectedValue(ref reader);
                reader.Skip();
            }
        }

        throw new WorkerProtocolException("The worker envelope is incomplete.");
    }

    private static void ReadExpectedValue(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            throw new WorkerProtocolException("The worker envelope ended unexpectedly.");
        }
    }

    private static string ReadInternedKind(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new WorkerProtocolException("The worker envelope 'kind' must be a string.");
        }

        if (reader.ValueTextEquals("request"u8)) return WorkerProtocol.KindRequest;
        if (reader.ValueTextEquals("response"u8)) return WorkerProtocol.KindResponse;
        if (reader.ValueTextEquals("error"u8)) return WorkerProtocol.KindError;
        if (reader.ValueTextEquals("cancel"u8)) return WorkerProtocol.KindCancel;
        return reader.GetString() ?? string.Empty;
    }

    private static string ReadInternedType(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new WorkerProtocolException("The worker envelope 'type' must be a string.");
        }

        if (reader.ValueTextEquals("host.tool_call"u8)) return WorkerProtocol.OperationHostToolCall;
        if (reader.ValueTextEquals("script.execute"u8)) return WorkerProtocol.OperationExecuteScript;
        if (reader.ValueTextEquals("script.compile"u8)) return WorkerProtocol.OperationCompileScript;
        if (reader.ValueTextEquals("worker.hello"u8)) return WorkerProtocol.OperationHello;
        if (reader.ValueTextEquals("plugin.invoke_tool"u8)) return WorkerProtocol.OperationInvokePluginTool;
        if (reader.ValueTextEquals("plugin.invoke_command"u8)) return WorkerProtocol.OperationInvokePluginCommand;
        if (reader.ValueTextEquals("plugin.load"u8)) return WorkerProtocol.OperationLoadPlugin;
        if (reader.ValueTextEquals("plugin.compile"u8)) return WorkerProtocol.OperationCompilePlugin;
        return reader.GetString() ?? string.Empty;
    }

    private readonly record struct FrameHeader(string Kind, string Type, long Id, string? ErrorCode = null, string? ErrorMessage = null);

    private readonly record struct ReceivedFrame(FrameHeader Header, WorkerPayload Payload);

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

        public abstract void Complete(FrameHeader header, WorkerPayload payload);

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

        public override void Complete(FrameHeader header, WorkerPayload payload)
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
