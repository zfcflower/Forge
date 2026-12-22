using Forge.Abstractions;
using Forge.Acp.Protocol;

namespace Forge.App.Providers;

/// <summary>The thinking steps one ACP model offers, plus the agent's values this app's seven-step enum cannot express.</summary>
internal sealed record AcpModelThinking(IReadOnlyList<ThinkingEffort> Steps, IReadOnlyList<string> Unmapped);

/// <summary>Immutable-shaped snapshot of one ACP provider's probed surface stored inside <c>provider-models.json</c>.</summary>
internal sealed record AcpSurfaceSnapshot(
    IReadOnlyList<string> Models,
    Dictionary<string, AcpModelThinking> Thinking,
    IReadOnlyList<ThinkingEffort> FallbackSteps,
    IReadOnlyList<string> FallbackUnmapped);

/// <summary>
/// What one ACP provider's probe last read from its agent's <c>configOptions</c>: the model list and, per model, the thinking
/// steps that model offers. It is a cache of the agent's own answer - the agent decides, nothing here
/// is a written-down model table - and the session's own <c>set_config_option</c> answers refresh the per-model entry.
/// Persisted inside <c>provider-models.json</c> via <see cref="ProviderModelCache"/> so reasoning levels survive restarts.
/// </summary>
internal sealed class AcpModelSurface
{
    /// <summary>The process-wide surface the catalogue reads (a probe from the settings page or a session fills it).</summary>
    public static AcpModelSurface Shared { get; } = new();

    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> byProvider = new(StringComparer.Ordinal);
    private ProviderModelCache? cache;

    /// <summary>Binds the backing <see cref="ProviderModelCache"/> and hydrates any persisted ACP model/thinking entries
    /// once its background disk load finishes (never blocking the startup thread with a second synchronous file read).</summary>
    public void Attach(ProviderModelCache backingCache)
    {
        ArgumentNullException.ThrowIfNull(backingCache);
        lock (gate)
        {
            if (!ReferenceEquals(cache, backingCache))
            {
                byProvider.Clear();
                cache = backingCache;
            }
        }

        if (backingCache.Loaded.IsCompleted)
        {
            HydrateFrom(backingCache);
            return;
        }

        _ = HydrateWhenLoadedAsync(backingCache);
    }

    private async Task HydrateWhenLoadedAsync(ProviderModelCache backingCache)
    {
        try
        {
            await backingCache.Loaded.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        HydrateFrom(backingCache);
    }

    private void HydrateFrom(ProviderModelCache backingCache)
    {
        var loaded = backingCache.GetAcpSurface();
        lock (gate)
        {
            if (!ReferenceEquals(cache, backingCache))
            {
                return;
            }

            foreach (var (providerId, snapshot) in loaded)
            {
                if (string.IsNullOrWhiteSpace(providerId) || byProvider.ContainsKey(providerId))
                {
                    continue;
                }

                byProvider[providerId] = new Entry(
                    [.. snapshot.Models],
                    new Dictionary<string, AcpModelThinking>(snapshot.Thinking, StringComparer.Ordinal),
                    [.. snapshot.FallbackSteps],
                    [.. snapshot.FallbackUnmapped]);
            }
        }
    }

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

        ProviderModelCache? target;
        Dictionary<string, AcpSurfaceSnapshot>? snapshot = null;
        lock (gate)
        {
            var previous = byProvider.TryGetValue(providerId, out var existing)
                ? existing.Thinking
                : new Dictionary<string, AcpModelThinking>(StringComparer.Ordinal);
            foreach (var (model, known) in modelThinking)
            {
                previous[model] = known;
            }

            byProvider[providerId] = new Entry([.. models], previous, steps, unmapped);
            target = cache;
            if (target is not null)
            {
                snapshot = SnapshotLocked();
            }
        }

        if (target is not null && snapshot is not null)
        {
            target.SetAcpSurface(snapshot);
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
        ProviderModelCache? target = null;
        Dictionary<string, AcpSurfaceSnapshot>? snapshot = null;
        lock (gate)
        {
            if (!byProvider.TryGetValue(providerId, out var entry) || string.IsNullOrWhiteSpace(model))
            {
                return;
            }

            entry.Thinking[model] = new AcpModelThinking(steps, unmapped);
            target = cache;
            if (target is not null)
            {
                snapshot = SnapshotLocked();
            }
        }

        if (target is not null && snapshot is not null)
        {
            target.SetAcpSurface(snapshot);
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
        ProviderModelCache? target = null;
        Dictionary<string, AcpSurfaceSnapshot>? snapshot = null;
        lock (gate)
        {
            if (!byProvider.Remove(providerId))
            {
                return;
            }

            target = cache;
            if (target is not null)
            {
                snapshot = SnapshotLocked();
            }
        }

        if (target is not null && snapshot is not null)
        {
            target.SetAcpSurface(snapshot);
        }
    }

    private Dictionary<string, AcpSurfaceSnapshot> SnapshotLocked()
    {
        var result = new Dictionary<string, AcpSurfaceSnapshot>(byProvider.Count, StringComparer.Ordinal);
        foreach (var (providerId, entry) in byProvider)
        {
            result[providerId] = new AcpSurfaceSnapshot(
                [.. entry.Models],
                new Dictionary<string, AcpModelThinking>(entry.Thinking, StringComparer.Ordinal),
                [.. entry.FallbackSteps],
                [.. entry.FallbackUnmapped]);
        }

        return result;
    }

    private sealed class Entry(IReadOnlyList<string> models, Dictionary<string, AcpModelThinking> thinking, IReadOnlyList<ThinkingEffort> fallbackSteps, IReadOnlyList<string> fallbackUnmapped)
    {
        public IReadOnlyList<string> Models { get; } = models;

        public Dictionary<string, AcpModelThinking> Thinking { get; } = thinking;

        public IReadOnlyList<ThinkingEffort> FallbackSteps { get; } = fallbackSteps;

        public IReadOnlyList<string> FallbackUnmapped { get; } = fallbackUnmapped;
    }
}
