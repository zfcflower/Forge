using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The settings-file half of the agent defaults: the model and thinking step an agent id resolves to. The output cap is
/// the part this file pins: <see cref="Forge.Abstractions.ModelSettings.MaxOutputTokens"/> carries only what the user
/// pinned (the per-model <c>modelMeta</c> override, else the provider-level figure) - the catalogue's limit is the
/// model's capability and used to ride into the settings instead, so an aggregator's derived cap reached the wire and
/// every request for the real cap's model was refused.
/// </summary>
public sealed class AgentDefaultsStoreTests : IDisposable
{
    private readonly ProviderCatalogFixture fixture = new();
    private readonly string directory = TempDirectories.Create("forge-agent-defaults-");

    private string SettingsPath => Path.Combine(directory, "settings.json");

    public void Dispose()
    {
        fixture.Dispose();
        TempDirectories.Delete(directory);
    }

    private AgentDefaultsStore Store(string json)
    {
        File.WriteAllText(SettingsPath, json);
        return new AgentDefaultsStore(SettingsPath);
    }

    [Fact]
    public void An_unpinned_model_resolves_with_the_catalogue_cap_bounded_by_the_compatible_ceiling()
    {
        var store = Store("""{"agents":{"scout":{"providerId":"opencode","model":"glm-5.3","thinking":"low"}}}""");
        var catalog = fixture.Create(
            "opencode",
            ProviderCatalogFixture.Snapshot(("opencode", "glm-5.3", 131_072), ("openrouter", "z-ai/glm-5.3", 943_718)),
            new FixtureProvider("opencode", "OPENCODE", ["glm-5.3"]));

        var resolved = store.Resolve("scout", catalog);

        Assert.Equal(new ModelSettings("glm-5.3", ThinkingEffort.Low, 65_536, "opencode"), resolved);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, 4_096, 8_192)]
    [InlineData(null, 32_000, 32_000)]
    [InlineData(null, 943_718, 65_536)]
    [InlineData(12_345, 943_718, 12_345)]
    public void The_compatible_cap_is_the_pin_else_the_bounded_catalogue_figure(int? pinned, int? catalogue, int? expected)
    {
        // One place decides the wire cap for the protocols that otherwise send nothing: a pin always wins, a catalogue
        // figure is clamped (an aggregator's derived six-figure value must never reach the wire, and a tiny one must not
        // truncate every answer), and nothing known sends nothing.
        Assert.Equal(expected, OutputCeiling.Compatible(pinned, catalogue));
    }

    [Fact]
    public void A_per_model_pin_reaches_the_resolved_settings_and_wins_over_the_provider_level()
    {
        var store = Store("""{"agents":{"scout":{"providerId":"opencode","model":"glm-5.3","thinking":"low"}}}""");
        var catalog = fixture.Create(
            "opencode",
            new FixtureProvider(
                "opencode",
                "OPENCODE",
                ["glm-5.3"],
                MaxOutputTokens: 5_000,
                Overrides: new Dictionary<string, ModelMetadata> { ["glm-5.3"] = new(null, null, 4_096) }));

        var resolved = store.Resolve("scout", catalog);

        Assert.Equal(new ModelSettings("glm-5.3", ThinkingEffort.Low, 4_096, "opencode"), resolved);
    }

    [Fact]
    public void A_provider_level_pin_reaches_the_resolved_settings()
    {
        var store = Store("""{"agents":{"scout":{"providerId":"opencode","model":"glm-5.3","thinking":"low"}}}""");
        var catalog = fixture.Create(
            "opencode",
            new FixtureProvider("opencode", "OPENCODE", ["glm-5.3"], MaxOutputTokens: 5_000));

        var resolved = store.Resolve("scout", catalog);

        Assert.Equal(new ModelSettings("glm-5.3", ThinkingEffort.Low, 5_000, "opencode"), resolved);
    }

    /// <summary>
    /// A saved default is announced only after the map holds it: the listener is what re-applies the value to live hosts, and
    /// it must never read the previous entry. Clearing a row is a change too (the kind falls back to the inherited default).
    /// </summary>
    [Fact]
    public void The_compaction_agent_uses_only_its_explicit_entry_without_worker_inheritance()
    {
        var catalog = fixture.Create(
            "opencode",
            new FixtureProvider("opencode", "OPENCODE", ["worker-model", "claude-sonnet-4-5"]));
        var explicitStore = Store(
            """
            {"agents":{
              "worker":{"providerId":"opencode","model":"worker-model","thinking":"low"},
              "compaction":{"providerId":"opencode","model":"claude-sonnet-4-5","thinking":"high"}
            }}
            """);
        Assert.Equal(
            new ModelSettings("claude-sonnet-4-5", ThinkingEffort.High, null, "opencode"),
            explicitStore.ResolveCompaction(catalog));

        var workerOnly = Store("""{"agents":{"worker":{"providerId":"opencode","model":"worker-model","thinking":"low"}}}""");
        Assert.Null(workerOnly.ResolveCompaction(catalog));
    }

    [Fact]
    public void An_unavailable_compaction_model_or_provider_falls_back_by_answering_null()
    {
        var catalog = fixture.Create(
            "opencode",
            new FixtureProvider("opencode", "OPENCODE", ["claude-sonnet-4-5"]));

        var missingProvider = Store("""{"agents":{"compaction":{"providerId":"gone","model":"claude-sonnet-4-5"}}}""");
        Assert.Null(missingProvider.ResolveCompaction(catalog));

        var unlistedModel = Store("""{"agents":{"compaction":{"providerId":"opencode","model":"ghost-model"}}}""");
        Assert.Null(unlistedModel.ResolveCompaction(catalog));
    }
    [Fact]
    public void A_saved_default_is_announced_after_it_is_readable()
    {
        var store = Store("{}");
        var announced = 0;
        AgentDefault? readable = null;
        store.Changed += (_, _) =>
        {
            announced++;
            readable = store.Get("scout");
        };

        store.Save("scout", new AgentDefault(null, "model-x", ThinkingEffort.High));
        Assert.Equal(1, announced);
        Assert.Equal(new AgentDefault(null, "model-x", ThinkingEffort.High), readable);

        store.Save("scout", null);
        Assert.Equal(2, announced);
        Assert.Null(readable);
    }

    [Fact]
    public void A_sub_agent_model_missing_from_the_providers_list_falls_back_to_the_default_above_the_floor()
    {
        var store = Store("""{"agents":{"scout":{"providerId":"opencode","model":"ghost-1","thinking":"low"}}}""");
        var catalog = fixture.Create("opencode", new FixtureProvider("opencode", "OPENCODE", ["claude-sonnet-4-5"]));

        var resolved = store.ResolveSubAgent("scout", catalog);

        // claude-sonnet-4-5 accepts Off..High: the configured low is listed as a step, the fallback raises it to medium.
        Assert.Equal(new ModelSettings("claude-sonnet-4-5", ThinkingEffort.Medium, null, "opencode"), resolved);
    }

    [Fact]
    public void A_listed_sub_agent_model_keeps_the_kinds_own_step()
    {
        var store = Store("""{"agents":{"scout":{"providerId":"opencode","model":"claude-sonnet-4-5","thinking":"low"}}}""");
        var catalog = fixture.Create("opencode", new FixtureProvider("opencode", "OPENCODE", ["claude-sonnet-4-5"]));

        var resolved = store.ResolveSubAgent("scout", catalog);

        Assert.Equal(new ModelSettings("claude-sonnet-4-5", ThinkingEffort.Low, null, "opencode"), resolved);
    }

    [Fact]
    public void An_inherited_sub_agent_is_raised_to_its_kinds_floor_and_the_reviewer_to_high()
    {
        var store = Store("""{"agents":{"worker":{"providerId":"opencode","model":"claude-sonnet-4-5","thinking":"low"}}}""");
        var catalog = fixture.Create("opencode", new FixtureProvider("opencode", "OPENCODE", ["claude-sonnet-4-5"]));

        var scout = store.ResolveSubAgent("scout", catalog);
        var reviewer = store.ResolveSubAgent("reviewer", catalog);

        Assert.Equal(new ModelSettings("claude-sonnet-4-5", ThinkingEffort.Medium, null, "opencode"), scout);
        Assert.Equal(new ModelSettings("claude-sonnet-4-5", ThinkingEffort.High, null, "opencode"), reviewer);
    }

    [Fact]
    public void The_request_time_fallback_takes_the_kinds_floor_from_the_failing_providers_default()
    {
        var store = Store("{}");
        var catalog = fixture.Create(
            "opencode",
            new FixtureProvider("opencode", "OPENCODE", ["claude-sonnet-4-5", "kimi-k2"]));
        var failing = new ModelSettings("ghost-1", ThinkingEffort.Low, ProviderId: "opencode");

        var worker = store.FallbackFor(reviewer: false, failing, catalog);
        var reviewer = store.FallbackFor(reviewer: true, failing, catalog);

        Assert.Equal(new ModelSettings("claude-sonnet-4-5", ThinkingEffort.Medium, null, "opencode"), worker);
        Assert.Equal(new ModelSettings("claude-sonnet-4-5", ThinkingEffort.High, null, "opencode"), reviewer);
    }

    [Fact]
    public void The_request_time_fallback_never_returns_the_identity_that_just_failed()
    {
        var store = Store("{}");
        var catalog = fixture.Create("opencode", new FixtureProvider("opencode", "OPENCODE", ["glm-5.3"]));
        var failing = new ModelSettings("glm-5.3", ThinkingEffort.Low, ProviderId: "opencode");

        // The provider's default model and its first listed model are the failing one: no replacement exists.
        Assert.Null(store.FallbackFor(reviewer: false, failing, catalog));
    }

    [Fact]
    public void A_provider_with_no_model_list_keeps_the_configured_sub_agent_model_and_step()
    {
        var store = Store("""{"agents":{"scout":{"providerId":"opencode","model":"claude-sonnet-4-5","thinking":"low"}}}""");
        var catalog = fixture.Create(
            "opencode",
            new FixtureProvider("backup", "BACKUP", ["claude-sonnet-4-5"]),
            new FixtureProvider("opencode", "OPENCODE", []));

        var resolved = store.ResolveSubAgent("scout", catalog);

        // No probed list is 查不清: the configured model and the kind's own step stay, and no other provider is tried.
        Assert.Equal(new ModelSettings("claude-sonnet-4-5", ThinkingEffort.Low, null, "opencode"), resolved);
    }

    [Fact]
    public void The_cross_provider_fallback_takes_the_first_non_acp_providers_first_model()
    {
        var store = Store("{}");
        var catalog = fixture.Create(
            "opencode",
            new FixtureProvider("acp-1", "ACP", ["acp-model"], Protocol: ProviderProtocol.Acp),
            new FixtureProvider("backup", "BACKUP", ["claude-sonnet-4-5"]),
            new FixtureProvider("opencode", "OPENCODE", ["glm-5.3"]));
        var failing = new ModelSettings("glm-5.3", ThinkingEffort.Low, ProviderId: "opencode");

        var worker = store.FallbackFor(reviewer: false, failing, catalog);
        var reviewer = store.FallbackFor(reviewer: true, failing, catalog);

        // opencode's default is the model that just failed: the pick moves to the first eligible provider, skipping the ACP one.
        Assert.Equal(new ModelSettings("claude-sonnet-4-5", ThinkingEffort.Medium, null, "backup"), worker);
        Assert.Equal(new ModelSettings("claude-sonnet-4-5", ThinkingEffort.High, null, "backup"), reviewer);
    }

    [Fact]
    public void A_failing_provider_that_is_gone_does_not_mask_the_same_model_on_another_provider()
    {
        var store = Store("{}");
        var catalog = fixture.Create("opencode", new FixtureProvider("opencode", "OPENCODE", ["claude-sonnet-4-5"]));
        var failing = new ModelSettings("claude-sonnet-4-5", ThinkingEffort.Low, ProviderId: "removed");

        var worker = store.FallbackFor(reviewer: false, failing, catalog);

        // The failed identity was "removed" + the model: the same model id on a connected provider is a different ModelKey.
        Assert.Equal(new ModelSettings("claude-sonnet-4-5", ThinkingEffort.Medium, null, "opencode"), worker);
    }
}
