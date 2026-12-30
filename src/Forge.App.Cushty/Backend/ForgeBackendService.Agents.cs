using Forge.Abstractions;
using Forge.Core.Prompts;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;

namespace Forge.App.Cushty.Backend;

internal sealed partial class ForgeBackendService
{
    private AgentDefinition? ResolveSessionAgentDefinition(
        string? agentName,
        string workspaceDir,
        ForgeConfiguredModel fallbackModel)
    {
        if (string.IsNullOrWhiteSpace(agentName))
        {
            return null;
        }

        var templates = ForgeComposerTemplates.Resolve(ForgeSettingsStore.UserForgeDirectory, workspaceDir);
        var resolved = templates.FindAgent(agentName);
        if (resolved is null)
        {
            return null;
        }

        return ResolveAgentTemplate(resolved, ForgeSettingsStore.LoadAgentDefaults(_paths.SettingsPath), fallbackModel);
    }

    private IReadOnlyList<AgentDefinition> ResolveAgentDefinitions(
        string workspaceDir,
        ForgeConfiguredModel fallbackModel,
        ForgeSkillSnapshot? skills)
    {
        var templates = ForgeComposerTemplates.Resolve(ForgeSettingsStore.UserForgeDirectory, workspaceDir);
        var defaults = ForgeSettingsStore.LoadAgentDefaults(_paths.SettingsPath);
        var merged = new List<AgentDefinition>(templates.ResolvedAgents.Count + BuiltInAgents.All.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resolved in templates.ResolvedAgents)
        {
            var definition = ResolveAgentTemplate(resolved, defaults, fallbackModel);
            if (names.Add(definition.Name))
            {
                merged.Add(skills is null ? definition : skills.Decorate(definition));
            }
        }

        foreach (var builtIn in BuiltInAgents.All)
        {
            if (names.Add(builtIn.Name))
            {
                merged.Add(skills is null ? builtIn : skills.Decorate(builtIn));
            }
        }

        return merged;
    }

    private static AgentDefinition ResolveAgentTemplate(
        ResolvedAgent resolved,
        IReadOnlyDictionary<string, ForgeAgentDefaultEntry> defaults,
        ForgeConfiguredModel fallbackModel)
    {
        var definition = resolved.Definition;
        if (!string.Equals(definition.Model.Model, "default", StringComparison.OrdinalIgnoreCase))
        {
            return definition;
        }

        ForgeAgentDefaultEntry? entry = null;
        if (!string.Equals(resolved.Id, "worker", StringComparison.OrdinalIgnoreCase))
        {
            defaults.TryGetValue(resolved.Id, out entry);
        }

        if (entry is null)
        {
            defaults.TryGetValue("worker", out entry);
        }

        ModelSettings model;
        if (entry is not null)
        {
            var thinking = Enum.TryParse<ThinkingEffort>(entry.Thinking, ignoreCase: true, out var parsed)
                ? parsed
                : ThinkingEffort.Off;
            thinking = ForgeUsageFormatter.ClampThinkingEffort(thinking, ThinkingLevels.For(entry.Model));
            model = new ModelSettings(entry.Model, thinking, null, entry.ProviderId);
        }
        else
        {
            model = new ModelSettings(fallbackModel.ModelId, ThinkingEffort.Off, null, fallbackModel.ProviderId);
        }

        return definition with
        {
            Model = resolved.ExplicitThinking ? model with { Thinking = definition.Model.Thinking } : model,
        };
    }

    private AgentDefinition ResolveTurnRootDefinition(
        SessionInfo session,
        string workspaceDir,
        ModelSettings modelSettings,
        ForgeConfiguredModel configuredModel,
        AgentDefinition? requested,
        ForgeSkillSnapshot? skills)
    {
        var selected = requested ?? ResolveSessionAgentDefinition(session.AgentKind, workspaceDir, configuredModel);
        if (selected is null)
        {
            selected = new AgentDefinition("Root", "Main coding agent.", string.Empty, modelSettings);
        }

        var effectiveModel = requested?.Model is { } requestedModel &&
                             !string.IsNullOrWhiteSpace(requestedModel.Model) &&
                             !string.Equals(requestedModel.Model, "default", StringComparison.OrdinalIgnoreCase)
            ? requestedModel
            : modelSettings;
        selected = selected with { Model = effectiveModel };
        if (skills is not null && !selected.Prompt.Contains("<skills>", StringComparison.Ordinal))
        {
            selected = ForgeSkillPrompt.DecorateRoot(selected, skills);
        }

        var chatRendering = ForgeChatRenderingPrompt.Build(
            ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath).ChatMermaidDiagramTypes);
        if (chatRendering.Length > 0 && !selected.Prompt.Contains("<chat-rendering>", StringComparison.Ordinal))
        {
            selected = selected with
            {
                Prompt = selected.Prompt.Length == 0 ? chatRendering : selected.Prompt + "\n\n" + chatRendering,
            };
        }

        return selected;
    }
}
