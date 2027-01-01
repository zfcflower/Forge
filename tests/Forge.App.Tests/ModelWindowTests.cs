using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The context window a model is really budgeted against: the global <c>modelCatalog.defaultContextWindow</c> setting
/// (an absolute count or a share of the model's own window) has to reach compaction, the gauge and the settings table,
/// and a per-model override has to keep winning over it.
/// </summary>
public sealed class ModelWindowTests : IDisposable
{
    private readonly string Root = TempDirectories.Create("forge-model-window-");

    public void Dispose() => TempDirectories.Delete(Root);

    private static ModelSettings Settings(string model) => new(model, ThinkingEffort.Off, ProviderId: "p1");

    private ForgeModelRuntime Runtime(string settingsJson, int? catalogWindow)
    {
        var settingsPath = Path.Combine(Root, "settings.json");
        File.WriteAllText(settingsPath, settingsJson);
        var snapshot = catalogWindow is { } window
            ? new ModelCatalogSnapshot(
                "https://catalog.example/models.json",
                null,
                DateTimeOffset.UtcNow,
                new Dictionary<string, IReadOnlyDictionary<string, ModelCatalogModel>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["p1"] = new Dictionary<string, ModelCatalogModel>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["m1"] = new ModelCatalogModel(window, null, null, null, null),
                        ["m2"] = new ModelCatalogModel(window, null, null, null, null),
                    },
                })
            : null;
        return new ForgeModelRuntime(settingsPath, Root, snapshot);
    }

    private const string Provider = """
        "providers": {
          "defaultId": "p1",
          "items": [
            {
              "id": "p1",
              "protocol": "openai-compatible",
              "name": "P1",
              "baseUrl": "http://127.0.0.1:9/v1",
              "apiKey": "k",
              "models": ["m1", "m2"],
              "modelMeta": { "m1": { "contextWindow": 500000, "input": 3, "output": 15 } }
            }
          ]
        }
        """;

    [Fact]
    public void Global_percentage_shrinks_the_catalog_window_everywhere()
    {
        var runtime = Runtime(
            "{ " + Provider + ", \"modelCatalog\": { \"defaultContextWindow\": \"80%\" } }",
            catalogWindow: 1_000_000);

        Assert.Equal(800_000, runtime.CompactionWindow(Settings("m2")));
        Assert.Equal(800_000, runtime.EffectiveMetadata("p1", "m2").ContextWindow);
    }

    [Fact]
    public void Global_absolute_count_wins_over_the_catalog_and_still_loses_to_a_per_model_override()
    {
        var runtime = Runtime(
            "{ " + Provider + ", \"modelCatalog\": { \"defaultContextWindow\": \"600000\" } }",
            catalogWindow: 1_000_000);

        Assert.Equal(500_000, runtime.CompactionWindow(Settings("m1")));
        Assert.Equal(600_000, runtime.CompactionWindow(Settings("m2")));
    }

    [Fact]
    public void Nothing_knowing_the_window_budgets_two_hundred_thousand_tokens_but_reports_no_window()
    {
        var runtime = Runtime("{ " + Provider + " }", catalogWindow: null);

        Assert.Equal(ForgeModelWindow.UnknownTokens, runtime.CompactionWindow(Settings("m2")));
        Assert.Null(runtime.EffectiveMetadata("p1", "m2").ContextWindow);
    }

    [Fact]
    public void Per_model_window_and_price_override_reach_the_resolved_metadata()
    {
        var runtime = Runtime(
            "{ " + Provider + ", \"modelCatalog\": { \"defaultContextWindow\": \"80%\" } }",
            catalogWindow: 1_000_000);
        var metadata = runtime.EffectiveMetadata("p1", "m1");

        Assert.Equal(500_000, metadata.ContextWindow);
        Assert.Equal(500_000, runtime.CompactionWindow(Settings("m1")));
        Assert.Equal(new ModelPricing(3, 15, 0, 0), metadata.Pricing);
    }

    private const string BackendProvider = """
        "providers": {
          "defaultId": "p1",
          "items": [
            {
              "id": "p1",
              "protocol": "openai-compatible",
              "name": "P1",
              "baseUrl": "http://127.0.0.1:9/v1",
              "apiKey": "k",
              "models": ["m1", "m2"],
              "modelMeta": { "m2": { "input": 3, "output": 15 } }
            }
          ]
        }
        """;

    private static ForgeConfiguredModel Configured(string modelId) => new(
        "p1", "P1", "openai-compatible", "http://127.0.0.1:9/v1", modelId, modelId, "k",
        ApiKeyEnv: null, ThinkingEffort.Off, IsConfigured: true);

    [Fact]
    public void Backend_metadata_merges_the_probe_the_override_and_the_global_window_and_follows_a_settings_edit()
    {
        var dataDir = Path.Combine(Root, "data");
        var wsDir = Path.Combine(Root, "ws");
        var generalDir = Path.Combine(Root, "general");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(generalDir);
        var settingsPath = Path.Combine(dataDir, "settings.json");
        File.WriteAllText(
            settingsPath,
            "{ " + BackendProvider + ", \"modelCatalog\": { \"defaultContextWindow\": \"50%\" } }");
        File.WriteAllText(
            Path.Combine(dataDir, "provider-models.json"),
            """{"version":1,"providers":{"p1":[{"id":"m1","context":1000000,"cost":[10,20,0,0]}]}}""");
        using var backend = new ForgeBackendService(new ForgeAppPaths(dataDir, settingsPath, wsDir, generalDir));

        var reported = backend.GetModelMetadata(Configured("m1"));
        Assert.Equal(500_000, reported.ContextWindow);
        Assert.Equal(new ModelPricing(10, 20, 0, 0), reported.Pricing);

        var overridden = backend.GetModelMetadata(Configured("m2"));
        Assert.Null(overridden.ContextWindow);
        Assert.Equal(new ModelPricing(3, 15, 0, 0), overridden.Pricing);

        File.WriteAllText(
            settingsPath,
            "{ " + BackendProvider + ", \"modelCatalog\": { \"defaultContextWindow\": \"25%\" } }");
        // The settings window's save path: the metadata table is dropped there, so the next read resolves afresh.
        backend.ReloadCompactionPolicySettings();
        Assert.Equal(250_000, backend.GetModelMetadata(Configured("m1")).ContextWindow);
    }
}
