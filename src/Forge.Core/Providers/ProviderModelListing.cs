using System.Globalization;
using System.Net;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>
/// What one provider's <c>/models</c> endpoint said: the model ids it serves, in the order the server listed them, and the
/// context window and prices it reported for whichever of them it knows. Metadata only holds models the server actually
/// described — a model with no reported window and no reported price simply has no entry.
/// </summary>
/// <remarks>
/// Both halves are read-only and are handed to the shell as-is, so a provider refresh can replace its whole view without
/// mutating what a running session already holds.
/// </remarks>
public sealed record ProviderModelList(
    IReadOnlyList<string> Ids,
    IReadOnlyDictionary<string, ModelMetadata> Metadata)
{
    /// <summary>No model reported: what a provider that does not support listing, or that returned none, means.</summary>
    public static ProviderModelList Empty { get; } = new([], new Dictionary<string, ModelMetadata>(StringComparer.Ordinal));
}

/// <summary>
/// Reads a provider's <c>GET {baseUrl}/models</c> listing. Discovery is the only way to learn the model ids a
/// gateway serves beyond the seeds a preset carries, so this is the one place where the app describes someone else's API.
/// </summary>
/// <remarks>
/// <para>
/// Authentication is the caller's job: it passes the headers it wants (an <c>Authorization</c> bearer, a gateway's own
/// key header) because the shape of the credential differs per provider and this class has no business knowing it.
/// </para>
/// <para>
/// The response shape is OpenAI's <c>{"data":[{"id":…}]}</c>. OpenRouter and several gateways add a context window
/// (<c>context_length</c>, <c>max_context_length</c>, or <c>top_provider.context_length</c>) and per-<em>token</em> prices
/// under <c>pricing</c>; the prices are scaled to the per-million unit the rest of the app uses. A provider that reports
/// neither is not an error — the model is simply listed with no metadata.
/// </para>
/// </remarks>
/// <summary>
/// The envelope one provider's model listing answers in. Three shapes cover every protocol Forge speaks: OpenAI's
/// <c>data</c> array (which most gateways copy), the Gemini API's <c>models</c> array, and the Vertex publisher catalogue's
/// <c>models</c> array, whose rows name a full resource path and include every publisher's models.
/// </summary>
public enum ModelListingShape
{
    /// <summary><c>{"data":[{"id":…}]}</c>: OpenAI, Anthropic and the gateways that copy them.</summary>
    OpenAi,

    /// <summary><c>{"models":[{"name":"models/…","inputTokenLimit":…}]}</c>: the Gemini API.</summary>
    Google,

    /// <summary><c>{"models":[{"name":"publishers/google/models/…"}]}</c>: the Vertex publisher catalogue.</summary>
    VertexPublisher,
}

public static class ProviderModelListing
{
    /// <summary>Model discovery runs off the turn's critical path; after this long the caller is better off with the seeds.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The page size asked of a protocol whose listing paginates by default. Anthropic answers twenty rows a page and Google
    /// fifty, so a caller that does not say otherwise would silently lose every model past the first page.
    /// </summary>
    private const string WholeCatalogQuery = "limit=1000";

    /// <summary>The page size Google's listings take; the same parameter name at both of its endpoints.</summary>
    private const string GoogleCatalogQuery = "pageSize=1000";

    /// <summary>
    /// How many pages a listing is followed through before it stops. A server that keeps handing back a token would
    /// otherwise turn one refresh into an unbounded walk.
    /// </summary>
    private const int MaxPages = 10;

    /// <summary>
    /// Where one provider's model list is read from, and which shape the answer has. A protocol whose message path carries a
    /// version segment lists under that same segment — Anthropic's is <c>/v1/models</c>, and its base therefore carries no
    /// version of its own — and it gets the whole catalogue in one page; Google addresses its catalogue per mode (the Gemini
    /// API's <c>models</c> beside the Vertex publisher's) and pages it; every other protocol lists at its own base and
    /// answers unpaginated.
    /// </summary>
    /// <param name="protocol">The provider's wire protocol.</param>
    /// <param name="baseUrl">The provider's API root, with or without a trailing slash; unused by a Vertex listing, whose
    /// address is derived from <paramref name="google"/>.</param>
    /// <param name="google">The project and location when the provider is Vertex AI; <c>null</c> for the Gemini API.</param>
    public static (string Root, string? Query, ModelListingShape Shape) ListRequest(
        ProviderProtocol protocol,
        string? baseUrl,
        GoogleWire? google = null)
    {
        if (protocol == ProviderProtocol.GoogleGemini)
        {
            return (GoogleEndpoints.ListingRoot(baseUrl, google), GoogleCatalogQuery,
                google is null ? ModelListingShape.Google : ModelListingShape.VertexPublisher);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (protocol != ProviderProtocol.Anthropic)
        {
            return (trimmed, null, ModelListingShape.OpenAi);
        }

        // A hand-edited base that already ends with the version segment is not doubled.
        var root = trimmed.EndsWith("/v1", StringComparison.Ordinal) ? trimmed : trimmed + "/v1";
        return (root, WholeCatalogQuery, ModelListingShape.OpenAi);
    }

    /// <summary>Fetches and parses one provider's model list, following its pages.</summary>
    /// <param name="baseUrl">The provider's API root, with or without a trailing slash; <c>/models</c> is appended.</param>
    /// <param name="headers">Headers to send (an existing header of the same name is replaced); may be null. A value that needs
    /// <c>{session}</c> is left out: a listing belongs to no session.</param>
    /// <param name="http">The client to use; its own timeout should be <see cref="Timeout.InfiniteTimeSpan"/> since the call enforces its own.</param>
    /// <param name="ct">Cancelling it cancels the call and is not reported as a timeout.</param>
    /// <param name="query">Query string for the listing (already encoded, without the <c>?</c>); <c>null</c> asks for no
    /// query at all. <see cref="ListRequest"/> says what each protocol needs.</param>
    /// <param name="shape">The answer's envelope; <see cref="ModelListingShape.OpenAi"/> when the caller does not say.</param>
    /// <exception cref="TimeoutException">The call did not finish within twenty seconds; the caller may retry.</exception>
    /// <exception cref="JsonException">The body is not JSON, or has none of the arrays its shape names.</exception>
    public static async Task<ProviderModelList> FetchAsync(
        string baseUrl,
        IReadOnlyDictionary<string, string>? headers,
        HttpClient http,
        CancellationToken ct,
        string? query = null,
        ModelListingShape shape = ModelListingShape.OpenAi,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(baseUrl);

        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("The base URL is empty.", nameof(baseUrl));
        }

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var metadata = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);

        string? pageToken = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var target = query is null ? trimmed + "/models" : trimmed + "/models?" + query;
            if (pageToken is { Length: > 0 } token)
            {
                target += (query is null ? "?" : "&") + "pageToken=" + Uri.EscapeDataString(token);
            }

            var targetUri = new Uri(target, UriKind.Absolute);
            try
            {
                using var response = await ProviderRetry.SendHttpAsync(
                    http,
                    () =>
                    {
                        var message = new HttpRequestMessage(HttpMethod.Get, targetUri)
                        {
                            Version = HttpVersion.Version20,
                            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                        };
                        if (headers is { Count: > 0 })
                        {
                            ProviderHeaders.Apply(message, headers, sessionId: null);
                        }

                        return message;
                    },
                    ProviderRetry.HttpMetadata,
                    timeout.Token,
                    time).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var document = await JsonDocument
                    .ParseAsync(stream, cancellationToken: timeout.Token)
                    .ConfigureAwait(false);
                pageToken = ReadPage(document.RootElement, shape, ids, seen, metadata);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out while fetching the provider model list.", ex);
            }

            if (string.IsNullOrEmpty(pageToken))
            {
                break;
            }
        }

        return new ProviderModelList(ids, metadata);
    }

    /// <summary>
    /// Reads one page into the accumulator and answers the token of the next one, or <c>null</c> when this was the last.
    /// </summary>
    private static string? ReadPage(
        JsonElement root,
        ModelListingShape shape,
        List<string> ids,
        HashSet<string> seen,
        Dictionary<string, ModelMetadata> metadata)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException(MissingDataMessage(shape));
        }

        if (!root.TryGetProperty(ArrayName(shape), out var data) || data.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException(MissingDataMessage(shape));
        }

        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = ModelId(item, shape);
            if (name is null || !Accepts(name, item, shape) || !seen.Add(name))
            {
                continue;
            }

            ids.Add(name);
            if (ReadMetadata(item, shape) is { IsKnown: true } reported)
            {
                metadata[name] = reported;
            }
        }

        return ProviderJson.Str(root, "nextPageToken");
    }

    /// <summary>The array a shape's page carries its models in.</summary>
    private static string ArrayName(ModelListingShape shape) => shape switch
    {
        ModelListingShape.Google or ModelListingShape.VertexPublisher => "models",
        _ => "data",
    };

    /// <summary>
    /// The model id as the rest of the app spells it. OpenAI-shaped rows carry it in <c>id</c>; both Google shapes name the
    /// model by its full resource path, which is only unique within its publisher, so the path's last segment is the id.
    /// </summary>
    private static string? ModelId(JsonElement item, ModelListingShape shape)
    {
        var raw = shape switch
        {
            ModelListingShape.Google or ModelListingShape.VertexPublisher =>
                ProviderJson.Str(item, "name") is { } path
                    ? path[(path.LastIndexOf('/') + 1)..]
                    : null,
            _ => ProviderJson.Str(item, "id") ?? ProviderJson.Str(item, "name"),
        };

        var trimmed = raw?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>
    /// Whether a listed model is one this adapter can drive. The Gemini API says so with <c>supportedGenerationMethods</c>;
    /// the Vertex publisher catalogue lists every publisher's every model, so only the text families are kept — an Imagen,
    /// Veo or embedding id would be offered in the picker and then fail the first turn.
    /// </summary>
    private static bool Accepts(string modelId, JsonElement item, ModelListingShape shape)
    {
        if (shape == ModelListingShape.VertexPublisher)
        {
            return modelId.StartsWith("gemini", StringComparison.OrdinalIgnoreCase)
                   || modelId.StartsWith("gemma", StringComparison.OrdinalIgnoreCase);
        }

        if (shape != ModelListingShape.Google)
        {
            return true;
        }

        if (!item.TryGetProperty("supportedGenerationMethods", out var methods)
            || methods.ValueKind != JsonValueKind.Array)
        {
            // Fail closed. The endpoint describes every row it lists, so a row that says nothing about its methods is not
            // evidence that it can answer a turn; letting it through would put an embedding or image model in the picker,
            // where the first send is the only thing that finds out.
            return false;
        }

        foreach (var method in methods.EnumerateArray())
        {
            if (method.ValueKind == JsonValueKind.String
                && string.Equals(method.GetString(), "generateContent", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The one message the caller distinguishes from a transport failure, so it names the missing array.</summary>
    private static string MissingDataMessage(ModelListingShape shape) =>
        $"The model list response must contain a '{ArrayName(shape)}' array.";

    /// <summary>
    /// The metadata a provider reported for one model. Only fields that are actually present are read, because the shape
    /// differs per gateway; anything absent stays unknown instead of becoming a zero.
    /// </summary>
    private static ModelMetadata? ReadMetadata(JsonElement item, ModelListingShape shape)
    {
        if (shape is ModelListingShape.Google or ModelListingShape.VertexPublisher)
        {
            var googleWindow = PositiveInt(item, "inputTokenLimit");
            var replyLimit = PositiveInt(item, "outputTokenLimit");
            return googleWindow is null && replyLimit is null ? null : new ModelMetadata(googleWindow, null, replyLimit);
        }

        var window = PositiveInt(item, "context_length")
            ?? PositiveInt(item, "max_context_length")
            ?? (item.TryGetProperty("top_provider", out var top) && top.ValueKind == JsonValueKind.Object
                ? PositiveInt(top, "context_length")
                : null);

        ModelPricing? pricing = null;
        if (item.TryGetProperty("pricing", out var prices) && prices.ValueKind == JsonValueKind.Object)
        {
            var input = PerMillion(prices, "prompt");
            var output = PerMillion(prices, "completion");
            if (input is not null || output is not null)
            {
                pricing = new ModelPricing(
                    input ?? 0,
                    output ?? 0,
                    PerMillion(prices, "input_cache_read") ?? 0,
                    PerMillion(prices, "input_cache_write") ?? 0);
            }
        }

        if (window is null && pricing is null)
        {
            return null;
        }

        return new ModelMetadata(window, pricing);
    }

    private static int? PositiveInt(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) && number > 0 => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                && parsed > 0 => parsed,
            _ => null,
        };
    }

    /// <summary>Providers quote prices per token; the app displays and sums per one million tokens.</summary>
    private static double? PerMillion(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value))
        {
            return null;
        }

        var perToken = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(
                value.GetString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => double.NaN,
        };

        return double.IsFinite(perToken) && perToken >= 0 ? perToken * 1_000_000d : null;
    }
}
