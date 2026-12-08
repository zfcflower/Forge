using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>
/// Where Google's model endpoints live, for both shapes one protocol serves. The Gemini API addresses a model as
/// <c>{baseUrl}/models/{model}</c>; Vertex AI addresses it as
/// <c>https://{location}-aiplatform.googleapis.com/v1/projects/{project}/locations/{location}/publishers/google/models/{model}</c>.
/// The wire format of the two is identical, so this is the only place the difference exists — the adapter builds its request
/// path from here and the model listing reads its root from here.
/// </summary>
public static class GoogleEndpoints
{
    /// <summary>The Gemini API's root, the base URL the Google Gemini preset is configured with.</summary>
    public const string GeminiBaseUrl = "https://generativelanguage.googleapis.com/v1beta";

    /// <summary>
    /// The address the Vertex AI preset shows and stores. It is a label rather than an endpoint: the host a request really
    /// goes to carries the region, so this constant never reaches the wire on its own.
    /// </summary>
    public const string VertexBaseUrl = "https://aiplatform.googleapis.com";

    /// <summary>What the region's DNS label continues with in a Vertex host.</summary>
    private const string HostLabelSuffix = "-aiplatform";

    /// <summary>The domain that label hangs below.</summary>
    private const string HostDomain = ".googleapis.com";

    /// <summary>The whole suffix a region carries, label and domain together.</summary>
    private const string HostSuffix = HostLabelSuffix + HostDomain;

    /// <summary>The longest a DNS label may be. The region's label is the value plus <see cref="HostLabelSuffix"/>.</summary>
    private const int MaxLabelLength = 63;

    /// <summary>The version segment Vertex's model paths carry.</summary>
    public const string VertexApiVersion = "v1";

    /// <summary>The version segment Vertex's model <em>listing</em> carries; the publisher catalogue is published under it.</summary>
    public const string VertexListingApiVersion = "v1beta1";

    /// <summary>
    /// Whether a value is a region Google builds a host from: a region identifier such as <c>us-central1</c>,
    /// <c>europe-west4</c> or <c>asia-northeast1</c>, the multi-region <c>us</c>/<c>eu</c>, or the <c>global</c> pseudo-region.
    /// The value is interpolated into a hostname, so anything that could steer the request elsewhere — a dot, a port, a path,
    /// a query, an <c>@</c> — is refused here rather than trusted to a URL parser. Length is checked against the label the
    /// value becomes rather than against a limit of its own: the region is the first DNS label, and a label longer than the
    /// DNS maximum builds a host that no resolver accepts.
    /// </summary>
    public static bool IsValidLocation(string? location)
    {
        var trimmed = location?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxLabelLength - HostLabelSuffix.Length)
        {
            return false;
        }

        if (trimmed[0] == '-' || trimmed[^1] == '-')
        {
            return false;
        }

        foreach (var character in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character != '-')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The host one location's traffic goes to, or false when the value is not a region identifier. The editor's hint asks
    /// while the user types, so it must be able to ask about a value that is not one yet.
    /// </summary>
    public static bool TryHost(string? location, out string host)
    {
        host = string.Empty;
        if (!IsValidLocation(location))
        {
            return false;
        }

        var trimmed = location!.Trim();
        host = string.Equals(trimmed, "global", StringComparison.OrdinalIgnoreCase)
            ? HostSuffix[1..]
            : trimmed.ToLowerInvariant() + HostSuffix;
        return true;
    }

    /// <summary>
    /// The root a model request path hangs below: the configured base URL for the Gemini API, and the publisher root for
    /// Vertex, whose project and location both have to be there. A Vertex entry saved without one of them fails here rather
    /// than at a host derived from half an address.
    /// </summary>
    /// <exception cref="ProviderException">A Vertex provider is missing its project or its location, or the location is not
    /// a region identifier.</exception>
    public static string ModelRoot(string? baseUrl, GoogleWire? vertex) =>
        vertex is null ? Base(baseUrl) : PublisherRoot(vertex, VertexApiVersion);

    /// <summary>
    /// The root a model <em>listing</em> hangs below. Same split as <see cref="ModelRoot"/>, at the version the publisher
    /// catalogue is served under.
    /// </summary>
    public static string ListingRoot(string? baseUrl, GoogleWire? vertex) =>
        vertex is null ? Base(baseUrl) : PublisherRoot(vertex, VertexListingApiVersion);

    private static string PublisherRoot(GoogleWire vertex, string apiVersion)
    {
        if (string.IsNullOrWhiteSpace(vertex.Project) || string.IsNullOrWhiteSpace(vertex.Location))
        {
            throw new ProviderException(
                "Google Vertex AI needs both a project and a location, and one of them is empty. Set them on the provider.",
                retryable: false);
        }

        // The location becomes part of the hostname, so it is checked before it is used: an unchecked value would be able to
        // send the request (and the key in its header) to a host of the user's text rather than Google's.
        if (!TryHost(vertex.Location, out var host))
        {
            throw new ProviderException(
                $"Google Vertex AI's location '{vertex.Location}' is not a region identifier such as us-central1.",
                retryable: false);
        }

        return string.Concat(
            "https://",
            host,
            "/",
            apiVersion,
            "/projects/",
            Uri.EscapeDataString(vertex.Project.Trim()),
            "/locations/",
            Uri.EscapeDataString(vertex.Location.Trim()),
            "/publishers/google");
    }

    private static string Base(string? baseUrl)
    {
        var trimmed = baseUrl?.Trim().TrimEnd('/');
        return string.IsNullOrEmpty(trimmed)
            ? throw new ProviderException("BaseUrl is not configured.", retryable: false)
            : trimmed;
    }
}