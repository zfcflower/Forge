using Forge.Abstractions;
using Forge.App.Backend;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Hidden models are hidden per provider: the same model id served by two gateways is two models, so hiding it on one
/// leaves the other pickable, and the models tool still offers it there.
/// </summary>
public sealed class HiddenModelsTests : IDisposable
{
    private readonly string Root = TempDirectories.Create("forge-hidden-models-");

    public void Dispose() => TempDirectories.Delete(Root);

    [Fact]
    public void Hidden_models_round_trip_through_settings_per_provider()
    {
        var settingsPath = Path.Combine(Root, "settings.json");
        var snapshot = ForgeSettingsStore.CreateDefaultPreferencesSnapshot() with
        {
            ModelsHidden = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["p1"] = ["shared-model"],
                ["p2"] = ["other-model", "second-model"],
            },
        };

        var saved = ForgeSettingsStore.SavePreferencesSnapshot(settingsPath, snapshot);
        Assert.True(saved.Ok, saved.Message);

        var loaded = ForgeSettingsStore.LoadPreferencesSnapshot(settingsPath);
        Assert.NotNull(loaded.ModelsHidden);
        Assert.Equal(["shared-model"], loaded.ModelsHidden["p1"]);
        Assert.Equal(["other-model", "second-model"], loaded.ModelsHidden["p2"]);
    }

    [Fact]
    public void A_failed_preferences_read_is_not_cached()
    {
        var settingsPath = Path.Combine(Root, "settings.json");
        File.WriteAllText(settingsPath, "{ not valid json");
        var stamp = File.GetLastWriteTimeUtc(settingsPath);
        Assert.True(ForgeSettingsStore.LoadPreferencesSnapshot(settingsPath).ChatToolImagesToModel);

        File.WriteAllText(settingsPath, """{"preferences":{"chatToolImagesToModel":false}}""");
        File.SetLastWriteTimeUtc(settingsPath, stamp);
        Assert.False(ForgeSettingsStore.LoadPreferencesSnapshot(settingsPath).ChatToolImagesToModel);
    }

    [Fact]
    public async Task The_models_tool_hides_a_model_only_on_the_provider_that_hid_it()
    {
        var configured = new[]
        {
            Configured("p1", "Gateway One", "shared-model"),
            Configured("p1", "Gateway One", "only-on-one"),
            Configured("p2", "Gateway Two", "shared-model"),
        };
        var tool = new ForgeModelsTool(
            () => configured,
            () => new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["p1"] = ["shared-model"] },
            (_, _, _, _) => [ThinkingEffort.Off]);

        var result = await tool.InvokeAsync(
            new ToolCall("call_models", "models", "{}"),
            new ToolContext("hidden-models-session", Root),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "models: 2 providers, 2 models\n"
            + "\n"
            + "p1 (Gateway One)\n"
            + "  only-on-one  thinking: off\n"
            + "\n"
            + "p2 (Gateway Two)\n"
            + "  shared-model  thinking: off",
            result.Content);
    }

    private static ForgeConfiguredModel Configured(string providerId, string label, string model) => new(
        ProviderId: providerId,
        ProviderLabel: label,
        ProviderKind: "openai-compatible",
        BaseUrl: "https://example.invalid/v1",
        ModelId: model,
        DisplayName: model,
        ApiKey: "k",
        ApiKeyEnv: null,
        DefaultThinking: ThinkingEffort.Off,
        IsConfigured: true);
}
