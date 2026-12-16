using Forge.Abstractions;
using Forge.Acp.Protocol;

namespace Forge.App.Providers;

/// <summary>The thinking steps one ACP model offers, plus the agent's values this app's seven-step enum cannot express.</summary>
internal sealed record AcpModelThinking(IReadOnlyList<ThinkingEffort> Steps, IReadOnlyList<string> Unmapped);

/// <summary>
/// What one ACP provider's probe last read from its agent's <c>configOptions</c>: the model list and, per model, the thinking
/// steps that model offers (forge-app-settings R9). It is a cache of the agent's own answer - the agent decides, nothing here
/// is a written-down model table - and the session's own <c>set_config_option</c> answers refresh the per-model entry.
/// </summary>
internal sealed class AcpModelSurface
{
    /// <summary>The process-wide surface the catalogue reads (a probe from the settings page or a session fills it).</summary>
    public static AcpModelSurface Shared { get; } = new();

    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> byProvider = new(StringComparer.Ordinal);

    /// <summary>Replaces what one provider's probe reported: its models in the agent's order and each model's thinking option.</summary>
    public void Set(string providerId, IReadOnlyList<string> models, IReadOnlyList<AcpConfigOption> configOptions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(configOptions);

        var thinking = AcpSessionConfig.Find(configOptions, "thought_level");
        var (steps, unmapped) = AcpThinking.Steps(thinking);
        var modelThinking = new Dictionary<string, AcpModelThinking>(StringComparer.Ordinal);
        var currentModel = AcpSessionConfig.Find(configOptions, "model")?.CurrentValue;
        if (!string.IsNullOrWhiteSpace(currentModel))
        {
            // The option set a session reports describes its current model; other models learn their steps from the
            // set_config_option answer that switches to them.
            modelThinking[currentModel] = new AcpModelThinking(steps, unmapped);
        }

        lock (gate)
        {
            var previous = byProvider.TryGetValue(providerId, out var existing) ? existing.Thinking : new Dictionary<string, AcpModelThinking>(StringComparer.Ordinal);
            foreach (var (model, known) in modelThinking)
            {
                previous[model] = known;
            }

            byProvider[providerId] = new Entry([.. models], previous, steps, unmapped);
        }
    }

    /// <summary>Records the option set a <c>set_config_option</c> answer carried (the model it switched to, with its steps).</summary>
    public void Observe(string providerId, IReadOnlyList<AcpConfigOption> configOptions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(configOptions);

        var model = AcpSessionConfig.Find(configOptions, "model")?.CurrentValue;
        var thinking = AcpSessionConfig.Find(configOptions, "thought_level");
        var (steps, unmapped) = AcpThinking.Steps(thinking);
        lock (gate)
        {
            if (!byProvider.TryGetValue(providerId, out var entry))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(model))
            {
                entry.Thinking[model] = new AcpModelThinking(steps, unmapped);
            }
        }
    }

    /// <summary>The probed model list of one provider, or null when nothing was probed yet.</summary>
    public IReadOnlyList<string>? ModelsOf(string providerId)
    {
        lock (gate)
        {
            return byProvider.TryGetValue(providerId, out var entry) ? entry.Models : null;
        }
    }

    /// <summary>The steps this provider's agent offers for one model; <see cref="ThinkingEffort.Off"/> alone when unknown.</summary>
    public IReadOnlyList<ThinkingEffort> ThinkingStepsFor(string providerId, string? modelId)
    {
        lock (gate)
        {
            if (!byProvider.TryGetValue(providerId, out var entry))
            {
                return [ThinkingEffort.Off];
            }

            return modelId is { Length: > 0 } && entry.Thinking.TryGetValue(modelId, out var known)
                ? known.Steps
                : entry.FallbackSteps;
        }
    }

    /// <summary>The values the agent offered for the model that are outside the seven-step enum (shown as unselectable, with why).</summary>
    public IReadOnlyList<string> UnmappedFor(string providerId, string? modelId)
    {
        lock (gate)
        {
            if (!byProvider.TryGetValue(providerId, out var entry))
            {
                return [];
            }

            return modelId is { Length: > 0 } && entry.Thinking.TryGetValue(modelId, out var known)
                ? known.Unmapped
                : entry.FallbackUnmapped;
        }
    }

    /// <summary>Forgets one provider's probe (its definition was removed or edited).</summary>
    public void Forget(string providerId)
    {
        lock (gate)
        {
            byProvider.Remove(providerId);
        }
    }

    private sealed class Entry(IReadOnlyList<string> models, Dictionary<string, AcpModelThinking> thinking, IReadOnlyList<ThinkingEffort> fallbackSteps, IReadOnlyList<string> fallbackUnmapped)
    {
        public IReadOnlyList<string> Models { get; } = models;

        public Dictionary<string, AcpModelThinking> Thinking { get; } = thinking;

        public IReadOnlyList<ThinkingEffort> FallbackSteps { get; } = fallbackSteps;

        public IReadOnlyList<string> FallbackUnmapped { get; } = fallbackUnmapped;
    }
}
