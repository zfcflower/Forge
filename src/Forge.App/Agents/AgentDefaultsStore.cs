using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Abstractions;
using Forge.App.Composition;
using Forge.App.Providers;
using Forge.Core.Providers;
using Forge.Core.Prompts;
using Forge.Core.Prompts.Templates;
using Forge.IO;

namespace Forge.App.Agents;

/// <summary>The agents whose defaults <c>settings.json</c> can pin: the root agent, the four built-in kinds and any user agent.</summary>
internal static class AgentIds
{
    public const string Main = "main";
    public const string Scout = "scout";
    public const string Worker = "worker";
    public const string Plan = "plan";
    public const string Reviewer = "reviewer";

    /// <summary>The hidden compaction agent id whose explicit <c>agents.compaction</c> entry picks the summary model.</summary>
    public const string Compaction = "compaction";

    /// <summary>The root agent and the four built-in kinds, in the order the settings page lists them; user agents follow.</summary>
    public static IReadOnlyList<string> All { get; } = [Main, Scout, Worker, Plan, Reviewer];

    /// <summary>
    /// Whether <paramref name="id"/> can have an entry: a main/built-in id, or any valid prompt template id. An agent's id is
    /// its template id (the file name under <c>agents/</c>), never derived from its name. Other ids stay in the file untouched
    /// but are never loaded.
    /// </summary>
    public static bool IsKnown(string? id) => PromptTemplateIds.IsValid(id);

    /// <summary>The hidden compaction agent id is configured in settings.json but never offered in agent pickers.</summary>
    public static bool IsHidden(string? id) => string.Equals(id, Compaction, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="id"/> is the built-in Reviewer kind's template id (the one the review pipeline spawns).</summary>
    public static bool IsReviewer(string? id) => string.Equals(id, Reviewer, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What one agent runs on: which connected provider (or the default one), which model and how hard it thinks.</summary>
internal sealed record AgentDefault(string? ProviderId, string Model, ThinkingEffort Thinking);

/// <summary>
/// The <c>agents</c> section of <c>settings.json</c>: an agent id mapped to its provider, model and thinking step. It is a
/// sibling of <c>providers</c> and <c>preferences</c> and follows the same file rules as <see cref="ProviderStore"/>:
/// <list type="bullet">
/// <item>the whole file is read as <see cref="JsonNode"/> and only the <c>agents</c> node is replaced, so every section
/// (including ones this build does not model, and agent ids it does not know) survives a save;</item>
/// <item>writes take <see cref="SettingsFileMutex"/> and go through <see cref="AtomicFile"/>;</item>
/// <item>a file that is not valid JSON, or whose root is not an object, is refused rather than overwritten;</item>
/// <item>loading never throws at startup: a missing or damaged <c>agents</c> node is an empty map.</item>
/// </list>
/// <para>Reading is in-memory; <see cref="Reload"/> re-reads after a hand edit. The resolution rule for an agent without
/// an entry is the Worker's entry, otherwise the first model of the first connected provider at Off.</para>
/// </summary>
internal sealed class AgentDefaultsStore
{
    private const string SectionName = "agents";

    private readonly string settingsPath;
    private readonly Lock gate = new();
    private readonly Dictionary<string, AgentDefault> defaults = new(StringComparer.Ordinal);

    public AgentDefaultsStore(string settingsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        this.settingsPath = settingsPath;
        Reload();
    }

    public string SettingsPath => settingsPath;

    /// <summary>Every agent that has an entry; entries whose id is not a valid template id are kept in the file but not loaded.</summary>
    public IReadOnlyDictionary<string, AgentDefault> All
    {
        get
        {
            lock (gate)
            {
                return new Dictionary<string, AgentDefault>(defaults, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>The stored entry of one agent, or <c>null</c> when it inherits; unknown ids always read as <c>null</c>.</summary>
    public AgentDefault? Get(string agentId)
    {
        if (!AgentIds.IsKnown(agentId))
        {
            return null;
        }

        lock (gate)
        {
            return defaults.GetValueOrDefault(agentId);
        }
    }

    /// <summary>Re-reads the file. Never throws for file problems: a damaged file leaves the map empty.</summary>
    public void Reload()
    {
        var loaded = new Dictionary<string, AgentDefault>(StringComparer.Ordinal);
        if (File.Exists(settingsPath))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(settingsPath)) is JsonObject root &&
                    root[SectionName] is JsonObject agents)
                {
                    foreach (var (id, node) in agents)
                    {
                        if (AgentIds.IsKnown(id) && Parse(node) is { } value)
                        {
                            loaded[id] = value;
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                // A broken file is an empty map; the settings page reports a failed write only when the user saves.
            }
        }

        lock (gate)
        {
            defaults.Clear();
            foreach (var (id, value) in loaded)
            {
                defaults[id] = value;
            }
        }
    }

    /// <summary>
    /// Replaces one agent's entry (or removes it when <paramref name="value"/> is <c>null</c>) and writes the file. Reads
    /// the current file under the settings mutex first, so a provider save that happened since <see cref="Reload"/> is
    /// never dropped. Throws <see cref="InvalidOperationException"/> when the file is not valid JSON or its root is not an
    /// object, exactly like <see cref="ProviderStore.Save"/>.
    /// </summary>
    public void Save(string agentId, AgentDefault? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        if (!AgentIds.IsKnown(agentId))
        {
            throw new ArgumentException("Unknown agent id '" + agentId + "'.", nameof(agentId));
        }

        var normalized = value is null || string.IsNullOrWhiteSpace(value.Model)
            ? null
            : new AgentDefault(
                string.IsNullOrWhiteSpace(value.ProviderId) ? null : value.ProviderId.Trim(),
                value.Model.Trim(),
                value.Thinking);

        using var lease = SettingsFileMutex.Acquire(settingsPath);
        var root = ProviderStore.ReadRootForEdit(settingsPath);
        if (root[SectionName] is not JsonObject agents)
        {
            agents = [];
            root[SectionName] = agents;
        }

        if (normalized is null)
        {
            agents.Remove(agentId);
            if (agents.Count == 0)
            {
                root.Remove(SectionName);
            }
        }
        else
        {
            // Keep any field this build does not model (a hand note, a future setting) by editing the existing entry object
            // instead of replacing it.
            var entry = agents[agentId] as JsonObject ?? new JsonObject();
            if (normalized.ProviderId is { } providerId)
            {
                entry["providerId"] = providerId;
            }
            else
            {
                entry.Remove("providerId");
            }

            entry["model"] = normalized.Model;
            entry["thinking"] = ThinkingEfforts.Name(normalized.Thinking);
            agents[agentId] = entry;
        }

        var json = root.ToJsonString(SettingsJson.Indented);
        AtomicFile.WriteAllBytes(settingsPath, Encoding.UTF8.GetBytes(json));
        lock (gate)
        {
            if (normalized is null)
            {
                defaults.Remove(agentId);
            }
            else
            {
                defaults[agentId] = normalized;
            }
        }

        // Outside the lock, so a subscriber that reads the store back cannot deadlock; a save is rare enough that the event's
        // cost never touches a model request.
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Raised after a saved entry became the map's current value: the app re-applies agent models to the live hosts, so the next
    /// spawn or review of an open session uses what the settings page just saved.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// The model settings an agent runs with: its own entry, else the Worker's, else the first model of the first connected
    /// provider at <see cref="ThinkingEffort.Off"/>. The fallback provider is the first one <see cref="ProviderCatalog.Providers"/>
    /// lists, not the default one, so it agrees with the first row the settings page shows. <c>null</c> when no provider is
    /// connected, which keeps the caller's existing "no model" behaviour. The thinking step is clamped to what the model
    /// accepts, never above it.
    /// </summary>
    /// <param name="levels">
    /// The accepted steps per model and provider; defaults to the live catalogue (compiled table first, then the fetched
    /// catalog). A restricted set can be passed instead.
    /// </param>
    public ModelSettings? Resolve(
        string agentId,
        ProviderCatalog catalog,
        Func<string?, string?, IReadOnlyList<ThinkingEffort>>? levels = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (!AgentIds.IsKnown(agentId))
        {
            return null;
        }

        var entry = Get(agentId);
        if (entry is null && !string.Equals(agentId, AgentIds.Worker, StringComparison.Ordinal))
        {
            entry = Get(AgentIds.Worker);
        }

        // No entry anywhere: the model comes from the first connected provider, which only differs from the default one when
        // the user picked another provider as default. An ACP provider only serves the root session:
        // only the root kind (main) may resolve to one; every other kind skips it.
        var isRootKind = string.Equals(agentId, AgentIds.Main, StringComparison.Ordinal);
        ConnectedProvider? Eligible(ConnectedProvider? candidate) =>
            candidate is not null && (isRootKind || catalog.SelectableOutsideRoot(candidate.Id)) ? candidate : null;
        ConnectedProvider? FirstEligible() =>
            catalog.Providers.FirstOrDefault(provider => isRootKind || catalog.SelectableOutsideRoot(provider.Id));
        var target = entry is null
            ? FirstEligible()
            : Eligible(catalog.Find(entry.ProviderId)) ?? Eligible(catalog.Default) ?? FirstEligible();
        if (target is null)
        {
            return null;
        }

        var model = entry?.Model ?? (target.Models.Count > 0 ? target.Models[0] : target.DefaultModel);
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var accepted = (levels ?? ((modelId, providerId) => catalog.ThinkingStepsFor(modelId, providerId)))(model, target.Id);
        var thinking = ThinkingEfforts.Clamp(entry?.Thinking ?? ThinkingEffort.Off, accepted);
        // The cap the request will carry: the user's pin, else the catalogue figure bounded by OutputCeiling.Compatible.
        return new ModelSettings(
            model,
            thinking,
            target.WireMaxOutput(model),
            target.Id);
    }

    /// <summary>
    /// The model the hidden <c>compaction</c> agent uses, from an explicit <c>agents.compaction</c> entry only: unlike
    /// <see cref="Resolve"/> it never inherits the Worker's entry. Null when there is no usable explicit entry or its
    /// provider is unavailable, which makes compaction fall back to the session's model.
    /// </summary>
    public ModelSettings? ResolveCompaction(ProviderCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var entry = Get(AgentIds.Compaction);
        if (entry is null)
        {
            return null;
        }

        var target = string.IsNullOrWhiteSpace(entry.ProviderId)
            ? catalog.Default
            : catalog.Find(entry.ProviderId);
        if (target is null || !catalog.SelectableOutsideRoot(target.Id))
        {
            return null;
        }

        if (target.Models.Count > 0 && !target.Models.Contains(entry.Model, StringComparer.Ordinal))
        {
            return null;
        }

        var accepted = catalog.ThinkingStepsFor(entry.Model, target.Id);
        var thinking = ThinkingEfforts.Clamp(entry.Thinking, accepted);
        return new ModelSettings(entry.Model, thinking, target.WireMaxOutput(entry.Model), target.Id);
    }

    /// <summary>
    /// The model settings a model-spawned sub-agent or a review runs with: the chain of
    /// <see cref="Resolve"/> plus two rules only those kinds take. A configured model the target provider no longer lists
    /// falls back to that provider's default model, then to the first connected non-ACP provider's first model, and stays
    /// as configured when neither exists (the loop's request-time fallback is the second chance). The thinking step is
    /// raised to the kind's floor - Reviewer high, everything else medium - only when the kind has no entry of its own (it
    /// inherits) or the model fell back, and never above what the model accepts. The root (<c>main</c>), user-opened agent
    /// sessions and the UI kind list keep <see cref="Resolve"/>.
    /// </summary>
    public ModelSettings? ResolveSubAgent(
        string agentId,
        ProviderCatalog catalog,
        Func<string?, string?, IReadOnlyList<ThinkingEffort>>? levels = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (!AgentIds.IsKnown(agentId))
        {
            return null;
        }

        var own = Get(agentId);
        var entry = own ?? (string.Equals(agentId, AgentIds.Worker, StringComparison.Ordinal) ? null : Get(AgentIds.Worker));

        // Every kind this resolves is a sub-agent or a review: an ACP provider serves the root session alone
        // so none is a candidate here.
        ConnectedProvider? Eligible(ConnectedProvider? candidate) =>
            candidate is not null && catalog.SelectableOutsideRoot(candidate.Id) ? candidate : null;
        ConnectedProvider? FirstEligible() =>
            catalog.Providers.FirstOrDefault(provider => catalog.SelectableOutsideRoot(provider.Id));
        var target = entry is null
            ? FirstEligible()
            : Eligible(catalog.Find(entry.ProviderId)) ?? Eligible(catalog.Default) ?? FirstEligible();
        if (target is null)
        {
            return null;
        }

        var model = entry?.Model ?? (target.Models.Count > 0 ? target.Models[0] : target.DefaultModel);
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        // A provider that never probed its list cannot say the model is gone: no list = 查不清, no fallback (the loop's
        // request-time fallback is the chance left). A list without the configured model picks the replacement.
        var fellBack = false;
        if (target.Models.Count > 0
            && !target.Models.Contains(model, StringComparer.Ordinal)
            && FallbackChoice(catalog, target, target.Id, model) is { } pick)
        {
            target = pick.Provider;
            model = pick.Model;
            fellBack = true;
        }

        var accepted = (levels ?? ((modelId, providerId) => catalog.ThinkingStepsFor(modelId, providerId)))(model, target.Id);
        var thinking = ThinkingEfforts.Clamp(entry?.Thinking ?? ThinkingEffort.Off, accepted);
        if (own is null || fellBack)
        {
            thinking = RaiseToFloor(thinking, FloorFor(AgentIds.IsReviewer(agentId)), accepted);
        }

        return new ModelSettings(model, thinking, target.WireMaxOutput(model), target.Id);
    }

    /// <summary>
    /// The request-time fallback for a model-spawned sub-agent or a review whose request was refused because its model is
    /// unavailable (forge-core-loop「轮内模型回退」): the provider the failing settings name picks the candidates (one that
    /// is gone or ACP falls to the default provider, then the first connected one), the model follows the same rule the
    /// spawn-time check uses (<see cref="FallbackChoice"/>), and the thinking step is taken at the kind's floor whatever the
    /// failing settings carried. Null = no replacement, the provider error stands.
    /// </summary>
    public ModelSettings? FallbackFor(
        bool reviewer,
        ModelSettings failing,
        ProviderCatalog catalog,
        Func<string?, string?, IReadOnlyList<ThinkingEffort>>? levels = null)
    {
        ArgumentNullException.ThrowIfNull(failing);
        ArgumentNullException.ThrowIfNull(catalog);

        ConnectedProvider? Eligible(ConnectedProvider? candidate) =>
            candidate is not null && catalog.SelectableOutsideRoot(candidate.Id) ? candidate : null;
        var failingProvider = catalog.Find(failing.ProviderId);
        // The identity that actually failed: a blank ProviderId means the default provider, a named one keeps its name even
        // when it is no longer connected, so only that exact provider + model pair is excluded from the candidates.
        var failingIdentity = string.IsNullOrWhiteSpace(failing.ProviderId) ? catalog.Default?.Id : failing.ProviderId;
        var target = Eligible(failingProvider)
                     ?? Eligible(catalog.Default)
                     ?? catalog.Providers.FirstOrDefault(provider => catalog.SelectableOutsideRoot(provider.Id));
        if (target is null || FallbackChoice(catalog, target, failingIdentity, failing.Model) is not { } pick)
        {
            return null;
        }

        var accepted = (levels ?? ((modelId, providerId) => catalog.ThinkingStepsFor(modelId, providerId)))(pick.Model, pick.Provider.Id);
        var thinking = RaiseToFloor(ThinkingEffort.Off, reviewer ? ThinkingEffort.High : ThinkingEffort.Medium, accepted);
        return new ModelSettings(pick.Model, thinking, pick.Provider.WireMaxOutput(pick.Model), pick.Provider.Id);
    }

    /// <summary>
    /// The replacement for a model a provider cannot serve (spawn-time <see cref="ResolveSubAgent"/> and request-time
    /// <see cref="FallbackFor"/> share the rule): the provider's own default model when it lists it, else the first
    /// connected (non-ACP) provider's first model. A candidate is never the failing model identity (provider + model =
    /// the loop's ModelKey), so a failed model is not resent to the same provider; a different provider that serves the
    /// same model id is a different identity and does count. Null when no candidate exists.
    /// </summary>
    private static (ConnectedProvider Provider, string Model)? FallbackChoice(
        ProviderCatalog catalog,
        ConnectedProvider target,
        string? failingProviderId,
        string failing)
    {
        var defaultModel = target.DefaultModel;
        if (!string.IsNullOrWhiteSpace(defaultModel)
            && target.Models.Contains(defaultModel, StringComparer.Ordinal)
            && !SameIdentity(target.Id, defaultModel, failingProviderId, failing))
        {
            return (target, defaultModel);
        }

        var first = catalog.Providers.FirstOrDefault(provider => catalog.SelectableOutsideRoot(provider.Id));
        if (first is null)
        {
            return null;
        }

        var model = first.Models.Count > 0 ? first.Models[0] : first.DefaultModel;
        return !string.IsNullOrWhiteSpace(model) && !SameIdentity(first.Id, model, failingProviderId, failing)
            ? (first, model)
            : null;
    }

    /// <summary>Whether this candidate is the model identity (provider + model) that just failed.</summary>
    private static bool SameIdentity(string providerId, string model, string? failingProviderId, string failing) =>
        string.Equals(model, failing, StringComparison.Ordinal)
        && (failingProviderId is null || string.Equals(providerId, failingProviderId, StringComparison.Ordinal));

    /// <summary>
    /// Raises <paramref name="current"/> to the kind's floor: the lowest accepted step at or above it, or the highest
    /// accepted step when the model accepts none that high. A step already at or above the floor is kept as it is.
    /// </summary>
    private static ThinkingEffort RaiseToFloor(ThinkingEffort current, ThinkingEffort floor, IReadOnlyList<ThinkingEffort> accepted)
    {
        if (current >= floor)
        {
            return current;
        }

        ThinkingEffort? above = null;
        var highest = accepted.Count > 0 ? accepted[0] : current;
        foreach (var step in accepted)
        {
            if (step > highest)
            {
                highest = step;
            }

            if (step >= floor && (above is null || step < above.Value))
            {
                above = step;
            }
        }

        return above ?? highest;
    }

    private static ThinkingEffort FloorFor(bool reviewer) =>
        reviewer ? ThinkingEffort.High : ThinkingEffort.Medium;

    private static AgentDefault? Parse(JsonNode? node)
    {
        if (node is not JsonObject entry)
        {
            return null;
        }

        var model = Text(entry, "model");
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var providerId = Text(entry, "providerId");
        var thinking = ThinkingEfforts.TryParse(Text(entry, "thinking"), out var parsed) ? parsed : ThinkingEffort.Off;
        return new AgentDefault(
            string.IsNullOrWhiteSpace(providerId) ? null : providerId.Trim(),
            model.Trim(),
            thinking);
    }

    private static string? Text(JsonObject entry, string name) =>
        entry[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
