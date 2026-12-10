using System.Net;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>
/// Builds the <see cref="HttpClient"/> the streaming providers expect: the whole-response timeout is
/// disabled so it cannot cut a long body mid-stream; liveness is enforced per stream read through
/// <see cref="HttpChatProvider.IdleTimeout"/> instead.
/// </summary>
public static class ProviderHttpClient
{
    public static HttpClient Create(HttpMessageHandler? handler = null) =>
        new(handler ?? new HttpClientHandler())
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

    /// <summary>
    /// The application's streaming client: routed through <paramref name="network"/> (resolver and proxy read per connection)
    /// with no automatic decompression (so SSE frames are never buffered behind a gzip/brotli block).
    /// </summary>
    public static HttpClient Create(INetworkStack network)
    {
        ArgumentNullException.ThrowIfNull(network);
        return Create(network.CreateHandler(new NetworkHandlerOptions()));
    }

    /// <summary>
    /// A non-streaming metadata client over the same <paramref name="network"/> stack with automatic HTTP decompression
    /// enabled (for large JSON payloads such as <c>/models</c> listings and the <c>models.dev</c> catalog).
    /// </summary>
    public static HttpClient CreateCompressed(INetworkStack network)
    {
        ArgumentNullException.ThrowIfNull(network);
        return Create(network.CreateHandler(new NetworkHandlerOptions
        {
            AutomaticDecompression = DecompressionMethods.All,
        }));
    }
}
