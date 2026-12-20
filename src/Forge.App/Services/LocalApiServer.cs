using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Forge.App.Logging;
using Forge.App.Remote;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using ZLogger;

namespace Forge.App.Services;

/// <summary>Bind address, TLS and data directory of the loopback/LAN API (#12/#13).</summary>
internal sealed record LocalApiServerOptions
{
    public string Host { get; init; } = "127.0.0.1";

    public int Port { get; init; }

    public bool UseTls { get; init; }

    public string? DataDirectory { get; init; }

    public static LocalApiServerOptions Loopback(int port) => new() { Host = "127.0.0.1", Port = port, UseTls = false };

    public static LocalApiServerOptions FromEnvironment(int port, string dataDirectory)
    {
        var host = Environment.GetEnvironmentVariable("FORGE_API_HOST")?.Trim();
        if (string.IsNullOrEmpty(host))
        {
            host = "127.0.0.1";
        }

        var loopback = host is "127.0.0.1" or "localhost" or "::1";
        var tlsSetting = Environment.GetEnvironmentVariable("FORGE_API_TLS")?.Trim().ToLowerInvariant();
        var useTls = tlsSetting switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => !loopback,
        };
        return new LocalApiServerOptions
        {
            Host = host,
            Port = port,
            UseTls = useTls,
            DataDirectory = dataDirectory,
        };
    }
}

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

    private const int MaxMediaBodyBytes = (int)RemoteMediaService.MaxUploadBytes;

    private readonly Func<string, string?, string?, CancellationToken, Task<LocalApiResponse>>? compact;
    private readonly Func<string, string, CancellationToken, Task<LocalApiResponse>>? updateTitle;
    private readonly RemoteApiRouter? router;
    private readonly byte[] token;
    private readonly int requestedPort;
    private readonly string bindHost;
    private readonly bool useTls;
    private readonly string? dataDirectory;
    private readonly SemaphoreSlim connectionSlots = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly Lock connectionGate = new();
    private readonly HashSet<Task> connections = [];
    private TcpListener? listener;
    private CancellationTokenSource? cancellation;
    private Task? acceptLoop;
    private X509Certificate2? certificate;
    private HashSet<IPAddress> allowedHostAddresses = [];
    private bool disposed;

    /// <summary>The environment variable that pins the loopback API port; unset/0 asks the OS for a free port.</summary>
    public const string PortVariable = "FORGE_API_PORT";

    public const int MaxHeaderBytes = 32 * 1024;
    public const int MaxBodyBytes = 1024 * 1024;

    public LocalApiServer(MainWindowViewModel viewModel, string token, int port = 0)
        : this(viewModel, token, LocalApiServerOptions.Loopback(port))
    {
    }

    internal LocalApiServer(MainWindowViewModel viewModel, string token, LocalApiServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(options);
        ValidateToken(token);
        bindHost = options.Host;
        requestedPort = options.Port;
        useTls = options.UseTls;
        dataDirectory = options.DataDirectory ?? viewModel.RemoteComposition.Paths.UserDataDirectory;
        this.token = Encoding.UTF8.GetBytes(token);
        router = new RemoteApiRouter(viewModel, token, dataDirectory, this);
    }

    internal LocalApiServer(
        Func<string, string?, string?, CancellationToken, Task<LocalApiResponse>> compact,
        string token,
        int port = 0)
        : this(compact, updateTitle: null, token, port)
    {
    }

    internal LocalApiServer(
        Func<string, string?, string?, CancellationToken, Task<LocalApiResponse>> compact,
        Func<string, string, CancellationToken, Task<LocalApiResponse>>? updateTitle,
        string token,
        int port = 0)
    {
        ArgumentNullException.ThrowIfNull(compact);
        ValidateToken(token);
        this.compact = compact;
        this.updateTitle = updateTitle;
        this.token = Encoding.UTF8.GetBytes(token);
        requestedPort = port;
        bindHost = "127.0.0.1";
    }

    private static void ValidateToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (token.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("The local API token must not contain whitespace.", nameof(token));
        }
    }

    public Uri? BaseUri { get; private set; }

    public int Port => BaseUri?.Port ?? 0;

    internal string? TlsFingerprint { get; private set; }

    public void Start()
    {
        if (listener is not null || disposed)
        {
            return;
        }

        var address = ResolveBindAddress(bindHost);
        var display = DisplayHost(address, bindHost);
        var displayHost = display.AddressFamily == AddressFamily.InterNetworkV6
            ? "[" + display + "]"
            : display.ToString();
        X509Certificate2? loadedCertificate = null;
        if (useTls)
        {
            var certificateDirectory = dataDirectory
                                       ?? throw new InvalidOperationException("TLS requires the API data directory.");
            loadedCertificate = RemoteTlsCertificate.LoadOrCreate(certificateDirectory);
        }

        var probe = new TcpListener(address, requestedPort);
        try
        {
            probe.Start();
        }
        catch (SocketException exception)
        {
            probe.Stop();
            loadedCertificate?.Dispose();
            throw new InvalidOperationException(
                $"The local Forge API could not bind {bindHost}:{requestedPort}: {exception.Message}",
                exception);
        }

        certificate = loadedCertificate;
        if (certificate is not null)
        {
            TlsFingerprint = RemoteTlsCertificate.Fingerprint(certificate);
        }

        allowedHostAddresses = [
            IPAddress.Loopback,
            IPAddress.IPv6Loopback,
            .. address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
                ? LocalInterfaceAddresses()
                : [address],
        ];
        listener = probe;
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        BaseUri = new Uri((useTls ? "https" : "http") + "://" + displayHost + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/");
        cancellation = new CancellationTokenSource();
        acceptLoop = Task.Run(() => AcceptAsync(probe, cancellation.Token), CancellationToken.None);
    }

    private static IEnumerable<IPAddress> LocalInterfaceAddresses()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                yield return unicast.Address;
            }
        }
    }

    /// <summary>
    /// The host a printed URL and pairing URI advertise: the configured bind host for a specific address, or the first
    /// non-loopback interface address when the server listens on every interface (loopback when none is reachable).
    /// </summary>
    private static IPAddress DisplayHost(IPAddress address, string bindHost)
    {
        if (!address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
        {
            return address;
        }

        if (IPAddress.TryParse(bindHost, out var explicitAddress))
        {
            return explicitAddress;
        }

        foreach (var candidate in LocalInterfaceAddresses())
        {
            if (candidate.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(candidate))
            {
                return candidate;
            }
        }

        return IPAddress.Loopback;
    }

    private static IPAddress ResolveBindAddress(string host)
    {
        if (IPAddress.TryParse(host, out var parsed))
        {
            return parsed;
        }

        return host.Trim().ToLowerInvariant() switch
        {
            "localhost" => IPAddress.Loopback,
            "*" or "any" or "0.0.0.0" => IPAddress.Any,
            _ => throw new InvalidOperationException($"The API bind host '{host}' is not an IP address or 'localhost'."),
        };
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

    internal readonly record struct RequestOutcome(RemoteHttpResponse Response, bool UnreadInput);

    private static RemoteHttpResponse ToRemote(LocalApiResponse response) =>
        RemoteHttpResponse.Json(response.Status, response.Json);

    private static RemoteHttpResponse RemoteError(int status, string tag, string message) =>
        ToRemote(Error(status, tag, message));

    private async Task ServeAsync(TcpClient client, CancellationToken serverToken)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var source = client.Client.RemoteEndPoint is IPEndPoint endpoint
                    ? endpoint.Address.ToString()
                    : "unknown";
                await using var rawStream = client.GetStream();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                attempt.CancelAfter(RequestTimeout);
                Stream stream = rawStream;
                SslStream? ssl = null;
                if (certificate is not null)
                {
                    ssl = new SslStream(rawStream, leaveInnerStreamOpen: true);
                    await ssl.AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions
                        {
                            ServerCertificate = certificate,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        },
                        attempt.Token).ConfigureAwait(false);
                    stream = ssl;
                }

                try
                {
                    RemoteHttpResponse response;
                    var unreadInput = false;
                    try
                    {
                        var outcome = await HandleRequestAsync(stream, source, attempt.Token).ConfigureAwait(false);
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
                        response = RemoteError(408, "RequestTimeoutError", "The request timed out.");
                        unreadInput = true;
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException and not IOException and not SocketException)
                    {
                        AppLogs.Session.ZLogError(exception, $"local API request failed");
                        response = RemoteError(500, "InternalError", "The request failed.");
                        unreadInput = true;
                    }

                    if (response.StreamBody is not null)
                    {
                        await WriteStreamingResponseAsync(stream, response, serverToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteResponseAsync(stream, response, serverToken).ConfigureAwait(false);
                        if (unreadInput)
                        {
                            await DrainUnreadInputAsync(client.Client, stream, serverToken).ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    if (ssl is not null)
                    {
                        await ssl.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (serverToken.IsCancellationRequested || disposed)
            {
            }
            catch (AuthenticationException exception)
            {
                AppLogs.Session.ZLogWarning($"API TLS handshake failed: {exception.Message}");
            }
            catch (IOException)
            {
                // The client closed the connection before the reply could be written.
            }
            catch (SocketException)
            {
                // The client reset the connection; nothing is left to answer.
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogError(exception, $"local API request failed");
            }
        }
    }

    private async Task<RequestOutcome?> HandleRequestAsync(Stream stream, string source, CancellationToken ct)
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
                RemoteError(431, "InvalidRequestError", "Request headers are too large."),
                UnreadInput: true);
        }

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        var requestLine = lines[0].Split(' ', 3);
        if (requestLine.Length != 3 || !string.Equals(requestLine[2], "HTTP/1.1", StringComparison.Ordinal))
        {
            return new RequestOutcome(RemoteError(400, "InvalidRequestError", "Malformed HTTP request line."), UnreadInput: true);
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
                return new RequestOutcome(RemoteError(400, "InvalidRequestError", "Malformed HTTP header line."), UnreadInput: true);
            }

            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        if (!headers.TryGetValue("Host", out var host) || BaseUri is null || !IsHostAllowed(host))
        {
            return new RequestOutcome(
                RemoteError(403, "ForbiddenError", router is null ? "Host must be the loopback API address." : "Host must be a local API address."),
                UnreadInput: true);
        }

        string path;
        IReadOnlyList<string> segments;
        IReadOnlyDictionary<string, string> query;
        try
        {
            SplitTarget(target, out path, out segments, out query);
        }
        catch (UriFormatException)
        {
            return new RequestOutcome(RemoteError(400, "InvalidRequestError", "The request target is not valid."), UnreadInput: true);
        }

        var authExempt = router is not null && IsAuthExempt(method, segments);
        var remotePrincipal = default(RemotePrincipal);
        if (router is not null)
        {
            if (!authExempt)
            {
                if (!TryReadBearer(headers, out var presented))
                {
                    return new RequestOutcome(RemoteError(401, "UnauthorizedError", "A valid bearer token is required."), UnreadInput: true);
                }

                remotePrincipal = await router.AuthenticateAsync(presented, ct).ConfigureAwait(false);
                if (remotePrincipal is null)
                {
                    return new RequestOutcome(RemoteError(401, "UnauthorizedError", "A valid bearer token is required."), UnreadInput: true);
                }
            }
        }
        else if (!IsAuthorized(headers))
        {
            return new RequestOutcome(
                RemoteError(401, "UnauthorizedError", "A valid bearer token is required."),
                UnreadInput: true);
        }

        if (headers.ContainsKey("Transfer-Encoding"))
        {
            return new RequestOutcome(RemoteError(400, "InvalidRequestError", "'Transfer-Encoding' is not supported."), UnreadInput: true);
        }

        if (!TryReadContentLength(headers, out var contentLength))
        {
            return new RequestOutcome(
                RemoteError(400, "InvalidRequestError", "'Content-Length' is not a valid length."),
                UnreadInput: true);
        }

        var mediaUpload = router is not null && string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                          && segments.Count == 2 && segments[0] == "api" && segments[1] == "media";
        var bodyLimit = mediaUpload ? MaxMediaBodyBytes : MaxBodyBytes;
        if (contentLength > bodyLimit)
        {
            return new RequestOutcome(RemoteError(413, "InvalidRequestError", "Request body is too large."), UnreadInput: true);
        }

        if (contentLength > 0 && !mediaUpload && !IsJsonContentType(headers))
        {
            return new RequestOutcome(
                RemoteError(415, "InvalidRequestError", "'Content-Type' must be application/json."),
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

        ct.ThrowIfCancellationRequested();
        if (router is not null)
        {
            remotePrincipal ??= new RemotePrincipal("anonymous", "Anonymous", Forge.Abstractions.RemoteDeviceScopes.None, IsLocalToken: false);
            var request = new RemoteApiRequest(method, path, segments, query, headers, body, remotePrincipal, source, ct);
            var response = await router.HandleAsync(request).ConfigureAwait(false);
            return new RequestOutcome(response, UnreadInput: false);
        }

        var delegatePath = path;
        if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
            && TryParseCompactRoute(delegatePath, out var sessionId))
        {
            if (!TryParseCompactBody(body, out var inputId, out var delivery, out var error))
            {
                return new RequestOutcome(RemoteError(400, "InvalidRequestError", error), UnreadInput: false);
            }

            var response = await Dispatcher.UIThread
                .InvokeAsync(() => compact!(sessionId, inputId, delivery, ct))
                .ConfigureAwait(false);
            return new RequestOutcome(ToRemote(response), UnreadInput: false);
        }

        if (string.Equals(method, "PATCH", StringComparison.OrdinalIgnoreCase)
            && TryParseSessionRoute(delegatePath, out var updatedSessionId)
            && updateTitle is { } update)
        {
            if (!TryParseUpdateTitleBody(body, out var title, out var updateError))
            {
                return new RequestOutcome(RemoteError(400, "InvalidRequestError", updateError), UnreadInput: false);
            }

            var response = await Dispatcher.UIThread
                .InvokeAsync(() => update(updatedSessionId, title, ct))
                .ConfigureAwait(false);
            return new RequestOutcome(ToRemote(response), UnreadInput: false);
        }

        return new RequestOutcome(RemoteError(404, "NotFoundError", "Not found."), UnreadInput: false);
    }

    private bool IsHostAllowed(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (router is null)
        {
            return BaseUri is not null && string.Equals(host, $"127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase);
        }

        string hostPart = host;
        string? portText = null;
        if (host.StartsWith('['))
        {
            var close = host.IndexOf(']');
            if (close <= 0)
            {
                return false;
            }

            hostPart = host[1..close];
            if (close + 1 < host.Length)
            {
                if (host[close + 1] != ':')
                {
                    return false;
                }

                portText = host[(close + 2)..];
            }
        }
        else if (host.Count(static character => character == ':') == 1)
        {
            var colon = host.LastIndexOf(':');
            hostPart = host[..colon];
            portText = host[(colon + 1)..];
        }

        if (portText is null)
        {
            // The server listens on a non-default port, so a Host without it names a different origin (DNS rebinding).
            return false;
        }

        if (!int.TryParse(portText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsedPort) || parsedPort != Port)
        {
            return false;
        }

        if (hostPart.Length == 0)
        {
            return false;
        }

        if (string.Equals(hostPart, bindHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(hostPart, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return allowedHostAddresses.Contains(IPAddress.Loopback) || allowedHostAddresses.Contains(IPAddress.IPv6Loopback);
        }

        return IPAddress.TryParse(hostPart, out var address) && allowedHostAddresses.Contains(address);
    }

    private static bool IsAuthExempt(string method, IReadOnlyList<string> segments) =>
        segments.Count == 2
        && segments[0] == "api"
        && ((string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && segments[1] == "pair")
            || (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && segments[1] == "health"));

    private static void SplitTarget(
        string target,
        out string path,
        out IReadOnlyList<string> segments,
        out IReadOnlyDictionary<string, string> query)
    {
        var queryIndex = target.IndexOf('?');
        path = queryIndex >= 0 ? target[..queryIndex] : target;
        var list = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            list.Add(Uri.UnescapeDataString(part));
        }

        segments = list;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (queryIndex >= 0)
        {
            foreach (var pair in target[(queryIndex + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = pair.IndexOf('=');
                var rawKey = equals >= 0 ? pair[..equals] : pair;
                var rawValue = equals >= 0 ? pair[(equals + 1)..] : string.Empty;
                var key = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
                if (key.Length > 0)
                {
                    values[key] = Uri.UnescapeDataString(rawValue.Replace('+', ' '));
                }
            }
        }

        query = values;
    }

    private static bool TryReadBearer(Dictionary<string, string> headers, out string token)
    {
        token = string.Empty;
        if (!headers.TryGetValue("Authorization", out var value)
            || !value.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        token = value[BearerPrefix.Length..].Trim();
        return token.Length > 0;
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

    private static async Task DrainUnreadInputAsync(Socket socket, Stream stream, CancellationToken serverToken)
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

    private static bool TryParseUpdateTitleBody(byte[] body, out string title, out string error)
    {
        title = string.Empty;
        error = string.Empty;
        if (body.Length == 0)
        {
            error = "The request body must be a JSON object with a 'title' string.";
            return false;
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

            if (!root.TryGetProperty("title", out var titleElement) || titleElement.ValueKind != JsonValueKind.String)
            {
                error = "'title' must be a string (empty to regenerate the title).";
                return false;
            }

            title = titleElement.GetString() ?? string.Empty;
            return true;
        }
        catch (JsonException exception)
        {
            error = $"The request body is not valid JSON: {exception.Message}";
            return false;
        }
    }

    private static bool TryParseSessionRoute(string target, out string sessionId)
    {
        sessionId = string.Empty;
        var path = target;
        var query = path.IndexOf('?');
        if (query >= 0)
        {
            path = path[..query];
        }

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3
            || !string.Equals(parts[0], "api", StringComparison.Ordinal)
            || !string.Equals(parts[1], "session", StringComparison.Ordinal))
        {
            return false;
        }

        sessionId = Uri.UnescapeDataString(parts[2]);
        return sessionId.Length > 0;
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

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        408 => "Request Timeout",
        409 => "Conflict",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "OK",
    };

    private static async Task WriteResponseAsync(Stream stream, RemoteHttpResponse response, CancellationToken ct)
    {
        var bytes = response.Body;
        var builder = new StringBuilder();
        builder.Append("HTTP/1.1 ").Append(response.Status.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append(' ').Append(ReasonPhrase(response.Status)).Append("\r\n");
        builder.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
        builder.Append("Content-Length: ").Append(bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("\r\n");
        var hasAuthenticate = false;
        if (response.Headers is { Count: > 0 } headers)
        {
            foreach (var pair in headers)
            {
                if (string.Equals(pair.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pair.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pair.Key, "Connection", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(pair.Key, "WWW-Authenticate", StringComparison.OrdinalIgnoreCase))
                {
                    hasAuthenticate = true;
                }

                builder.Append(pair.Key).Append(": ").Append(pair.Value).Append("\r\n");
            }
        }

        if (response.Status == 401 && !hasAuthenticate)
        {
            builder.Append("WWW-Authenticate: Bearer\r\n");
        }

        builder.Append("Connection: close\r\n\r\n");
        var header = Encoding.ASCII.GetBytes(builder.ToString());
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteStreamingResponseAsync(Stream stream, RemoteHttpResponse response, CancellationToken ct)
    {
        var builder = new StringBuilder();
        builder.Append("HTTP/1.1 ").Append(response.Status.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append(' ').Append(ReasonPhrase(response.Status)).Append("\r\n");
        builder.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
        if (response.Headers is { Count: > 0 } headers)
        {
            foreach (var pair in headers)
            {
                if (string.Equals(pair.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pair.Key, "Connection", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                builder.Append(pair.Key).Append(": ").Append(pair.Value).Append("\r\n");
            }
        }

        builder.Append("Connection: close\r\n\r\n");
        var header = Encoding.ASCII.GetBytes(builder.ToString());
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        if (response.StreamBody is { } body)
        {
            await body(stream, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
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

    internal static LocalApiResponse SessionTitleResponse(string sessionId, string title, string? titleSource)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("data");
            writer.WriteString("sessionID", sessionId);
            writer.WriteString("title", title);
            if (titleSource is not null)
            {
                writer.WriteString("titleSource", titleSource);
            }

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
        var cert = certificate;
        certificate = null;
        Task[] pending;
        lock (connectionGate)
        {
            pending = [.. connections];
            connections.Clear();
        }

        _ = FinishDisposeAsync(accept, pending, cts, router, cert);
    }

    private static async Task FinishDisposeAsync(
        Task? accept,
        Task[] pending,
        CancellationTokenSource? cts,
        RemoteApiRouter? router,
        X509Certificate2? certificate)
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
            router?.Dispose();
            certificate?.Dispose();
            // Dispose the source only after every in-flight request has observed its cancellation and unwound.
            cts?.Dispose();
        }
    }
}
