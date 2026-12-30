using Forge.Abstractions;
using Forge.App.Cushty.Backend;
using Forge.Core.Providers;

namespace Forge.App.Cushty.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const string ComposerTodoRule =
        "This chat has a shared TODO list — your live plan for the conversation, which the user edits too.\n" +
        "A pending loose item already in that list is promoted into its own group when you take it into work, regardless of size.\n" +
        "When the user asks for a plan or new work needs at least three substantive execution steps, read the todos skill, create a concise plan once the task is understood enough to plan, and keep it current.";

    private AgentDefinition? _composerAgentKind;

    /// <summary>
    /// Switches the root agent kind, matching the old ComposerViewModel.SwitchAgent: null/empty restores the main kind
    /// (and the main default model chip when one is configured); a named kind resolves its template with settings
    /// defaults, moves the model/effort chip with it, and persists the kind on the live session.
    /// </summary>
    private void SetComposerAgent(string? agentName, bool followMainModelWhenCleared, bool persist)
    {
        if (string.IsNullOrWhiteSpace(agentName))
        {
            _composerAgentKind = null;
            if (followMainModelWhenCleared && ResolveComposerAgentDefault("main") is { Model.Length: > 0 } main)
            {
                FollowComposerAgentModel(main, persist);
            }
            else if (persist)
            {
                PersistentComposerModelSelection();
            }

            return;
        }

        var definition = ResolveComposerAgentDefinition(agentName);
        if (definition is null)
        {
            return;
        }

        _composerAgentKind = definition;
        FollowComposerAgentModel(definition.Model, persist);
    }

    /// <summary>Restores a reopened session's stored root kind without writing the selection back while restoring.</summary>
    private void RestoreComposerAgentKind(string? agentName)
    {
        _composerAgentKind = null;
        if (string.IsNullOrWhiteSpace(agentName))
        {
            return;
        }

        var definition = ResolveComposerAgentDefinition(agentName);
        if (definition is null)
        {
            return;
        }

        _composerAgentKind = definition;
        FollowComposerAgentModel(definition.Model, persist: false);
    }

    private AgentDefinition? ResolveComposerAgentDefinition(string? agentName)
    {
        if (string.IsNullOrWhiteSpace(agentName))
        {
            return null;
        }

        var resolved = ResolveComposerTemplates().FindAgent(agentName);
        if (resolved is null)
        {
            return null;
        }

        var definition = resolved.Definition;
        var model = definition.Model;
        if (string.Equals(model.Model, "default", StringComparison.OrdinalIgnoreCase) &&
            ResolveComposerAgentDefault(resolved.Id) is { } configured)
        {
            // A template with its own thinking step keeps it; settings only pick the model and provider.
            model = resolved.ExplicitThinking ? configured with { Thinking = definition.Model.Thinking } : configured;
        }

        return definition with { Model = model };
    }

    private AgentDefinition BuildLiveRootDefinition(ForgeConfiguredModel model, ThinkingEffort effort) =>
        BuildLiveRootDefinition(model, effort, _composerAgentKind, _discoveredSkills);

    private static AgentDefinition BuildLiveRootDefinition(
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        AgentDefinition? kind,
        IReadOnlyList<ForgeDiscoveredSkill> discoveredSkills)
    {
        var modelSettings = new ModelSettings(
            Model: model.ModelId,
            Thinking: effort,
            ProviderId: model.ProviderId);
        var prompt = kind?.Prompt ?? string.Empty;
        var orchestration = ForgeSkillDiscovery.BuildOrchestrationPrompt(discoveredSkills);
        if (orchestration.Length > 0 && ComposerCanLoadSkills(kind))
        {
            prompt = prompt.Length == 0 ? orchestration : prompt + "\n\n" + orchestration;
        }

        if (ComposerCanUseTodos(kind))
        {
            prompt = prompt.Length == 0 ? ComposerTodoRule : prompt + "\n\n" + ComposerTodoRule;
        }

        return new AgentDefinition(
            kind?.Name ?? "Root",
            kind?.Description ?? "Main coding agent.",
            prompt,
            modelSettings,
            kind?.Permissions);
    }

    private static bool ComposerCanLoadSkills(AgentDefinition? definition) =>
        definition?.Permissions is not { } permissions
        || !permissions.IsDenied(ToolPermissions.PermissionAction("skill"));

    private static bool ComposerCanUseTodos(AgentDefinition? definition) =>
        ComposerCanLoadSkills(definition)
        && (definition?.Permissions is not { } permissions
            || !permissions.IsDenied(ToolPermissions.PermissionAction("todo_list")));
}
