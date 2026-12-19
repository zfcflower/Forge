using Forge.Abstractions;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.Skills;
using Forge.App.ViewModels;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Sending <c>/skill-name args</c> from the composer resolves the skill entry's full <c>SKILL.md</c> and keeps the words
/// after the name; built-in local commands, ordinary text and unknown names are not skill invocations.
/// </summary>
public sealed class ComposerSkillInvocationTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-composer-skill-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public void Slash_skill_resolves_the_body_and_arguments_while_builtins_stay_commands()
    {
        Directory.CreateDirectory(directory);
        var skill = Path.Combine(directory, ".forge", "skills", "sample-skill");
        Directory.CreateDirectory(skill);
        File.WriteAllText(
            Path.Combine(skill, "SKILL.md"),
            "---\nname: sample-skill\ndescription: Review the change\n---\nReview body.\n");
        var providers = Providers();
        using var composer = new ComposerViewModel(
            providers,
            static (_, _) => { },
            new ComposerPreferences(Path.Combine(directory, "composer.json")),
            directory,
            fileSource: _ => Task.FromResult<IReadOnlyList<string>>([]),
            skillSource: () => SkillCatalog.Discover(SkillSources.Resolve(directory, null, null, null)).Skills,
            templateSource: () => PromptTemplateSet.BuiltIn());

        var invocation = composer.MatchSkillInvocation("/sample-skill fix the bug");

        Assert.NotNull(invocation);
        Assert.Equal("sample-skill", invocation!.Name);
        Assert.Contains("Review body.", invocation.Body, StringComparison.Ordinal);
        Assert.Equal("fix the bug", invocation.Arguments);
        Assert.Equal("/sample-skill fix the bug", invocation.DisplayText);
        Assert.Equal(invocation.Body + "\n\nfix the bug", invocation.MessageText);
        Assert.Null(composer.MatchSkillInvocation("/cd nested"));
        Assert.Null(composer.MatchSkillInvocation("plain text"));
        Assert.Null(composer.MatchSkillInvocation("/missing"));
    }

    private ProviderServices Providers()
    {
        var providers = new ProviderServices(Path.Combine(directory, "settings.json"), directory, http);
        providers.Store.Save(
            [
                new ProviderDefinition
                {
                    Id = "probe",
                    PresetId = "custom",
                    DisplayName = "Probe",
                    Protocol = ProviderProtocol.OpenAiCompatible,
                    BaseUrl = "https://example.invalid",
                    CredentialKind = ProviderCredentialKind.ApiKey,
                    Models = ["model-a"],
                    DefaultModel = "model-a",
                    Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
                },
            ],
            "probe",
            ContextWindowDefault.Empty,
            providers.Catalog.ModelCatalogSourceUrl);
        providers.Reload();
        return providers;
    }
}
