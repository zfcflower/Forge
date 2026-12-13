using Forge.Abstractions;

namespace Forge.App.Agents;

/// <summary>
/// The kind definitions a live host was last given, plus the refresh that applies the settings page's agent models to them.
/// <para>Keeping the snapshot with the computation is what makes a save that returns to an earlier value work: each refresh
/// compares the settings against what the host actually runs now, never against what it was built with. A refresh whose values
/// all stayed returns the same list instance and allocates nothing, so a save of an unrelated row costs no array at all; only a
/// kind whose model or thinking step really moved is copied, and only into a new list the host receives as a whole.</para>
/// <para>A definition whose kind has no rule (its template pinned its own model, or it is the root) is never touched. A rule's
/// <see cref="AgentModelDefault.ExplicitThinking"/> keeps a template's pinned thinking step, exactly as the host build does.
/// Not thread-safe: the runtime computes under its own gate.</para>
/// </summary>
internal sealed class AgentModelRefresh
{
    private IReadOnlyList<AgentDefinition> current;

    public AgentModelRefresh(IReadOnlyList<AgentDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        current = definitions;
    }

    /// <summary>
    /// Applies <paramref name="resolve"/> through <paramref name="rules"/>: returns the list the host should run, which is
    /// the current list itself when nothing moved. A changed list becomes the new baseline, so the next call compares against
    /// what the host was just given.
    /// </summary>
    /// <param name="rules">Which kinds take their model from settings, and whether their template pinned the thinking step.</param>
    /// <param name="resolve">The settings page's current settings for a template id; null keeps the definition's own.</param>
    /// <param name="changed">Whether at least one definition was replaced.</param>
    public IReadOnlyList<AgentDefinition> Apply(
        IReadOnlyDictionary<string, AgentModelDefault> rules,
        Func<string, ModelSettings?> resolve,
        out bool changed)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(resolve);
        AgentDefinition[]? refreshed = null;
        for (var index = 0; index < current.Count; index++)
        {
            var definition = current[index];
            if (!rules.TryGetValue(definition.Name, out var rule) || resolve(rule.TemplateId) is not { } configured)
            {
                continue;
            }

            // A template that pinned its thinking keeps that step; the settings default then only picks model and provider.
            var model = rule.ExplicitThinking ? configured with { Thinking = definition.Model.Thinking } : configured;
            if (model.Equals(definition.Model))
            {
                continue;
            }

            // Copy-on-first-change: an unchanged save keeps the same list instance and allocates nothing.
            refreshed ??= [.. current];
            refreshed[index] = definition with { Model = model };
        }

        changed = refreshed is not null;
        if (refreshed is not null)
        {
            current = refreshed;
        }

        return current;
    }
}
