using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Logging;

namespace Forge.Core.Providers;

/// <summary>HTTP + SSE plumbing shared by the built-in streaming providers.</summary>
public abstract class HttpChatProvider : IChatProvider, IMediaMaterializingChatProvider
{
    private const int MaxErrorBodyLength = 4096;
    private static readonly TimeSpan MaxErrorBodyTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How long one stream read may wait for the next chunk before the turn is treated as stalled.</summary>
    public static TimeSpan DefaultIdleTimeout => TimeSpan.FromSeconds(120);

    internal const string DisableGzipVariable = "FORGE_DISABLE_GZIP";

    private const long FastGzipThreshold = 2 * 1024 * 1024;

    private readonly ProviderConfig _config;
    private readonly HttpClient _http;
    private readonly ProviderOptions _options;
    private readonly bool _gzipRequestBody;
    private TimeSpan _idleTimeout;

    protected HttpChatProvider(
        ProviderConfig config,
        HttpClient http,
        TimeSpan? idleTimeout = null,
        ProviderOptions? options = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(http);
        _config = config;
        _http = http;
        _options = options ?? ProviderOptions.Default;
        _gzipRequestBody = _options.RequestGzip
                           ?? DefaultRequestGzip(config.Id, config.BaseUrl, Environment.GetEnvironmentVariable(DisableGzipVariable));
        _idleTimeout = ValidateIdleTimeout(idleTimeout ?? DefaultIdleTimeout);
        Time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// OpenCode's default request encoding: gzip for the opencode and opencode-go providers on opencode.ai, plain JSON
    /// everywhere else. <paramref name="disabled"/> is the value of <see cref="DisableGzipVariable"/>.
    /// </summary>
    internal static bool DefaultRequestGzip(string? providerId, string? baseUrl, string? disabled)
    {
        if (string.Equals(disabled, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(disabled, "true", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(providerId, "opencode", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(providerId, "opencode-go", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return uri.Host.Equals("opencode.ai", StringComparison.OrdinalIgnoreCase)
               || uri.Host.EndsWith(".opencode.ai", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The clock a read loop stamps its stream with (<see cref="MessageCompleted.StreamElapsed"/>): the system clock, unless
    /// a test hands over its own so the measurement is a known span rather than a window the wall clock has to land in.
    /// </summary>
    protected TimeProvider Time { get; }

    /// <summary>The wire switches this provider was created with, including where usage records go.</summary>
    protected ProviderOptions Options => _options;

    /// <summary>Per-endpoint HTTP/2 → HTTP/1.1 automatic fallback tracker; replaceable in tests.</summary>
    internal HttpProtocolFallback ProtocolFallback { get; init; } = HttpProtocolFallback.Shared;

    public string Id => _config.Id;

    /// <summary>
    /// Maximum time to wait for the next chunk of the response body. Use <see cref="Timeout.InfiniteTimeSpan"/>
    /// to disable. Expiry is retryable and distinct from caller cancellation.
    /// </summary>
    public TimeSpan IdleTimeout
    {
        get => _idleTimeout;
        set => _idleTimeout = ValidateIdleTimeout(value);
    }

    protected abstract string Endpoint { get; }

    protected HttpClient Http => _http;

    protected ProviderConfig Config => _config;

    protected abstract void ApplyAuth(HttpRequestMessage request);

    private protected abstract ChunkedBuffer BuildBody(ChatRequest request);

    protected abstract IAsyncEnumerable<ChatStreamEvent> ParseAsync(SseReader reader, CancellationToken ct);

    /// <summary>
    /// Builds, encodes and sends one request, retrying a degraded shape when the provider refused part of it. Runs with
    /// its own non-iterator frame so the serialized request buffers and the request message are released before the
    /// caller starts streaming the SSE response instead of staying pinned in the async iterator state machine.
    /// </summary>
    private async Task<(HttpResponseMessage Response, int Degrades, Uri RequestUri, HttpProtocolFallback.ProtocolAttempt Protocol)> SendWithDegradeAsync(ChatRequest request, CancellationToken ct)
    {
        // Validate the bounded external media references here, after the request has been shaped. The body writer streams
        // the stored bytes straight into the wire format, so no per-request copy of the base64 payload is retained.
        request = ProviderRequestShaper.PrepareProviderMediaRequest(request, ct);
        var targetUri = BuildUri(request);
        var body = BuildBody(request);
        var degrades = 0;
        for (var attemptNumber = 1; ; attemptNumber++)
        {
            // Non-pooled ChunkedBuffer is never disposed here: under HTTP/2 the transport may still be streaming
            // the request body after ResponseHeadersRead returns, and Dispose clears its chunk list.
            var (encodedBody, gzip) = await EncodeBodyAsync(body, ct).ConfigureAwait(false);
            var protocol = ProtocolFallback.Acquire(targetUri, allowProbe: true);
            try
            {
                using var message = CreateRequest(encodedBody, request, uri: targetUri, gzip: gzip, version: protocol.Version);
#if DEBUG
                // Debug builds always keep this attempt's bytes. Nothing of this survives into Release: the
                // type and every call below are compiled out, so a shipped binary has no capture call to skip.
                using var wire = WireDump.Start(message, body, Config.Id, degrades + 1, degrades > 0);
#endif
                try
                {
                    var response = await SendAsync(message, ct).ConfigureAwait(false);
#if DEBUG
                    wire?.Response(response);
#endif
                    return (response, degrades, targetUri, protocol);
                }
                catch (ProviderException failure) when (degrades < MaxDegrades && CanDegrade(failure))
                {
                    // The server refused part of the shape rather than the request: drop it and send once more, then remember for the
                    // rest of the process that this provider does not accept it.
                    ProtocolFallback.ReleaseProbe(targetUri, protocol);
#if DEBUG
                    wire?.Failed(failure);
#endif
                    degrades++;
                    Degrade();
                    body = BuildBody(request);
                }
#if DEBUG
                catch (Exception exception)
                {
                    wire?.Failed(exception);
                    throw;
                }
#endif
            }
            catch
            {
                ProtocolFallback.ReleaseProbe(targetUri, protocol);
                throw;
            }
        }
    }

    /// <summary>
    /// The account usage windows this response reported, if its protocol has such a meter. Read once per response, before the
    /// body, and attached to the turn's <see cref="MessageCompleted"/> and — when the request was rejected — to the
    /// <see cref="ProviderException"/>. The base reads the generic <c>x-ratelimit-*</c> family (OpenAI and most compatible
    /// servers send it on every response), which the local budget calibrates from; a protocol with its own meter overrides
    /// this. Null means the response reported no meter at all, which is not the same as an account with an empty window.
    /// </summary>
    protected virtual ProviderRateLimit? ReadRateLimit(HttpResponseMessage response) =>
        RateLimitHeaders.ReadRateLimit(response.Headers, Options.Time.GetUtcNow());

    /// <summary>
    /// Headers that need the request rather than the provider (a session id, for one). Applied after the credential and
    /// before the user's own headers, so a configured header still wins.
    /// </summary>
    protected virtual void ApplyRequestHeaders(HttpRequestMessage message, ChatRequest request)
    {
    }

    /// <summary>Query string appended to the endpoint, empty unless the protocol's real client always sends one.</summary>
    protected virtual string EndpointQuery => string.Empty;

    /// <summary>
    /// Whether a failure means the request asked for more than the server offers and should be sent once more in a reduced shape
    /// (a beta the account does not accept, for one). At most <see cref="MaxDegrades"/> per request, because a refusal names one
    /// field at a time; a failure after that is a real error.
    /// </summary>
    protected virtual bool CanDegrade(ProviderException failure) => false;

    /// <summary>Called once before the downgraded resend, so the adapter can drop whatever the server refused.</summary>
    protected virtual void Degrade()
    {
    }

    /// <summary>A sentence explaining the downgrade, attached to the turn's completion for the shell to show; null when not degraded.</summary>
    protected virtual string? DegradationNotice => null;

    protected const int MaxDegrades = 4;

    public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var (response, degrades, requestUri, protocol) = await SendWithDegradeAsync(request, ct).ConfigureAwait(false);

        using var lease = response;
        var responseVersion = response.Version;
        var rateLimit = ReadRateLimit(response);
        var notice = degrades > 0 ? DegradationNotice : null;
        var protocolSettled = false;
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var idle = new IdleTimeoutStream(stream, _idleTimeout, Time, responseVersion);
            await using (idle.ConfigureAwait(false))
            {
                var reader = new SseReader(idle);
                await using var enumerator = ParseAsync(reader, ct).GetAsyncEnumerator(ct);
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (ProviderException ex)
                    {
                        if (ProviderErrors.TransportError(ex.InnerException) is { } err and (HttpRequestError.ResponseEnded or HttpRequestError.HttpProtocolError))
                        {
                            ProtocolFallback.ReportStreamTransportFailure(requestUri, responseVersion, protocol, err);
                            protocolSettled = true;
                        }

                        throw;
                    }

                    if (!moved)
                    {
                        break;
                    }

                    var evt = enumerator.Current;
                    yield return evt is MessageCompleted completed && (rateLimit is not null || notice is not null)
                        ? completed with { RateLimit = rateLimit ?? completed.RateLimit, Notice = notice }
                        : evt;
                }
            }

            ProtocolFallback.ReportStreamCompleted(requestUri, responseVersion, protocol);
            protocolSettled = true;
        }
        finally
        {
            if (!protocolSettled)
            {
                ProtocolFallback.ReleaseProbe(requestUri, protocol);
            }
        }
    }

    /// <summary>Reads one UTF-8 SSE event without materialising an intermediate string, translating transport failures into retryable provider errors.</summary>
    private protected async ValueTask<SseUtf8Event?> ReadUtf8EventAsync(SseReader reader, CancellationToken ct)
    {
        try
        {
            return await reader.ReadUtf8Async(ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            // Silence with not one byte read is the same outcome as a header phase that never answered: the idle window is
            // the request's whole allowance for it, so the retry layer must not buy another one on another attempt.
            var silent = reader.BaseStream is IdleTimeoutStream stats && stats.BytesRead == 0;
            throw new ProviderException(FormatStreamError("stream idle timeout", reader), retryable: true, inner: ex)
            {
                HeaderTimeout = silent,
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderException(FormatStreamError("response stream timed out", reader), retryable: true);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new ProviderException(FormatStreamError("response stream failed", reader, DescribeTransportFailure(ex)), retryable: true, inner: ex);
        }
    }

    private protected JsonDocument ParseUtf8Chunk(ReadOnlyMemory<byte> data)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data);
        }
        catch (JsonException ex)
        {
            throw Malformed(Encoding.UTF8.GetString(data.Span), ex);
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw Malformed(Encoding.UTF8.GetString(data.Span));
        }

        return document;
    }

    private protected ProviderException Malformed(ReadOnlySpan<byte> payload) =>
        Malformed(Encoding.UTF8.GetString(payload));

    private string FormatStreamError(string headline, SseReader reader, string? detail = null)
    {
        var context = StreamContext(reader);
        if (detail is not null)
        {
            return context.Length > 0
                ? $"{Id}: {headline} ({context}): {detail}"
                : $"{Id}: {headline}: {detail}";
        }

        return context.Length > 0
            ? $"{Id}: {headline} ({context})."
            : $"{Id}: {headline}.";
    }

    private static string StreamContext(SseReader reader)
    {
        if (reader.BaseStream is not IdleTimeoutStream stats)
        {
            return string.Empty;
        }

        var isHttp2 = stats.ResponseVersion?.Major >= 2;
        var elapsed = stats.Elapsed.TotalSeconds;
        if (stats.BytesRead == 0)
        {
            return isHttp2
                ? string.Create(CultureInfo.InvariantCulture, $"after {elapsed:0.0}s, 0 bytes, HTTP/2")
                : string.Create(CultureInfo.InvariantCulture, $"after {elapsed:0.0}s, 0 bytes");
        }

        var sinceLast = stats.SinceLastRead.TotalSeconds;
        return isHttp2
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"after {elapsed:0.0}s, {sinceLast:0.0}s since last chunk, {stats.BytesRead} bytes, HTTP/2")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"after {elapsed:0.0}s, {sinceLast:0.0}s since last chunk, {stats.BytesRead} bytes");
    }

    /// <summary>
    /// A transport failure in words that say what happened, because the framework's own message is a resource key in a
    /// release build (<c>UseSystemResourceKeys</c> strips the texts) and names a resource rather than the cause even
    /// when it is readable. The framework's code (and any underlying socket or HTTP/2 protocol error code) stays on the line.
    /// </summary>
    private protected static string DescribeTransportFailure(Exception ex)
    {
        var error = ProviderErrors.TransportError(ex) ?? HttpRequestError.Unknown;
        var words = error switch
        {
            HttpRequestError.ResponseEnded => "the endpoint closed the connection before the response was complete",
            HttpRequestError.NameResolutionError => "the host name could not be resolved",
            HttpRequestError.ConnectionError => "the connection could not be established",
            HttpRequestError.SecureConnectionError => "the TLS handshake failed",
            HttpRequestError.ProxyTunnelError => "the proxy refused the tunnel",
            HttpRequestError.HttpProtocolError => "the endpoint broke the HTTP protocol",
            HttpRequestError.VersionNegotiationError => "no HTTP version could be agreed with the endpoint",
            HttpRequestError.InvalidResponse => "the endpoint sent a malformed response",
            HttpRequestError.ConfigurationLimitExceeded => "the response exceeded a configured limit",
            HttpRequestError.UserAuthenticationError => "the proxy rejected the credentials",
            HttpRequestError.ExtendedConnectNotSupported => "the endpoint does not support extended CONNECT",
            _ => null,
        };
        if (words is null)
        {
            return ex.Message;
        }

        for (var current = ex.InnerException; current is not null; current = current.InnerException)
        {
            if (current is System.Net.Sockets.SocketException socket)
            {
                return $"{words} ({error}, {socket.SocketErrorCode})";
            }

            if (current is HttpProtocolException protocol)
            {
                return $"{words} ({error}, HTTP/2 0x{protocol.ErrorCode:x})";
            }
        }

        return $"{words} ({error})";
    }

    private static TimeSpan ValidateIdleTimeout(TimeSpan value)
    {
        if (value != Timeout.InfiniteTimeSpan && value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                "The idle timeout must be positive or Timeout.InfiniteTimeSpan.");
        }

        return value;
    }

    /// <summary>
    /// The stream body ended - a clean end of response, not a transport fault - without the event that completes its protocol
    /// (a finish reason, a stop event, <c>[DONE]</c>). The context says how much had arrived and when, because only that
    /// separates an endpoint that hung up mid-answer from one that closed before saying anything.
    /// </summary>
    protected ProviderException Truncated(SseReader reader) =>
        new(FormatStreamError("response stream ended before the turn completed", reader), retryable: true);

    protected ProviderException Malformed(string payload, Exception? inner = null) =>
        new($"{Id}: malformed stream payload: {payload}", retryable: false, inner: inner);

    private protected HttpRequestMessage CreateRequest(
        ChunkedBuffer body, ChatRequest request, Uri? uri = null, bool gzip = false, Version? version = null)
    {
        var targetUri = uri ?? BuildUri(request);
        var chosenVersion = version ?? ProtocolFallback.Acquire(targetUri, allowProbe: false).Version;
        var message = new HttpRequestMessage(HttpMethod.Post, targetUri)
        {
            Content = body.ToContent(),
            Version = chosenVersion,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        if (gzip)
        {
            message.Content.Headers.ContentEncoding.Add("gzip");
        }
        ApplyAuth(message);
        ApplyRequestHeaders(message, request);

        if (_config.Headers is { Count: > 0 } headers)
        {
            // The routing key is the session lineage root, so a handover or fork keeps the gateway cache shard;
            // the plain session id is the fallback for hosts that carry no lineage.
            ProviderHeaders.Apply(message, headers, request.CacheRoutingKey ?? request.SessionId);
        }

        return message;
    }

    /// <summary>Creates one request after applying the transport's request-body encoding.</summary>
    private protected async ValueTask<HttpRequestMessage> CreateRequestAsync(
        ChunkedBuffer body, ChatRequest request, Uri? uri, CancellationToken ct)
    {
        var encoded = await EncodeBodyAsync(body, ct).ConfigureAwait(false);
        return CreateRequest(encoded.Body, request, uri, encoded.Gzip);
    }

    /// <summary>
    /// Compresses the JSON body for providers that decode gzip. A compression failure is logged and sends plain JSON:
    /// compression is an optimization and must never fail the turn. Cancellation still propagates.
    /// </summary>
    private async ValueTask<(ChunkedBuffer Body, bool Gzip)> EncodeBodyAsync(ChunkedBuffer body, CancellationToken ct)
    {
        if (!_gzipRequestBody)
        {
            return (body, false);
        }

        try
        {
            var level = body.Utf16Length(FastGzipThreshold) > FastGzipThreshold ? CompressionLevel.Fastest : CompressionLevel.Optimal;
            return (await body.GzipAsync(level, ct).ConfigureAwait(false), true);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("provider", $"{Id}: gzip request body failed; sending plain JSON: {exception.Message}");
            return (body, false);
        }
    }

    /// <summary>
    /// The request URL: the base URL, the protocol's path segment and its query. A protocol that puts the model id in the
    /// path overrides this, because then the address depends on the request rather than on the provider alone.
    /// </summary>
    protected virtual Uri BuildUri(ChatRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var baseUrl = _config.BaseUrl?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
        {
            throw new ProviderException($"{Id}: BaseUrl is not configured.", retryable: false);
        }

        return new Uri($"{baseUrl}/{Endpoint}{EndpointQuery}", UriKind.Absolute);
    }

    private protected async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
    {
        HttpResponseMessage response;
        CancellationTokenSource? timerCts = null;
        CancellationTokenSource? linkedCts = null;
        var effectiveCt = ct;
        if (_idleTimeout != Timeout.InfiniteTimeSpan)
        {
            if (ReferenceEquals(Time, TimeProvider.System))
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedCts.CancelAfter(_idleTimeout);
            }
            else
            {
                timerCts = new CancellationTokenSource(_idleTimeout, Time);
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timerCts.Token);
            }

            effectiveCt = linkedCts.Token;
        }

        try
        {
            response = await _http
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, effectiveCt)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Marked as the silent phase: the window is the request's whole allowance for it, so the retry layer must not spend a
            // fresh one on another attempt.
            throw new ProviderException($"{Id}: request timed out.", retryable: true) { HeaderTimeout = true };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new ProviderException(
                $"{Id}: request failed: {DescribeTransportFailure(ex)}",
                retryable: ProviderErrors.IsRetryableTransportFailure(ex),
                inner: ex);
        }
        finally
        {
            linkedCts?.Dispose();
            timerCts?.Dispose();
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var status = response.StatusCode;
        var retryAfter = response.Headers.RetryAfter;
        var rateLimit = ReadRateLimit(response);
        using (response)
        {
            var text = await ReadErrorBodyAsync(response, _idleTimeout, Time, ct).ConfigureAwait(false);
            throw ProviderErrors.FromStatus(Id, status, text, retryAfter, rateLimit, ProviderErrors.ReadShouldRetry(response.Headers));
        }
    }

    private static async Task<string> ReadErrorBodyAsync(
        HttpResponseMessage response,
        TimeSpan idleTimeout,
        TimeProvider time,
        CancellationToken ct)
    {
        var bodyTimeout = idleTimeout == Timeout.InfiniteTimeSpan || idleTimeout > MaxErrorBodyTimeout
            ? MaxErrorBodyTimeout
            : idleTimeout;
        CancellationTokenSource? timerCts = null;
        CancellationTokenSource linkedCts;
        if (ReferenceEquals(time, TimeProvider.System))
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(bodyTimeout);
        }
        else
        {
            timerCts = new CancellationTokenSource(bodyTimeout, time);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timerCts.Token);
        }

        try
        {
            var token = linkedCts.Token;
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = new byte[MaxErrorBodyLength];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return total == 0 ? string.Empty : Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "<unreadable body>";
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return "<unreadable body>";
        }
        finally
        {
            linkedCts.Dispose();
            timerCts?.Dispose();
        }
    }
}
