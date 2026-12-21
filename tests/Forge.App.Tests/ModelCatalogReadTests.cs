using System.Net;
using System.Text;
using Forge.Abstractions;
using Forge.App.Providers;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The model catalog's two readers: the daily refresh reads the upstream payload (a shape that is not ours and changes
/// unannounced), every startup reads back the cache the refresh wrote. What they keep decides the context window, the reply
/// limit, the prices and the reasoning dial the app offers, so a fact read wrong is a wrong number on screen or a step the
/// model rejects - and either reader dropping a field shows up only as a quietly worse catalog.
/// </summary>
public sealed class ModelCatalogReadTests
{
    /// <summary>
    /// One provider per rule the upstream reader applies. Properties come in an unusual order on purpose (the options before
    /// the flag, the limit last): the reader may not depend on the order upstream happens to write today.
    /// </summary>
    private const string Upstream = """
        {
          "acme": {
            "id": "acme", "name": "Acme", "env": ["ACME_KEY"],
            "models": {
              "acme/full": {
                "name": "Full", "reasoning_options": [{"type":"budget","min":1024},{"type":"effort","values":["none","high","low","bogus","low"]}],
                "reasoning": true, "modalities": {"output":["text"], "input": ["text", "image", "pdf", "hologram"]},
                "cost": {"input": 3, "output": 15, "cache_read": 0.3, "cache_write": 3.75, "context_over_200k": {"input": 6}},
                "limit": {"context": 200000, "input": 180000, "output": 64000}
              },
              "acme/flat": { "reasoning": false, "cost": {"input": 1, "output": 2}, "limit": {"context": 0, "output": -5} },
              "acme/half-priced": { "cost": {"input": 1}, "limit": {"output": 4096} },
              "acme/budget-only": { "reasoning": true, "reasoning_options": [{"type":"budget","min":1}] },
              "acme/context-only": { "limit": {"context": 100000} },
              "acme/input-only": { "limit": {"input": 5000} },
              "acme/smaller-context": { "limit": {"context": 100000, "input": 180000} },
              "acme/says-nothing": { "name": "Nothing", "release_date": "2025-01-01", "limit": {"context": "big"} },
              "acme/not-an-object": 7
            }
          },
          "no-models": { "id": "no-models", "name": "No models" },
          "models-not-object": { "models": [1, 2] }
        }
        """;

    private const string Expected = """
        acme/acme/budget-only: context=- input=- output=- price=- inputs=- reasoning=True steps=-
        acme/acme/context-only: context=100000 input=- output=- price=- inputs=- reasoning=- steps=-
        acme/acme/flat: context=- input=- output=- price=1/2/0/0 inputs=- reasoning=False steps=Off
        acme/acme/full: context=200000 input=180000 output=64000 price=3/15/0.3/3.75 inputs=Text, Image, Pdf reasoning=True steps=Off,Low,High
        acme/acme/half-priced: context=- input=- output=4096 price=- inputs=- reasoning=- steps=-
        acme/acme/input-only: context=- input=5000 output=- price=- inputs=- reasoning=- steps=-
        acme/acme/smaller-context: context=100000 input=180000 output=- price=- inputs=- reasoning=- steps=-
        """;

    [Fact]
    public async Task The_refresh_keeps_every_fact_the_app_uses_and_drops_what_says_nothing()
    {
        var snapshot = await FetchAsync(Upstream);

        Assert.Equal(Expected.ReplaceLineEndings("\n"), Describe(snapshot));
    }

    [Fact]
    public async Task The_cache_reads_back_exactly_what_the_refresh_kept()
    {
        var fetched = await FetchAsync(Upstream);
        var checkedAt = new DateTimeOffset(2026, 12, 2, 8, 30, 0, TimeSpan.Zero);

        Assert.True(ModelCatalogJson.TryRead(ModelCatalogJson.Write(fetched with { CheckedAt = checkedAt }), out var read, out var error), error);

        Assert.Equal(Describe(fetched), Describe(read!));
        Assert.Equal(("https://catalog.example/api.json", "\"v1\"", fetched.FetchedAt, (DateTimeOffset?)checkedAt), (read!.SourceUrl, read.ETag, read.FetchedAt, read.CheckedAt));
    }

    [Fact]
    public async Task The_catalog_reads_and_round_trips_the_system_updates_capability()
    {
        const string payload = """
            {
              "acme": {
                "models": {
                  "chat-native": {
                    "capabilities": { "systemUpdates": true, "tools": { "supported": true } },
                    "limit": { "context": 100000 }
                  },
                  "chat-wrapped": {
                    "capabilities": { "systemUpdates": false },
                    "limit": { "context": 100000 }
                  },
                  "flag-only": {
                    "capabilities": { "systemUpdates": true }
                  }
                }
              }
            }
            """;
        var snapshot = await FetchAsync(payload);

        Assert.True(snapshot.Providers["acme"]["chat-native"].SystemUpdates);
        Assert.False(snapshot.Providers["acme"]["chat-wrapped"].SystemUpdates);
        Assert.True(snapshot.Providers["acme"]["flag-only"].SystemUpdates);
        Assert.True(ModelCatalogJson.TryRead(ModelCatalogJson.Write(snapshot), out var read, out var error), error);
        Assert.Equal(
            (true, false, true),
            (read!.Providers["acme"]["chat-native"].SystemUpdates,
             read.Providers["acme"]["chat-wrapped"].SystemUpdates,
             read.Providers["acme"]["flag-only"].SystemUpdates));

        using var fixture = new ProviderCatalogFixture();
        var catalog = fixture.Create(
            "acme",
            snapshot,
            new FixtureProvider("acme", "Acme", ["chat-native", "chat-wrapped", "flag-only"]));
        Assert.True(catalog.MetadataFor("chat-native", "acme").Capabilities?.SystemUpdates);
        Assert.False(catalog.MetadataFor("chat-wrapped", "acme").Capabilities?.SystemUpdates);
        Assert.True(catalog.MetadataFor("flag-only", "acme").Capabilities?.SystemUpdates);

        var overrides = ProviderDefinition.FromMetadataDocument(new Dictionary<string, ModelMetadataSection>
        {
            ["chat-wrapped"] = new() { SystemUpdates = true },
        });
        Assert.True(overrides["chat-wrapped"].Capabilities?.SystemUpdates);
        Assert.True(ProviderDefinition.ToMetadataDocument(overrides)["chat-wrapped"].SystemUpdates);

        // The metadata editor stages the stored override and must carry a capability-only override through Save instead of
        // treating the row as empty.
        var stored = new ModelMetadata(null, null)
        {
            Capabilities = new ModelCapabilities(null, null) { SystemUpdates = true },
        };
        var row = new Forge.App.Settings.ModelMetadataRowViewModel(
            "chat-wrapped",
            stored,
            stored,
            new Forge.App.Settings.MetadataSources(
                Forge.App.Settings.MetadataSource.None,
                Forge.App.Settings.MetadataSource.None,
                Forge.App.Settings.MetadataSource.None));
        Assert.True(row.ToSection()?.SystemUpdates);
        Assert.Null(row.ToSection()?.ContextWindow);
    }

    [Theory]
    [InlineData("""{"version":2,"fetchedAt":"2026-12-02T08:00:00Z","providers":{}}""", "written by a different version")]
    [InlineData("""{"version":1,"providers":{}}""", "no readable fetchedAt")]
    [InlineData("""{"version":1,"fetchedAt":"2026-12-02T08:00:00Z"}""", "no providers section")]
    [InlineData("""{"version":1,"fetchedAt":""", "not valid JSON")]
    [InlineData("""[1]""", "must be an object")]
    public void A_cache_that_cannot_be_trusted_is_refused_with_the_reason(string json, string reason)
    {
        Assert.False(ModelCatalogJson.TryRead(Encoding.UTF8.GetBytes(json), out var snapshot, out var error));
        Assert.Null(snapshot);
        Assert.Contains(reason, error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compaction_window_is_min_of_input_and_context_without_the_global_default_window()
    {
        var snapshot = await FetchAsync(Upstream);
        using var fixture = new ProviderCatalogFixture();
        var catalog = fixture.Create(
            "acme",
            snapshot,
            ContextWindowDefault.FromTokens(900_000),
            new FixtureProvider(
                "acme",
                "Acme",
                ["acme/full", "acme/context-only", "acme/input-only", "acme/smaller-context", "acme/half-priced"]));

        // The display/resolution chain still applies the global default window; compaction reads the raw catalog limits.
        Assert.Equal(900_000, catalog.MetadataFor("acme/full", "acme").ContextWindow);
        Assert.Equal(180_000, catalog.CompactionWindow("acme/full", "acme"));
        Assert.Equal(100_000, catalog.CompactionWindow("acme/context-only", "acme"));
        Assert.Equal(5_000, catalog.CompactionWindow("acme/input-only", "acme"));
        Assert.Equal(100_000, catalog.CompactionWindow("acme/smaller-context", "acme"));
        Assert.Null(catalog.CompactionWindow("acme/half-priced", "acme"));
        Assert.Equal(200_000, catalog.ContextLimit("acme/full", "acme"));
        Assert.Equal(100_000, catalog.ContextLimit("acme/smaller-context", "acme"));
        Assert.Null(catalog.ContextLimit("acme/input-only", "acme"));
        Assert.Null(catalog.ContextLimit("acme/half-priced", "acme"));
    }
    private static async Task<ModelCatalogSnapshot> FetchAsync(string payload)
    {
        using var http = new HttpClient(new Serving(payload));
        var result = await ModelCatalogFetcher.FetchAsync(http, "https://catalog.example/api.json", null, new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero));
        Assert.True(result.Status == ModelCatalogFetchStatus.Updated, result.Message);
        return result.Snapshot!;
    }

    private static string Describe(ModelCatalogSnapshot snapshot)
    {
        static string Value<T>(T? value) where T : struct => value is { } known ? Convert.ToString(known, System.Globalization.CultureInfo.InvariantCulture)! : "-";

        var lines = snapshot.Providers
            .SelectMany(provider => provider.Value.Select(model => (Key: provider.Key + "/" + model.Key, Model: model.Value)))
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry =>
            {
                var m = entry.Model;
                var price = m.Pricing is { } p
                    ? string.Join('/', new[] { p.Input, p.Output, p.CacheRead, p.CacheWrite }.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    : "-";
                var steps = m.ReasoningSteps is { } list ? string.Join(',', list) : "-";
                return $"{entry.Key}: context={Value(m.ContextWindow)} input={Value(m.InputLimit)} output={Value(m.MaxOutputTokens)} price={price} inputs={Value(m.Inputs)} reasoning={Value(m.Reasoning)} steps={steps}";
            });
        return string.Join('\n', lines);
    }

    /// <summary>Serves the payload with no declared length, the way a compressed response arrives.</summary>
    private sealed class Serving(string payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new Unseekable(Encoding.UTF8.GetBytes(payload))),
                Headers = { ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"") },
            });
    }

    private sealed class Unseekable(byte[] payload) : MemoryStream(payload, writable: false)
    {
        public override bool CanSeek => false;
    }
}
