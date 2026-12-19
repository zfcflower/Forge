using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Prompts.Templates;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The hidden compaction agent/prompt template ids never reach the prompt store's listing, the template snapshot or the
/// composer's agent list, while the explicit <c>agents.compaction</c> settings entry stays readable.
/// </summary>
public sealed class HiddenCompactionTemplateTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-hidden-compaction-");

    public void Dispose() => TempDirectories.Delete(directory);

    [Fact]
    public void Compaction_templates_are_hidden_from_lists_and_resolution_but_regular_templates_still_load()
    {
        var user = Path.Combine(directory, "user");
        Directory.CreateDirectory(Path.Combine(user, "agents"));
        Directory.CreateDirectory(Path.Combine(user, "prompts"));
        File.WriteAllText(
            Path.Combine(user, "agents", "compaction.md"),
            "---\ndescription: hidden compaction agent\ntools: read\n---\nNever shown.\n");
        File.WriteAllText(Path.Combine(user, "prompts", "compaction.md"), "Hidden compaction prompt.\n");
        File.WriteAllText(
            Path.Combine(user, "agents", "custom.md"),
            "---\nname: Custom\ndescription: visible custom agent\ntools: read\n---\nCustom body.\n");

        var store = new PromptTemplateStore(PromptTemplateRegistry.Core, user);

        var entries = store.List(workspace: null);
        Assert.DoesNotContain(entries, entry => entry.Ref.Kind == PromptTemplateKind.Agent && entry.Ref.Id == "compaction");
        Assert.DoesNotContain(entries, entry => entry.Ref.Kind == PromptTemplateKind.Slot && entry.Ref.Id == "compaction");
        Assert.Contains(entries, entry => entry.Ref.Kind == PromptTemplateKind.Agent && entry.Ref.Id == "custom");

        var set = store.Resolve(workspace: null);
        Assert.Equal("custom", Assert.Single(set.ResolvedAgents, agent => agent.Definition.Name == "Custom").Id);
        Assert.DoesNotContain(set.ResolvedAgents, agent => AgentIds.IsHidden(agent.Id));
        Assert.Null(set.FindAgent("Compaction"));

        // The hidden id is still a valid key for the settings-file compaction model entry.
        Assert.True(AgentIds.IsKnown(AgentIds.Compaction));
    }
}
