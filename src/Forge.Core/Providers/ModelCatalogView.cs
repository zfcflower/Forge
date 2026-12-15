using System.Collections.Concurrent;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>
/// The lookup side of the fetched catalog: given the provider a model is asked for on and the model id, it answers the
/// catalog entry that applies. Immutable, built once per snapshot, and shared by every reader — the settings page, the
/// session readout and the reasoning dial all ask it the same question.
/// </summary>
/// <remarks>
/// <para>
/// <b>Provider first, model id second.</b> The catalog prices the same model differently per provider (an aggregator adds
/// margin over first-party list prices), so a provider the app knows how to map answers from its own catalog entry. A preset it
/// cannot map is still mapped by name: when the provider's own id or display name equals a catalog provider's id, that entry is
/// the drawer to look in, because the name is the user's declaration of which gateway this is. Only a provider nobody can name
/// falls back to the entry for that model id wherever the catalog has it, because showing a plausible list price beats showing
/// none: this data only ever feeds a display estimate, and the provider's own <c>/models</c> answer still wins over it.
/// </para>
/// <para>
/// Model ids are matched after <see cref="ModelIdRules.Normalize"/>: exact id first, then the longest known id the model id
/// extends with a snapshot suffix (<c>claude-sonnet-4-5-20250929</c> → <c>claude-sonnet-4-5</c>), then the longest known id
/// the model id contains.
/// </para>
/// </remarks>
public sealed class ModelCatalogView
{
    /// <summary>
    /// First-party and gateway providers, most authoritative first: they win a model id the catalog lists several times. An
    /// aggregator re-lists other providers' models with its own derived figures (a share of the window rather than a reported
    /// cap), so it ranks after the gateways it summarizes — its entry is the fallback, never the winner over the gateway itself.
    /// </summary>
    private static readonly string[] ProviderPriority =
    [
        "anthropic", "openai", "google", "xai", "deepseek", "moonshotai", "meta", "github-copilot",
        "opencode", "opencode-go", "openrouter",
    ];

    /// <summary>The Forge presets the catalog knows about, as preset id → catalog provider id.</summary>
    private static readonly Dictionary<string, string> PresetProviders = new(StringComparer.Ordinal)
    {
        [ProviderPresets.AnthropicId] = "anthropic",
        [ProviderPresets.OpenAiId] = "openai",
        [ProviderPresets.CopilotId] = "github-copilot",
        [ProviderPresets.OpenRouterId] = "openrouter",
        [ProviderPresets.KimiId] = "moonshotai",
        [ProviderPresets.MetaId] = "meta",
        [ProviderPresets.XAiId] = "xai",
        // Both Google ways in serve Google's own models, so both read the same catalogue drawer.
        [ProviderPresets.GoogleGeminiId] = "google",
        [ProviderPresets.VertexId] = "google",
        // OpenAI's one preset covers both ways in — a platform key and a ChatGPT plan — and both are OpenAI's own models.
    };

    // Built lazily per queried provider: the catalog holds hundreds of providers while a session only consults the few
    // the user configured, so indexing every drawer up front wastes megabytes of dictionaries and sorted arrays.
    private readonly ConcurrentDictionary<string, ProviderIndex> byProvider = new(concurrencyLevel: 1, capacity: 4, StringComparer.Ordinal);
    private readonly Lock globalGate = new();
    private volatile GlobalIndex? globalIndex;

    private ModelCatalogView(ModelCatalogSnapshot? snapshot)
    {
        Snapshot = snapshot;
    }

    /// <summary>No catalog cached yet: every lookup answers "unknown" and the built-in table decides.</summary>
    public static ModelCatalogView Empty { get; } = new(null);

    /// <summary>The snapshot this view was built from, or <c>null</c> for <see cref="Empty"/>.</summary>
    public ModelCatalogSnapshot? Snapshot { get; }

    /// <summary>When the catalog was fetched, or <c>null</c> when nothing was ever fetched.</summary>
    public DateTimeOffset? FetchedAt => Snapshot is { } snapshot && snapshot.FetchedAt != DateTimeOffset.MinValue
        ? snapshot.FetchedAt
        : null;

    /// <summary>The URL the cached catalog came from.</summary>
    public string? SourceUrl => Snapshot?.SourceUrl;

    public int ProviderCount => Snapshot?.Providers.Count ?? 0;

    public int ModelCount => Snapshot?.ModelCount ?? 0;

    /// <summary>Builds a view over a snapshot (or the empty view for <c>null</c>).</summary>
    public static ModelCatalogView Create(ModelCatalogSnapshot? snapshot) => snapshot is null ? Empty : new ModelCatalogView(snapshot);

    /// <summary>The catalog provider id a preset maps to, or <c>null</c> when this build does not know the preset.</summary>
    public static string? ProviderIdForPreset(string? presetId) =>
        string.IsNullOrWhiteSpace(presetId) ? null : PresetProviders.GetValueOrDefault(presetId);

    /// <summary>The normalized model id the lookup compares on: a cache keys its rows by the same normalization the view matches them with.</summary>
    public static string NormalizeModelId(string? modelId) => ModelIdRules.Normalize(modelId);

    /// <summary>The catalog entry for one model on one provider, or <c>null</c> when the catalog says nothing about it.</summary>
    /// <param name="presetId">The preset the provider was created from; a preset this build can map names the catalog provider.</param>
    /// <param name="providerId">The connected provider's own id; when it names a catalog provider, that entry is the drawer.</param>
    /// <param name="providerName">The connected provider's display name, the second chance when the id names no catalog provider.</param>
    /// <param name="modelId">The model to look up, normalized before every comparison.</param>
    public ModelCatalogModel? Find(string? presetId, string? providerId, string? providerName, string? modelId)
    {
        var normalized = ModelIdRules.Normalize(modelId);
        if (normalized.Length == 0 || Snapshot is null)
        {
            return null;
        }

        if (ProviderIdForPreset(presetId) is { } presetProvider
            && IndexFor(presetProvider) is { } index
            && index.Find(normalized) is { } mapped)
        {
            return mapped;
        }

        // Second chance: the provider's own name. A name that equals a catalog provider's id is the user saying which
        // gateway this is, so its entry wins by identity and the no-identity fallback below never gets consulted - an
        // aggregator re-listing the same model id cannot claim it first. Exact after trim and case; a name no catalog
        // provider carries falls through.
        var own = Drawer(providerId) ?? Drawer(providerName);
        if (own?.Find(normalized) is { } entry)
        {
            return entry;
        }

        return FindGlobal(normalized);
    }

    /// <summary>
    /// The catalog provider a connected provider's own key names, matched exactly after trim and case. Catalog keys are
    /// lowercase; the name is the user's declaration, so anything beyond trimming and case is a guess this refuses to make.
    /// </summary>
    private ProviderIndex? Drawer(string? key)
    {
        var trimmed = key?.Trim().ToLowerInvariant();
        return trimmed is { Length: > 0 } ? IndexFor(trimmed) : null;
    }

    private ProviderIndex? IndexFor(string providerId)
    {
        if (byProvider.TryGetValue(providerId, out var cached))
        {
            return cached;
        }

        if (Snapshot is null || !Snapshot.Providers.TryGetValue(providerId, out var models))
        {
            return null;
        }

        return byProvider.GetOrAdd(providerId, static (_, m) => ProviderIndex.Create(m), models);
    }

    /// <summary>The resolved metadata for one model: the entry as <see cref="ModelMetadata"/>, or unknown.</summary>
    public ModelMetadata Lookup(string? presetId, string? providerId, string? providerName, string? modelId) =>
        Find(presetId, providerId, providerName, modelId)?.ToMetadata() ?? ModelMetadata.Unknown;

    /// <summary>The reasoning steps the catalog knows for one model, or <c>null</c>; the caller falls back to its own table.</summary>
    public IReadOnlyList<ThinkingEffort>? ReasoningStepsFor(string? presetId, string? providerId, string? providerName, string? modelId) =>
        Find(presetId, providerId, providerName, modelId)?.ReasoningSteps;

    private ModelCatalogModel? FindGlobal(string normalized)
    {
        if (Snapshot is null)
        {
            return null;
        }

        var global = globalIndex ?? BuildGlobalIndex();
        if (global.Exact.TryGetValue(normalized, out var exact))
        {
            return exact;
        }

        foreach (var (id, model) in global.Bases)
        {
            if (normalized.Length > id.Length
                && normalized.StartsWith(id, StringComparison.Ordinal)
                && ModelIdRules.IsSnapshotSuffix(normalized.AsSpan(id.Length)))
            {
                return model;
            }
        }

        return null;
    }

    private GlobalIndex BuildGlobalIndex()
    {
        lock (globalGate)
        {
            if (globalIndex is { } existing)
            {
                return existing;
            }

            // The global index answers for providers this build cannot map. Priority order decides which provider's entry
            // wins; the remaining providers follow alphabetically so the choice is at least deterministic.
            var exact = new Dictionary<string, ModelCatalogModel>(StringComparer.Ordinal);
            foreach (var providerId in OrderedProviderIds(Snapshot!))
            {
                if (!Snapshot!.Providers.TryGetValue(providerId, out var models))
                {
                    continue;
                }

                foreach (var (modelId, model) in models)
                {
                    var normalized = ModelIdRules.Normalize(modelId);
                    if (normalized.Length > 0)
                    {
                        exact.TryAdd(normalized, model);
                    }
                }
            }

            // Longest first: the most specific base wins over the family it belongs to.
            var bases = exact
                .OrderByDescending(static pair => pair.Key.Length)
                .Select(static pair => (pair.Key, pair.Value))
                .ToArray();
            var created = new GlobalIndex(exact, bases);
            globalIndex = created;
            return created;
        }
    }

    private sealed class GlobalIndex(
        Dictionary<string, ModelCatalogModel> exact,
        (string Id, ModelCatalogModel Model)[] bases)
    {
        public Dictionary<string, ModelCatalogModel> Exact { get; } = exact;

        public (string Id, ModelCatalogModel Model)[] Bases { get; } = bases;
    }

    private static IEnumerable<string> OrderedProviderIds(ModelCatalogSnapshot snapshot)
    {
        foreach (var providerId in ProviderPriority)
        {
            if (snapshot.Providers.ContainsKey(providerId))
            {
                yield return providerId;
            }
        }

        foreach (var providerId in snapshot.Providers.Keys.Order(StringComparer.Ordinal))
        {
            if (!ProviderPriority.Contains(providerId, StringComparer.Ordinal))
            {
                yield return providerId;
            }
        }
    }

    /// <summary>One provider's models, keyed and ordered for the three-pass match.</summary>
    private sealed class ProviderIndex
    {
        private readonly Dictionary<string, ModelCatalogModel> exact;
        private readonly (string Id, ModelCatalogModel Model)[] longestFirst;

        private ProviderIndex(Dictionary<string, ModelCatalogModel> exact)
        {
            this.exact = exact;
            longestFirst = [.. exact
                .OrderByDescending(static pair => pair.Key.Length)
                .Select(static pair => (pair.Key, pair.Value))];
        }

        public static ProviderIndex Create(IReadOnlyDictionary<string, ModelCatalogModel> models)
        {
            var exact = new Dictionary<string, ModelCatalogModel>(StringComparer.Ordinal);
            foreach (var (modelId, model) in models)
            {
                var normalized = ModelIdRules.Normalize(modelId);
                if (normalized.Length > 0)
                {
                    exact.TryAdd(normalized, model);
                }
            }

            return new ProviderIndex(exact);
        }

        public ModelCatalogModel? Find(string normalized)
        {
            if (exact.TryGetValue(normalized, out var found))
            {
                return found;
            }

            foreach (var (id, model) in longestFirst)
            {
                if (normalized.Length > id.Length
                    && normalized.StartsWith(id, StringComparison.Ordinal)
                    && ModelIdRules.IsSnapshotSuffix(normalized.AsSpan(id.Length)))
                {
                    return model;
                }
            }

            foreach (var (id, model) in longestFirst)
            {
                if (normalized.Contains(id, StringComparison.Ordinal))
                {
                    return model;
                }
            }

            return null;
        }
    }
}
