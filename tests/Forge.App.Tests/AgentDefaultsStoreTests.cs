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
}
