using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Forge.Logging;

namespace Forge.Acp.Protocol;

/// <summary>
/// JSON-RPC 2.0 over ACP's framing: one JSON object per line, both ways, on an agent's stdin and stdout.
/// <para>
/// The design is taken from CodeAlta's <c>AcpJsonRpcTransport</c> (BSD-2-Clause; see <c>THIRD_PARTY_NOTICES.md</c>), trimmed
/// to what a client needs: requests are correlated by id with a timeout that cancels them on the wire
/// (<c>$/cancel_request</c>), writes are serialized so a frame is never interleaved, and a read loop hands every
/// notification and server request to <see cref="Message"/> in the order the agent wrote them. A connection that ends
/// fails every pending request with <see cref="AcpConnectionClosedException"/> instead of leaving a caller waiting.
/// </para>
/// <para>
/// Lines arrive as bytes and are parsed before the reader reuses its buffer; only the elements handed out are cloned, so a
/// large tool result is never decoded to a string first. A frame is written through one reused buffer under the write lock:
/// after warmup a request allocates nothing but its completion source.
/// </para>
/// </summary>
internal sealed class AcpJsonRpcTransport : IAsyncDisposable
{
    private static readonly TimeSpan CancelWriteTimeout = TimeSpan.FromSeconds(2);
    private const string SessionUpdateMethod = "session/update";
    private const int InitialWriteBufferBytes = 8 * 1024;
    private const int MaxRetainedWriteBufferBytes = 64 * 1024;

    private readonly Stream output;
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private ArrayBufferWriter<byte> buffer = new(InitialWriteBufferBytes);
    private readonly Utf8JsonWriter jsonWriter;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long nextId;
    private int disposed;
    private volatile Exception? closedError;
    private Exception? writeError;

    public AcpJsonRpcTransport(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        this.output = output;
        jsonWriter = new Utf8JsonWriter(buffer);
    }

    /// <summary>Receives each notification and request of the agent, on the reading thread, in order. Must not wait: the
    /// answer to a request it defers is written by another task, which is why <see cref="RespondAsync"/> exists.</summary>
    public Action<AcpServerMessage>? Message { get; set; }

    /// <summary>Ends when the agent's output ends or the transport is disposed.</summary>
    public Task Completion => completion.Task;

    /// <summary>The error that ended the connection, or null while it is open.</summary>
    public Exception? ClosedError => closedError;

    public bool IsClosed => closedError is not null;

    /// <summary>
    /// Parses one line of the agent's output and dispatches it. Called by the reading pump for every complete line, before
    /// the line's buffer is reused; a non-JSON line is logged and ignored (an agent may print to its stdout before the protocol).
    /// </summary>
    public void Accept(ReadOnlyMemory<byte> line)
    {
        if (line.IsEmpty)
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException exception)
        {
            ForgeLog.Info("acp", $"ignored a non-JSON line ({exception.Message}): {Preview(line.Span)}");
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var hasId = root.TryGetProperty("id"u8, out var idElement);
            var hasMethod = root.TryGetProperty("method"u8, out var methodElement);
            if (hasId && !hasMethod)
            {
                DispatchResponse(root, idElement);
                return;
            }

            if (!hasMethod || Message is not { } handler)
            {
                return;
            }

            string method;
            AcpRequestId? requestId;
            JsonElement parameters;
            if (!hasId && methodElement.ValueKind == JsonValueKind.String && methodElement.ValueEquals("session/update"u8))
            {
                // session/update notifications are handled synchronously on the pump thread, so the borrowed
                // JsonElement stays valid for the duration of handler(...) without cloning every token frame.
                method = SessionUpdateMethod;
                requestId = null;
                parameters = root.TryGetProperty("params"u8, out var paramsElement) ? paramsElement : default;
            }
            else
            {
                method = methodElement.GetString() ?? string.Empty;
                requestId = hasId && AcpRequestId.TryRead(idElement, out var parsedId) ? parsedId : null;
                parameters = root.TryGetProperty("params"u8, out var paramsElement) ? paramsElement.Clone() : default;
            }

            try
            {
                handler(new AcpServerMessage(method, parameters, requestId));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Error("acp", $"the handler of '{method}' failed", exception);
            }
        }
    }

    /// <summary>
    /// Sends a request and waits for its result. A timeout (or a cancellation) after the frame reached the agent cancels the
    /// request on the wire so the agent stops working on an answer nobody reads.
    /// </summary>
    public async Task<JsonElement> RequestAsync(
        string method,
        Action<Utf8JsonWriter>? writeParams,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ThrowIfClosed(method);

        var id = Interlocked.Increment(ref nextId);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = reply;

        using var timeoutSource = timeout == Timeout.InfiniteTimeSpan ? null : new CancellationTokenSource(timeout);
        using var linked = timeoutSource is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        var token = linked?.Token ?? cancellationToken;
        var sent = false;
        try
        {
            await using var registration = token.Register(
                static state => ((TaskCompletionSource<JsonElement>)state!).TrySetCanceled(),
                reply);
            await WriteFrameAsync(
                    (method, id, writeParams),
                    static (writer, state) =>
                    {
                        writer.WriteStartObject();
                        writer.WriteString("jsonrpc"u8, "2.0"u8);
                        writer.WriteString("method"u8, state.method);
                        writer.WriteNumber("id"u8, state.id);
                        if (state.writeParams is not null)
                        {
                            writer.WritePropertyName("params"u8);
                            state.writeParams(writer);
                        }

                        writer.WriteEndObject();
                    },
                    token)
                .ConfigureAwait(false);
            sent = true;
            return await reply.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutSource?.IsCancellationRequested == true)
        {
            if (sent)
            {
                await TryCancelRequestAsync(id).ConfigureAwait(false);
            }

            throw new TimeoutException($"The ACP agent did not answer '{method}' within {timeout.TotalSeconds:0} seconds.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (sent)
            {
                await TryCancelRequestAsync(id).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    /// <summary>Sends a notification (a request without an id).</summary>
    public Task NotifyAsync(string method, Action<Utf8JsonWriter>? writeParams, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ThrowIfClosed(method);
        return WriteFrameAsync(
            (method, writeParams),
            static (writer, state) =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc"u8, "2.0"u8);
                writer.WriteString("method"u8, state.method);
                if (state.writeParams is not null)
                {
                    writer.WritePropertyName("params"u8);
                    state.writeParams(writer);
                }

                writer.WriteEndObject();
            },
            cancellationToken);
    }

    /// <summary>Answers a server request with a result.</summary>
    public Task RespondAsync(AcpRequestId id, Action<Utf8JsonWriter> writeResult, CancellationToken cancellationToken)
    {
        ThrowIfClosed("answer");
        return WriteFrameAsync(
            (id, writeResult),
            static (writer, state) =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc"u8, "2.0"u8);
                writer.WritePropertyName("id"u8);
                state.id.WriteTo(writer);
                writer.WritePropertyName("result"u8);
                state.writeResult(writer);
                writer.WriteEndObject();
            },
            cancellationToken);
    }

    /// <summary>Answers a server request with a JSON-RPC error.</summary>
    public Task RespondErrorAsync(AcpRequestId id, int code, string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfClosed("answer");
        return WriteFrameAsync(
            (id, code, message),
            static (writer, state) =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc"u8, "2.0"u8);
                writer.WritePropertyName("id"u8);
                state.id.WriteTo(writer);
                writer.WriteStartObject("error"u8);
                writer.WriteNumber("code"u8, state.code);
                writer.WriteString("message"u8, state.message);
                writer.WriteEndObject();
                writer.WriteEndObject();
            },
            cancellationToken);
    }

    /// <summary>Ends the connection with an error: every pending request fails with it, and later sends fail.</summary>
    public void Fault(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (closedError is not null)
        {
            return;
        }

        closedError = error is AcpConnectionClosedException closed ? closed : new AcpConnectionClosedException(error.Message, error);
        foreach (var reply in pending.Values)
        {
            reply.TrySetException(closedError);
        }

        completion.TrySetResult();
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        Fault(new AcpConnectionClosedException("The ACP connection was closed."));
        return ValueTask.CompletedTask;
    }

    private void DispatchResponse(JsonElement root, JsonElement idElement)
    {
        if (!AcpRequestId.TryRead(idElement, out var id) || !pending.TryRemove(id.Number, out var reply))
        {
            return;
        }

        if (root.TryGetProperty("error"u8, out var error) && error.ValueKind == JsonValueKind.Object)
        {
            var code = error.TryGetProperty("code"u8, out var codeElement) && codeElement.TryGetInt32(out var parsed) ? parsed : -1;
            var message = error.TryGetProperty("message"u8, out var messageElement)
                ? messageElement.GetString() ?? "Unknown error"
                : "Unknown error";
            reply.TrySetException(code == AcpErrorCodes.AuthRequired
                ? new AcpAuthenticationRequiredException(message)
                : new AcpJsonRpcException(code, message, error.Clone()));
            return;
        }

        reply.TrySetResult(root.TryGetProperty("result"u8, out var result) ? result.Clone() : default);
    }

    private async Task WriteFrameAsync<TState>(TState state, Action<Utf8JsonWriter, TState> writeEnvelope, CancellationToken cancellationToken)
    {
        ThrowIfClosed("write");
        if (!writeLock.Wait(0, cancellationToken))
        {
            await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            if (writeError is { } prior)
            {
                throw new AcpConnectionClosedException($"The ACP agent's input closed after an earlier write failed: {prior.Message}", prior);
            }

            // Reuse the single writer & buffer under writeLock; ResetWrittenCount avoids zero-filling the whole buffer.
            buffer.ResetWrittenCount();
            jsonWriter.Reset(buffer);
            writeEnvelope(jsonWriter, state);
            jsonWriter.Flush();

            var newLine = buffer.GetSpan(1);
            newLine[0] = (byte)'\n';
            buffer.Advance(1);

            await output.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            writeError = exception;
            Fault(new AcpConnectionClosedException($"The write to the ACP agent failed: {exception.Message}", exception));
            throw;
        }
        catch (OperationCanceledException)
        {
            // A frame cut in half leaves the stream unreadable: the connection is dropped rather than guessed at.
            writeError = new IOException("The write of an ACP frame was cancelled.");
            Fault(new AcpConnectionClosedException("The write of an ACP frame was cancelled."));
            throw;
        }
        finally
        {
            if (buffer.Capacity > MaxRetainedWriteBufferBytes)
            {
                buffer = new ArrayBufferWriter<byte>(InitialWriteBufferBytes);
            }

            writeLock.Release();
        }
    }

    private async Task TryCancelRequestAsync(long id)
    {
        using var timeout = new CancellationTokenSource(CancelWriteTimeout);
        try
        {
            await NotifyAsync(
                    "$/cancel_request",
                    writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("requestId", id);
                        writer.WriteEndObject();
                    },
                    timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or AcpConnectionClosedException)
        {
            // The agent is gone or no longer reading: nothing is left to cancel.
        }
    }

    private void ThrowIfClosed(string method)
    {
        if (closedError is { } error)
        {
            throw new AcpConnectionClosedException($"The ACP agent cannot take '{method}': {error.Message}", error);
        }
    }

    private static string Preview(ReadOnlySpan<byte> line)
    {
        var length = Math.Min(line.Length, 200);
        var text = Encoding.UTF8.GetString(line[..length]).ReplaceLineEndings(" ");
        return line.Length > length ? text + "…" : text;
    }
}
