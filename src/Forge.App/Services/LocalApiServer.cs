using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Forge.App.Logging;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using ZLogger;

namespace Forge.App.Services;

/// <summary>One loopback HTTP reply: status and pre-serialized JSON body.</summary>
internal sealed record LocalApiResponse(int Status, string Json);

/// <summary>
/// Minimal loopback HTTP API for Forge sessions (Native AOT safe: a small raw HTTP/1.1 server and hand-written JSON).
/// The first endpoint is <c>POST /api/session/:sessionID/compact</c>. Requests marshal onto the UI thread before touching
/// window state.
/// </summary>
internal sealed class LocalApiServer : IDisposable
{
    private const int MaxConcurrentConnections = 32;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(1);
    private const string BearerPrefix = "Bearer ";

    private readonly Func<string, string?, string?, CancellationToken, Task<LocalApiResponse>> compact;
    private readonly byte[] token;
    private readonly int requestedPort;
    private readonly SemaphoreSlim connectionSlots = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly Lock connectionGate = new();
    private readonly HashSet<Task> connections = [];
    private TcpListener? listener;
    private CancellationTokenSource? cancellation;
    private Task? acceptLoop;
    private bool disposed;

    /// <summary>The environment variable that pins the loopback API port; unset/0 asks the OS for a free port.</summary>
    public const string PortVariable = "FORGE_API_PORT";

    public const int MaxHeaderBytes = 32 * 1024;
    public const int MaxBodyBytes = 1024 * 1024;

    public LocalApiServer(MainWindowViewModel viewModel, string token, int port = 0)
        : this(
            (sessionId, inputId, delivery, ct) => viewModel.CompactSessionFromApiAsync(sessionId, inputId, delivery, ct),
            token,
            port)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
    }

    internal LocalApiServer(
        Func<string, string?, string?, CancellationToken, Task<LocalApiResponse>> compact,
        string token,
        int port = 0)
    {
        ArgumentNullException.ThrowIfNull(compact);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (token.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("The local API token must not contain whitespace.", nameof(token));
        }

        this.compact = compact;
        this.token = Encoding.UTF8.GetBytes(token);
        requestedPort = port;
    }

    public Uri? BaseUri { get; private set; }

    public int Port => BaseUri?.Port ?? 0;

    public void Start()
    {
        if (listener is not null || disposed)
        {
            return;
        }

        var probe = new TcpListener(IPAddress.Loopback, requestedPort);
        try
        {
            probe.Start();
        }
        catch (SocketException exception)
        {
            probe.Stop();
            throw new InvalidOperationException(
                $"The local Forge API could not bind 127.0.0.1:{requestedPort}: {exception.Message}",
                exception);
        }

        listener = probe;
        BaseUri = new Uri($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/");
        cancellation = new CancellationTokenSource();
        acceptLoop = Task.Run(() => AcceptAsync(probe, cancellation.Token), CancellationToken.None);
    }

    private async Task AcceptAsync(TcpListener active, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await active.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested || disposed)
            {
                return;
            }
            catch (SocketException exception) when (ct.IsCancellationRequested || disposed)
            {
                _ = exception;
                return;
            }
            catch (SocketException exception)
            {
                // A single reset/aborted accept is not the end of the listener.
                AppLogs.Session.ZLogWarning($"local API accept failed: {exception.Message}");
                continue;
            }

            if (disposed || !connectionSlots.Wait(0, CancellationToken.None))
            {
                client.Dispose();
                continue;
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (connectionGate)
            {
                connections.Add(completion.Task);
            }

            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        await ServeAsync(client, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        connectionSlots.Release();
                        lock (connectionGate)
                        {
                            connections.Remove(completion.Task);
                        }

                        completion.TrySetResult();
                    }
                },
                CancellationToken.None);
        }
    }

    internal readonly record struct RequestOutcome(LocalApiResponse Response, bool UnreadInput);

    private async Task ServeAsync(TcpClient client, CancellationToken serverToken)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                attempt.CancelAfter(RequestTimeout);
                LocalApiResponse response;
                var unreadInput = false;
                try
                {
                    var outcome = await HandleRequestAsync(stream, attempt.Token).ConfigureAwait(false);
                    if (outcome is null)
                    {
                        return;
                    }

                    response = outcome.Value.Response;
                    unreadInput = outcome.Value.UnreadInput;
                }
                catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException) when (attempt.IsCancellationRequested)
                {
                    response = Error(408, "RequestTimeoutError", "The request timed out.");
                    unreadInput = true;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException and not IOException and not SocketException)
                {
                    AppLogs.Session.ZLogError(exception, $"local API request failed");
                    response = Error(500, "InternalError", "The request failed.");
                    unreadInput = true;
                }

                await WriteResponseAsync(stream, response, serverToken).ConfigureAwait(false);
                if (unreadInput)
                {
                    await DrainUnreadInputAsync(client.Client, stream, serverToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (serverToken.IsCancellationRequested || disposed)
            {
            }
            catch (IOException)
            {
                // The client closed the connection before the reply could be written.
            }
            catch (SocketException)
            {
                // The client reset the loopback connection; nothing is left to answer.
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogError(exception, $"local API request failed");
            }
        }
    }

    private async Task<RequestOutcome?> HandleRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        var filled = 0;
        var headerEnd = -1;
        while (headerEnd < 0 && filled < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            filled += read;
            headerEnd = FindHeaderEnd(buffer, filled);
        }

        if (headerEnd < 0)
        {
            return new RequestOutcome(
                Error(431, "InvalidRequestError", "Request headers are too large."),
                UnreadInput: true);
        }

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        var requestLine = lines[0].Split(' ', 3);
        if (requestLine.Length != 3 || !string.Equals(requestLine[2], "HTTP/1.1", StringComparison.Ordinal))
        {
            return new RequestOutcome(Error(400, "InvalidRequestError", "Malformed HTTP request line."), UnreadInput: true);
        }

        var method = requestLine[0];
        var target = requestLine[1];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 1; index < lines.Length; index++)
        {
            var line = lines[index];
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return new RequestOutcome(Error(400, "InvalidRequestError", "Malformed HTTP header line."), UnreadInput: true);
            }

            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        if (!headers.TryGetValue("Host", out var host)
            || BaseUri is null
            || !string.Equals(host, $"127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase))
        {
            return new RequestOutcome(Error(403, "ForbiddenError", "Host must be the loopback API address."), UnreadInput: true);
        }

        if (!IsAuthorized(headers))
        {
            return new RequestOutcome(
                Error(401, "UnauthorizedError", "A valid bearer token is required."),
                UnreadInput: true);
        }

        if (headers.ContainsKey("Transfer-Encoding"))
        {
            return new RequestOutcome(Error(400, "InvalidRequestError", "'Transfer-Encoding' is not supported."), UnreadInput: true);
        }

        if (!TryReadContentLength(headers, out var contentLength))
        {
            return new RequestOutcome(
                Error(400, "InvalidRequestError", "'Content-Length' is not a valid length."),
                UnreadInput: true);
        }

        if (contentLength > MaxBodyBytes)
        {
            return new RequestOutcome(Error(413, "InvalidRequestError", "Request body is too large."), UnreadInput: true);
        }

        if (contentLength > 0 && !IsJsonContentType(headers))
        {
            return new RequestOutcome(
                Error(415, "InvalidRequestError", "'Content-Type' must be application/json."),
                UnreadInput: true);
        }

        var body = new byte[contentLength];
        var already = Math.Min(contentLength, filled - (headerEnd + 4));
        if (already > 0)
        {
            Buffer.BlockCopy(buffer, headerEnd + 4, body, 0, already);
        }

        var offset = already;
        while (offset < contentLength)
        {
            var read = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            offset += read;
        }

        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
        {
            return new RequestOutcome(Error(404, "NotFoundError", "Not found."), UnreadInput: false);
        }

        if (!TryParseCompactRoute(target, out var sessionId))
        {
            return new RequestOutcome(Error(404, "NotFoundError", "Not found."), UnreadInput: false);
        }

        if (!TryParseCompactBody(body, out var inputId, out var delivery, out var error))
        {
            return new RequestOutcome(Error(400, "InvalidRequestError", error), UnreadInput: false);
        }

        ct.ThrowIfCancellationRequested();
        var response = await Dispatcher.UIThread
            .InvokeAsync(() => compact(sessionId, inputId, delivery, ct))
            .ConfigureAwait(false);
        return new RequestOutcome(response, UnreadInput: false);
    }

    private bool IsAuthorized(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Authorization", out var value)
            || !value.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var presented = value.AsSpan(BearerPrefix.Length).Trim();
        return presented.Length == token.Length
               && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented.ToString()), token);
    }

    private static async Task DrainUnreadInputAsync(Socket socket, NetworkStream stream, CancellationToken serverToken)
    {
        try
        {
            socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        timeout.CancelAfter(DrainTimeout);
        var buffer = new byte[4096];
        try
        {
            while (await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (OperationCanceledException)
        {
            // The slow client did not close its send side in time; the reply is already on the wire.
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
            // The connection ended while draining its unread bytes; the response has already been written.
        }
    }

    private static bool IsJsonContentType(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Content-Type", out var raw))
        {
            return false;
        }

        var mediaType = raw.Split(';', 2)[0].Trim();
        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadContentLength(Dictionary<string, string> headers, out int length)
    {
        if (!headers.TryGetValue("Content-Length", out var raw))
        {
            length = 0;
            return true;
        }

        return int.TryParse(raw, out length) && length >= 0;
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (var index = 0; index + 3 < length; index++)
        {
            if (buffer[index] == '\r' && buffer[index + 1] == '\n'
                && buffer[index + 2] == '\r' && buffer[index + 3] == '\n')
            {
                return index;
            }
        }

        return -1;
    }

    private static bool TryParseCompactBody(byte[] body, out string? inputId, out string? delivery, out string error)
    {
        inputId = null;
        delivery = null;
        error = string.Empty;
        if (body.Length == 0)
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "The request body must be a JSON object.";
                return false;
            }

            if (root.TryGetProperty("id", out var idElement) && idElement.ValueKind != JsonValueKind.Null)
            {
                if (idElement.ValueKind != JsonValueKind.String)
                {
                    error = "'id' must be a string.";
                    return false;
                }

                inputId = idElement.GetString();
                if (string.IsNullOrWhiteSpace(inputId) || inputId.Length > 256)
                {
                    error = "'id' must be a non-empty string of at most 256 characters.";
                    return false;
                }
            }

            if (root.TryGetProperty("delivery", out var deliveryElement) && deliveryElement.ValueKind != JsonValueKind.Null)
            {
                if (deliveryElement.ValueKind != JsonValueKind.String)
                {
                    error = "'delivery' must be a string.";
                    return false;
                }

                delivery = deliveryElement.GetString();
                if (delivery is not ("steer" or "queue"))
                {
                    error = "'delivery' must be 'steer' or 'queue'.";
                    return false;
                }
            }
        }
        catch (JsonException exception)
        {
            error = $"The request body is not valid JSON: {exception.Message}";
            return false;
        }

        return true;
    }

    private static bool TryParseCompactRoute(string target, out string sessionId)
    {
        sessionId = string.Empty;
        var path = target;
        var query = path.IndexOf('?');
        if (query >= 0)
        {
            path = path[..query];
        }

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4
            || !string.Equals(parts[0], "api", StringComparison.Ordinal)
            || !string.Equals(parts[1], "session", StringComparison.Ordinal)
            || !string.Equals(parts[3], "compact", StringComparison.Ordinal))
        {
            return false;
        }

        sessionId = Uri.UnescapeDataString(parts[2]);
        return sessionId.Length > 0;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, LocalApiResponse response, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(response.Json);
        var reason = response.Status switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            408 => "Request Timeout",
            409 => "Conflict",
            413 => "Payload Too Large",
            415 => "Unsupported Media Type",
            431 => "Request Header Fields Too Large",
            503 => "Service Unavailable",
            _ => "Internal Server Error",
        };
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {response.Status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\n"
            + (response.Status == 401 ? "WWW-Authenticate: Bearer\r\n" : string.Empty)
            + "Connection: close\r\n\r\n");
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    internal static LocalApiResponse CompactionResponse(ManualCompactionRequest request)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("data");
            writer.WriteString("id", request.Id);
            writer.WriteString("sessionID", request.SessionId);
            writer.WriteStartObject("time");
            writer.WriteNumber("created", request.CreatedAt.ToUnixTimeMilliseconds());
            writer.WriteEndObject();
            writer.WriteString("type", "compaction");
            writer.WriteStartObject("payload");
            writer.WriteEndObject();
            writer.WriteString("delivery", request.Delivery);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return new LocalApiResponse(200, Encoding.UTF8.GetString(buffer.ToArray()));
    }

    internal static LocalApiResponse SessionNotFound(string sessionId) =>
        new(404, ErrorJson(404, "SessionNotFoundError", $"Session not found: {sessionId}", writer => writer.WriteString("sessionID", sessionId)));

    internal static LocalApiResponse Conflict(string resource, string message) =>
        new(409, ErrorJson(409, "ConflictError", message, writer => writer.WriteString("resource", resource)));

    internal static LocalApiResponse ServiceUnavailable(string message) =>
        new(503, ErrorJson(503, "ServiceUnavailableError", message, extra: null));

    internal static LocalApiResponse InvalidRequest(string message) =>
        new(400, ErrorJson(400, "InvalidRequestError", message, extra: null));

    private static LocalApiResponse Error(int status, string tag, string message) =>
        new(status, ErrorJson(status, tag, message, extra: null));

    private static string ErrorJson(int status, string tag, string message, Action<Utf8JsonWriter>? extra)
    {
        _ = status;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("_tag", tag);
            extra?.Invoke(writer);
            writer.WriteString("message", message);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        var cts = cancellation;
        cancellation = null;
        cts?.Cancel();
        try
        {
            listener?.Stop();
        }
        catch (SocketException)
        {
            // Already shut down.
        }

        var accept = acceptLoop;
        acceptLoop = null;
        listener = null;
        Task[] pending;
        lock (connectionGate)
        {
            pending = [.. connections];
            connections.Clear();
        }

        _ = FinishDisposeAsync(accept, pending, cts);
    }

    private static async Task FinishDisposeAsync(Task? accept, Task[] pending, CancellationTokenSource? cts)
    {
        try
        {
            if (accept is not null)
            {
                await accept.ConfigureAwait(false);
            }

            if (pending.Length > 0)
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"local API disposal finished with a fault: {exception.Message}");
        }
        finally
        {
            // Dispose the source only after every in-flight request has observed its cancellation and unwound.
            cts?.Dispose();
        }
    }
}
