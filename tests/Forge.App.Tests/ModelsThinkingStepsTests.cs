using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// One rule decides the reasoning steps a model accepts (what an ACP provider reports, else the built-in table, else the
/// fetched model catalog) and every reader asks it: the models tool prints those steps and spawn_agent clamps to them, so the
/// tool can no longer say "off" for a model the app itself runs with thinking levels.
/// </summary>
public sealed class ModelsThinkingStepsTests
{
    private static readonly IReadOnlyList<ThinkingEffort> OffOnly = [ThinkingEffort.Off];

    private static readonly IReadOnlyList<ThinkingEffort> OffHigh = [ThinkingEffort.Off, ThinkingEffort.High];

    private static readonly IReadOnlyList<ThinkingEffort> OffLowMediumHigh =
        [ThinkingEffort.Off, ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High];

    /// <summary>The two providers the models tool test lists: the plain one first, the ACP one second.</summary>
    private static readonly bool[] AskedOtherThenAcp = [false, true];

    [Fact]
    public void The_built_in_table_wins_over_the_catalog_for_a_model_it_lists()
    {
        var steps = ThinkingLevels.Resolve("claude-sonnet-4-6", providerSteps: null, catalogSteps: OffHigh);

        Assert.Equal(
            new[]
            {
                ThinkingEffort.Off, ThinkingEffort.Minimal, ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High,
                ThinkingEffort.Max,
            },
            steps);
    }

    [Fact]
    public void The_catalog_fills_a_model_the_built_in_table_does_not_know()
    {
        var steps = ThinkingLevels.Resolve("gemini-4-neon", providerSteps: null, catalogSteps: OffLowMediumHigh);

        Assert.Equal(new[] { ThinkingEffort.Off, ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High }, steps);
    }

    [Fact]
    public void What_the_provider_reports_wins_even_when_it_reports_off_alone()
    {
        var steps = ThinkingLevels.Resolve("claude-sonnet-4-6", providerSteps: OffOnly, catalogSteps: OffHigh);

        Assert.Equal(new[] { ThinkingEffort.Off }, steps);
    }

    [Fact]
    public async Task The_models_tool_prints_the_steps_resolved_for_each_provider()
    {
        var configured = new[]
        {
            Configured("google-gemini", "Google Gemini", "gemini-4-neon", isAcp: false),
            Configured("acp", "Google Antigravity-ACP", "gemini-4-neon", isAcp: true),
        };
        var asked = new List<bool>();
        var tool = new ForgeModelsTool(
            () => configured,
            () => new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase),
            (model, providerId, providerLabel, isAcp) =>
            {
                asked.Add(isAcp);
                return isAcp ? OffLowMediumHigh : OffHigh;
            });

        var result = await tool.InvokeAsync(
            new ToolCall("call_models", "models", "{}"),
            new ToolContext("session", "wd"),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "models: 2 providers, 2 models\n"
            + "\n"
            + "google-gemini (Google Gemini)\n"
            + "  gemini-4-neon  thinking: off, high\n"
            + "\n"
            + "acp (Google Antigravity-ACP)\n"
            + "  gemini-4-neon  thinking: off, low, medium, high",
            result.Content);
        Assert.Equal(AskedOtherThenAcp, asked);
    }

    [Fact]
    public void The_spawn_resolver_keeps_a_step_the_resolved_steps_accept()
    {
        var resolver = new ForgeSpawnModelResolver(
            () => [Configured("google-gemini", "Google Gemini", "gemini-4-neon", isAcp: false)],
            (model, providerId, providerLabel, isAcp) => isAcp ? OffOnly : OffHigh);

        var choice = resolver.Resolve(new SpawnModelRequest(
            Model: "gemini-4-neon",
            Provider: "google-gemini",
            Thinking: "high",
            Current: new ModelSettings("gemini-4-neon", ThinkingEffort.Off, ProviderId: "google-gemini")));

        Assert.Null(choice.Error);
        Assert.Null(choice.Note);
        Assert.Equal(ThinkingEffort.High, choice.Settings!.Thinking);
    }

    [Fact]
    public void The_spawn_resolver_clamps_to_the_steps_an_acp_provider_reports()
    {
        var resolver = new ForgeSpawnModelResolver(
            () => [Configured("acp", "Google Antigravity-ACP", "gemini-4-neon", isAcp: true)],
            (model, providerId, providerLabel, isAcp) => isAcp ? OffOnly : OffHigh);

        var choice = resolver.Resolve(new SpawnModelRequest(
            Model: null,
            Provider: null,
            Thinking: "high",
            Current: new ModelSettings("gemini-4-neon", ThinkingEffort.Off, ProviderId: "acp")));

        Assert.Null(choice.Error);
        Assert.Equal(ThinkingEffort.Off, choice.Settings!.Thinking);
        Assert.Equal("requested high; gemini-4-neon accepts off; runs at off", choice.Note);
    }

    private static ForgeConfiguredModel Configured(string providerId, string label, string model, bool isAcp) => new(
        ProviderId: providerId,
        ProviderLabel: label,
        ProviderKind: isAcp ? ProviderFactory.AcpKind : ProviderFactory.GoogleGeminiKind,
        BaseUrl: string.Empty,
        ModelId: model,
        DisplayName: model,
        ApiKey: null,
        ApiKeyEnv: null,
        DefaultThinking: ThinkingEffort.Off,
        IsConfigured: true,
        Acp: isAcp
            ? new ForgeAcpRuntimeConfig("acp-agent", [], new Dictionary<string, string?>(), null, null, null)
            : null);
}
