using Forge.Abstractions;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Providers;
using Forge.Core.Prompts.Templates;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The <c>/</c> picker lists the available agents (<c>main</c> plus the built-in/user kinds), never the hidden compaction
/// agent, and picking one switches the current root agent and follows that kind's configured model, keeping its
/// <c>/name</c> token in the draft so the chosen agent stays visible.
/// </summary>
public sealed class SlashAgentTests : IDisposable
{
    private const string Provider = "probe";
    private const string MainModel = "glm-5.3";
    private const string WorkerModel = "model-a";

    private readonly string directory = TempDirectories.Create("forge-slash-agent-");
    private readonly HttpClient http = new();
    private ComposerViewModel? composer;

    public void Dispose()
    {
        composer?.Dispose();
        http.Dispose();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public void Slash_agents_switch_the_root_agent_and_follow_the_kinds_model()
    {
        Directory.CreateDirectory(directory);
        var providers = Providers();
        AgentDefinition? applied = null;
        composer = new ComposerViewModel(
            providers,
            (definition, _) => applied = definition,
            new ComposerPreferences(Path.Combine(directory, "composer.json")),
            directory,
            fileSource: _ => Task.FromResult<IReadOnlyList<string>>([]),
            skillSource: () => [],
            templateSource: () => PromptTemplateSet.BuiltIn(),
            agentDefaults: id => id switch
            {
                "main" => new ModelSettings(MainModel, ThinkingEffort.High, ProviderId: Provider),
                "worker" => new ModelSettings(WorkerModel, ThinkingEffort.Low, ProviderId: Provider),
                _ => null,
            },
            thinkingLevels: static (_, _) => [ThinkingEffort.Off, ThinkingEffort.Low, ThinkingEffort.High]);
        Assert.Equal(MainModel, composer.Model);

        composer.UpdateSuggestions("/", 1);
        Assert.True(composer.IsSuggestionOpen);
        var agents = composer.Suggestions.Where(static item => item.IsAgent).ToList();
        Assert.Contains(agents, static item => item.AgentName is null && item.Value == "main");
        var worker = Assert.Single(agents, static item => item.AgentName == "Worker");
        Assert.Contains(agents, static item => item.AgentName == "Scout");
        Assert.DoesNotContain(agents, static item => string.Equals(item.AgentName, "Compaction", StringComparison.OrdinalIgnoreCase));

        var accepted = composer.Accept(worker);
        Assert.NotNull(accepted);
        Assert.Equal("/Worker ", accepted!.Value.Text);
        Assert.False(composer.IsSuggestionOpen);
        composer.UpdateSuggestions(accepted.Value.Text, accepted.Value.SelectionEnd);
        Assert.False(composer.IsSuggestionOpen);
        Assert.Equal("Worker", composer.ActiveAgentName);
        Assert.Equal(WorkerModel, composer.Model);
        Assert.Equal(ThinkingEffort.Low, composer.Effort);
        Assert.NotNull(applied);
        Assert.Equal("Worker", applied!.Name);
        Assert.Equal(WorkerModel, applied.Model.Model);

        composer.UpdateSuggestions("/main", "/main".Length);
        var main = Assert.Single(composer.Suggestions, static item => item.IsAgent && item.AgentName is null);
        var back = composer.Accept(main);
        Assert.NotNull(back);
        Assert.Equal("/main ", back!.Value.Text);
        Assert.Null(composer.ActiveAgentName);
        Assert.Equal(MainModel, composer.Model);
        Assert.Equal(ThinkingEffort.High, composer.Effort);
        Assert.NotNull(applied);
        Assert.Equal("Root", applied!.Name);
        Assert.Equal(MainModel, applied.Model.Model);
        Assert.Equal(ThinkingEffort.High, applied.Model.Thinking);
    }

    private ProviderServices Providers()
    {
        var providers = new ProviderServices(Path.Combine(directory, "settings.json"), directory, http);
        providers.Store.Save(
            [
                new ProviderDefinition
                {
                    Id = Provider,
                    PresetId = "custom",
                    DisplayName = "Probe",
                    Protocol = ProviderProtocol.OpenAiCompatible,
                    BaseUrl = "https://example.invalid",
                    CredentialKind = ProviderCredentialKind.ApiKey,
                    Models = [WorkerModel, MainModel],
                    DefaultModel = MainModel,
                    Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
                },
            ],
            Provider,
            ContextWindowDefault.Empty,
            providers.Catalog.ModelCatalogSourceUrl);
        providers.Reload();
        Assert.True(providers.Catalog.IsConfigured);
        return providers;
    }
}
