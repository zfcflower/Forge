using System.Net;
using System.Text;
using Forge.Core.Providers;

namespace Forge.Bench;

/// <summary>
/// The model catalog's two reads: <c>catalog.fetch</c> is the daily refresh (download and parse the upstream payload, ~6 MB
/// for ~9.6K models, served without a length the way a compressed response arrives), <c>catalog.cache</c> is every startup
/// (read back the compact cache the refresh wrote). Both report the bytes allocated per read; the models themselves are a
/// floor of about 3 MB.
/// </summary>
internal static class CatalogScenarios
{
    private const int Providers = 100;
    private const int ModelsPerProvider = 96;

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return Fetch();
        yield return Cache();
    }

    private static BenchScenario Fetch() =>
        new(
            "catalog.fetch",
            "catalog",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var payload = Upstream();
                var http = new HttpClient(new Serving(payload));
                return Task.FromResult(new BenchCase
                {
                    Warmup = 2,
                    Iterations = 10,
                    ProcessWideAllocation = true,
                    Note = $"upstream {payload.Length / 1024} KiB, no Content-Length; bytes allocated per refresh",
                    Run = async ct =>
                    {
                        var result = await ModelCatalogFetcher.FetchAsync(http, "https://catalog.invalid/api.json", null, DateTimeOffset.UnixEpoch, ct: ct).ConfigureAwait(false);
                        var count = result.Snapshot?.Providers.Sum(provider => provider.Value.Count) ?? 0;
                        return new OpResult(Items: 1, Signature: count, Observation: $"{count} models");
                    },
                });
            });

    private static BenchScenario Cache() =>
        new(
            "catalog.cache",
            "catalog",
            Heavy: false,
            PrepareAsync: _ =>
            {
                ModelCatalogParser.TryParse(new System.Buffers.ReadOnlySequence<byte>(Upstream()), "https://catalog.invalid/api.json", DateTimeOffset.UnixEpoch, null, out var snapshot, out string? unused);
                var cache = ModelCatalogJson.Write(snapshot!);
                return Task.FromResult(new BenchCase
                {
                    Warmup = 2,
                    Iterations = 20,
                    Note = $"cache {cache.Length / 1024} KiB; bytes allocated per startup read",
                    Run = _ =>
                    {
                        ModelCatalogJson.TryRead(cache, out var read, out string? problem);
                        var count = read?.Providers.Sum(provider => provider.Value.Count) ?? 0;
                        return Task.FromResult(new OpResult(Items: 1, Signature: count, Observation: $"{count} models"));
                    },
                });
            });

    /// <summary>A models.dev-shaped payload: the fields the parser reads plus the descriptive ones it skips.</summary>
    private static byte[] Upstream()
    {
        var json = new StringBuilder();
        json.Append('{');
        for (var p = 0; p < Providers; p++)
        {
            json.Append(p == 0 ? "" : ",").Append($"\"provider{p}\":{{\"id\":\"provider{p}\",\"name\":\"Provider {p}\",\"env\":[\"PROVIDER{p}_API_KEY\"],\"npm\":\"@ai-sdk/provider{p}\",\"doc\":\"https://provider{p}.example/docs/models\",\"models\":{{");
            for (var m = 0; m < ModelsPerProvider; m++)
            {
                var reasoning = m % 3 != 0;
                json.Append(m == 0 ? "" : ",")
                    .Append($"\"vendor/model-{p}-{m}\":{{\"id\":\"vendor/model-{p}-{m}\",\"name\":\"Vendor Model {p}.{m} Preview\",\"family\":\"model-{m % 7}\",")
                    .Append("\"attachment\":true,\"reasoning\":").Append(reasoning ? "true" : "false")
                    .Append(",\"tool_call\":true,\"structured_output\":true,\"temperature\":true,\"knowledge\":\"2025-03\",\"release_date\":\"2025-06-12\",\"last_updated\":\"2025-09-30\",")
                    .Append("\"modalities\":{\"input\":[\"text\",\"image\",\"pdf\"],\"output\":[\"text\"]},\"open_weights\":false,")
                    .Append($"\"cost\":{{\"input\":{m % 10 + 0.25},\"output\":{m % 10 * 4 + 1.5},\"cache_read\":0.025,\"cache_write\":0.3125,\"context_over_200k\":{{\"input\":6,\"output\":22.5}}}},")
                    .Append($"\"limit\":{{\"context\":{128000 + m * 1000},\"output\":{32000 + m * 100}}}");
                if (reasoning)
                {
                    json.Append(",\"reasoning_options\":[{\"type\":\"effort\",\"values\":[\"none\",\"low\",\"medium\",\"high\"]},{\"type\":\"budget\",\"min\":1024,\"max\":32768}]");
                }

                json.Append('}');
            }

            json.Append("}}");
        }

        json.Append('}');
        return Encoding.UTF8.GetBytes(json.ToString());
    }

    /// <summary>Serves the payload as a stream with no declared length, the shape of a decompressed response.</summary>
    private sealed class Serving(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Unseekable(payload)) });
    }

    private sealed class Unseekable(byte[] payload) : MemoryStream(payload, writable: false)
    {
        public override bool CanSeek => false;
    }
}
