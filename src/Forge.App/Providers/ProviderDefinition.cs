using Forge.Abstractions;
using Forge.Core.Providers;

namespace Forge.App.Providers;

/// <summary>How a connected provider gets its credential.</summary>
internal enum ProviderCredentialKind
{
    /// <summary>Nothing configured yet; the provider is listed but cannot run a turn.</summary>
    None,

    /// <summary>A key the user pasted (secret store) or an environment variable that holds one.</summary>
    ApiKey,

    /// <summary>GitHub device-code login, exchanged for a short-lived Copilot session token.</summary>
    GitHubCopilot,

    /// <summary>Kimi For Coding device-code login; the access token is a bearer token on the coding API.</summary>
    KimiCode,

    /// <summary>xAI device-code login; the access token is the bearer token the grok API takes.</summary>
    XAiSubscription,

    /// <summary>A Meta subscription rather than a key; its models are reachable through the Responses protocol only.</summary>
    MetaSubscription,

    /// <summary>A ChatGPT plan: the model list and the account header both come from the subscription.</summary>
    ChatGptSubscription,
}

/// <summary>
/// One connected provider, resolved from <c>settings.json</c> plus its preset. Immutable: editing a provider produces a
/// new definition, so a running session keeps the provider it started with until the next turn.
/// </summary>
internal sealed record ProviderDefinition
{
    public required string Id { get; init; }

    public required string PresetId { get; init; }

    public required string DisplayName { get; init; }

    public required ProviderProtocol Protocol { get; init; }

    public required string BaseUrl { get; init; }

    public required ProviderCredentialKind CredentialKind { get; init; }

    /// <summary>Name of the environment variable that may hold the key; read on every use, so exporting it works live.</summary>
    public string? EnvironmentVariable { get; init; }

    /// <summary>Reference into the secret store; <c>null</c> when the key only ever comes from the environment.</summary>
    public string? SecretReference { get; init; }

    /// <summary>The models this provider serves, in menu order; the first is the default when no other is chosen.</summary>
    public required IReadOnlyList<string> Models { get; init; }

    public required string DefaultModel { get; init; }

    public ThinkingEffort Thinking { get; init; }

    public int? MaxOutputTokens { get; init; }

    /// <summary>The user's per-model metadata override, the strongest source in the metadata chain.</summary>
    public required IReadOnlyDictionary<string, ModelMetadata> Overrides { get; init; }

    /// <summary>
    /// OpenAI-compatible and Responses: send <c>prompt_cache_key</c> (the lineage root) and <c>prompt_cache_retention</c>.
    /// Null — the default — means "send them": every vendor measured on 2026-11-27 accepts both fields, and an endpoint that
    /// refuses one is handled by the adapter's one-shot downgrade. An explicit <c>false</c> in the provider entry turns them off
    /// for a gateway the user knows to be strict. Anthropic ignores this: it takes <c>cache_control</c> breakpoints instead.
    /// </summary>
    public bool? SendPromptCacheKey { get; init; }

    /// <summary>
    /// The prompt-cache lifetime to ask for — <c>"auto"</c> (default), <c>"5m"</c> or <c>"1h"</c>; null reads as <c>auto</c>.
    /// </summary>
    public string? PromptCacheTtl { get; init; }

    /// <summary>Provider-level <c>compaction.type = "native"</c>: every model compacts natively unless a per-model override says summary.</summary>
    public bool NativeCompaction { get; init; }

    /// <summary>
    /// Whether this provider has a cache lifetime to choose at all: Anthropic takes breakpoints with a lifetime and OpenAI takes a
    /// retention, while every other vendor caches on its own terms with nothing to set. The settings row shows the control only here.
    /// </summary>
    public bool SupportsPromptCacheTtl =>
        Protocol == ProviderProtocol.Anthropic || Preset.CacheWiring is ProviderCacheWiring.OpenAi;

    /// <summary>
    /// The Google Cloud project a Vertex AI entry bills to; <c>null</c> on every other provider. Together with
    /// <see cref="Location"/> it decides the host and the path prefix, which is the only thing that separates Vertex from the
    /// Gemini API — the wire format is the same.
    /// </summary>
    public string? Project { get; init; }

    /// <summary>The region a Vertex AI entry's endpoints live in, e.g. <c>us-central1</c> or <c>global</c>; <c>null</c> otherwise.</summary>
    public string? Location { get; init; }

    /// <summary>
    /// Whether this provider is a Vertex AI entry: the Vertex preset, or any entry that carries the two fields. Both halves
    /// earn their place — the preset keeps a value-less Vertex entry failing as Vertex (instead of silently addressing the
    /// Gemini API's host), and the fields let a hand-written custom entry that names a project be treated the same way.
    /// </summary>
    public bool IsVertex =>
        Project is { Length: > 0 }
        || Location is { Length: > 0 }
        || string.Equals(PresetId, ProviderPresets.VertexId, StringComparison.Ordinal);

    /// <summary>
    /// The project and location as the wire config takes them; <c>null</c> for a Gemini API provider, and an empty pair for a
    /// Vertex entry that has not been filled in — which the adapter reports as the missing setting it is.
    /// </summary>
    public GoogleWire? Google => IsVertex ? new GoogleWire(Project ?? string.Empty, Location ?? string.Empty) : null;

    /// <summary>Extra request headers for a gateway with its own scheme (never a credential).</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The ACP process configuration (command, arguments, environment, data directory, registry id and version) when this
    /// provider is a loop-owning ACP provider; null for every HTTP provider.
    /// </summary>
    public AcpProviderConfig? Acp { get; init; }

    /// <summary>Whether this provider is a loop-owning ACP provider.</summary>
    public bool IsAcp => Protocol == ProviderProtocol.Acp || Acp is not null;

    /// <summary>
    /// True when the provider has no probed model list yet (an ACP provider that was saved but never tested/probed): the
    /// settings row shows 「已安装，未探测」 and no default-model resolution may pick it.
    /// </summary>
    public bool IsUnprobed => IsAcp && Models.Count == 0;

    public ProviderPreset Preset => ProviderPresets.FindOrDefault(PresetId);

    public ModelSettings DefaultModelSettings => new(DefaultModel, Thinking, MaxOutputTokens, Id);

    /// <summary>
    /// The definition as stored. The secret reference is kept; the secret itself was never part of the definition.
    /// </summary>
    public ProviderEntryDocument ToDocument() => new()
    {
        Id = Id,
        Preset = PresetId,
        Name = DisplayName,
        Protocol = Protocol switch
        {
            ProviderProtocol.Anthropic => ProviderFactory.AnthropicKind,
            ProviderProtocol.OpenAiResponses => ProviderFactory.OpenAiResponsesKind,
            ProviderProtocol.GoogleGemini => ProviderFactory.GoogleGeminiKind,
            ProviderProtocol.Acp => ProviderKinds.Acp,
            _ => ProviderFactory.OpenAiCompatibleKind,
        },
        BaseUrl = BaseUrl,
        Project = string.IsNullOrWhiteSpace(Project) ? null : Project,
        Location = string.IsNullOrWhiteSpace(Location) ? null : Location,
        Auth = new ProviderAuthDocument
        {
            Kind = CredentialKind switch
            {
                ProviderCredentialKind.ApiKey => "api-key",
                ProviderCredentialKind.GitHubCopilot => "github-copilot",
                ProviderCredentialKind.KimiCode => "kimi-code",
                ProviderCredentialKind.XAiSubscription => "xai-subscription",
                ProviderCredentialKind.MetaSubscription => "meta-subscription",
                ProviderCredentialKind.ChatGptSubscription => "chatgpt-subscription",
                _ => "none",
            },
            EnvironmentVariable = EnvironmentVariable,
            SecretReference = SecretReference,
        },
        Command = Acp?.Command,
        Arguments = Acp is { Arguments.Count: > 0 } ? [.. Acp.Arguments] : null,
        Environment = Acp is { Environment.Count: > 0 }
            ? Acp.Environment.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal)
            : null,
        DataDir = string.IsNullOrWhiteSpace(Acp?.DataDirectory) ? null : Acp!.DataDirectory,
        Agent = Acp?.AgentId,
        AgentVersion = Acp?.AgentVersion,
        Models = [.. Models],
        DefaultModel = DefaultModel,
        Thinking = ThinkingEfforts.Name(Thinking),
        MaxOutputTokens = MaxOutputTokens,
        ModelMeta = Overrides.Count == 0 ? null : ToMetadataDocument(Overrides),
        SendPromptCacheKey = SendPromptCacheKey is false ? false : null,
        PromptCacheTtl = PromptCacheTtl,
        Compaction = NativeCompaction ? new ProviderCompactionDocument { Type = "native" } : null,
        Headers = Headers.Count == 0 ? null : new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase),
    };

    /// <summary>
    /// The credential a fresh entry starts with when the caller does not name one: the first sign-in the preset offers, which
    /// is what makes a subscription the default path for a vendor that also takes a key (Anthropic, Kimi For Coding, Meta,
    /// xAI and OpenAI all work that way; GitHub Copilot's sign-in comes before its key for the same reason).
    /// </summary>
    private static ProviderCredentialKind PresetCredentialKind(ProviderAuthOptions auth) => auth switch
    {
        var value when value.HasFlag(ProviderAuthOptions.GitHubCopilot) => ProviderCredentialKind.GitHubCopilot,
        var value when value.HasFlag(ProviderAuthOptions.KimiCode) => ProviderCredentialKind.KimiCode,
        var value when value.HasFlag(ProviderAuthOptions.XAiSubscription) => ProviderCredentialKind.XAiSubscription,
        var value when value.HasFlag(ProviderAuthOptions.MetaSubscription) => ProviderCredentialKind.MetaSubscription,
        var value when value.HasFlag(ProviderAuthOptions.ChatGptSubscription) => ProviderCredentialKind.ChatGptSubscription,
        _ => ProviderCredentialKind.ApiKey,
    };

    /// <summary>
    /// True for the kinds that come from a sign-in rather than a key, which is what decides whether the preset's subscription
    /// endpoint applies. A preset that has none (Kimi For Coding, GitHub Copilot, xAI, Meta) is reached at the
    /// same address either way, so only OpenAI's plan actually moves.
    /// </summary>
    private static bool IsSubscription(ProviderCredentialKind kind) => kind is
        ProviderCredentialKind.GitHubCopilot or
        ProviderCredentialKind.KimiCode or
        ProviderCredentialKind.XAiSubscription or
        ProviderCredentialKind.MetaSubscription or
        ProviderCredentialKind.ChatGptSubscription;

    /// <summary>
    /// A fresh entry for one preset. <paramref name="credentialKind"/> is the way in the caller means — the editor names a
    /// key, the login dialog names the sign-in it just completed — and it decides the endpoint as well as the credential: a
    /// subscription kind on a preset with a subscription endpoint takes that endpoint, its protocol and its seed models.
    /// Left <c>null</c> it follows the preset's own priority chain, so a caller that does not care keeps the old behaviour.
    /// </summary>
    public static ProviderDefinition FromPreset(
        ProviderPreset preset,
        string id,
        string? displayName = null,
        ProviderCredentialKind? credentialKind = null)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var kind = credentialKind ?? PresetCredentialKind(preset.Auth);
        var subscription = IsSubscription(kind) ? preset.Subscription : null;
        var seedModels = subscription is null ? preset.SeedModels : subscription.SeedModels;
        var models = seedModels.Count > 0 ? seedModels : [];
        return new ProviderDefinition
        {
            Id = id,
            PresetId = preset.Id,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? preset.DisplayName : displayName.Trim(),
            Protocol = subscription?.Protocol ?? preset.Protocol,
            BaseUrl = subscription?.BaseUrl ?? preset.BaseUrl,
            CredentialKind = kind,
            EnvironmentVariable = preset.EnvironmentVariable,
            SecretReference = null,
            Models = models,
            DefaultModel = PreferredDefaultModel(preset.Id, models),
            Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// The model a fresh definition starts on. Anthropic's listing is newest-first across every family, so "the first id"
    /// would move a fresh Anthropic sign-in onto whichever family shipped last; its default is the newest Opus instead.
    /// Every other preset keeps the first id, because that is what its seeds and its listing order mean.
    /// </summary>
    /// <param name="presetId">The preset the definition was built from.</param>
    /// <param name="models">The models the definition starts with, in the order they should be offered.</param>
    public static string PreferredDefaultModel(string presetId, IReadOnlyList<string> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        if (models.Count == 0)
        {
            return string.Empty;
        }

        if (!string.Equals(presetId, ProviderPresets.AnthropicId, StringComparison.Ordinal))
        {
            return models[0];
        }

        foreach (var model in models)
        {
            if (model.Contains("opus", StringComparison.OrdinalIgnoreCase))
            {
                return model;
            }
        }

        return models[0];
    }

    /// <summary>
    /// True when a stored entry is the removed Claude direct-disguise credential (<c>auth.kind == "claude-subscription"</c>).
    /// Such an entry never connects: the load path keeps it out of the connected list, the settings page says it was removed
    /// and points at the ACP Claude Code entry, and the next save drops it.
    /// </summary>
    public static bool IsRemovedClaudeEntry(ProviderEntryDocument entry) =>
        string.Equals((entry.Auth?.Kind ?? string.Empty).Trim(), "claude-subscription", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads one stored entry. A missing field falls back to the preset, an id is never empty, and a model list that
    /// disagrees with the chosen default puts the default first so the menu and the session agree.
    /// </summary>
    public static ProviderDefinition FromDocument(ProviderEntryDocument entry, string fallbackId)
    {
        var preset = ProviderPresets.FindOrDefault(entry.Preset);
        var id = string.IsNullOrWhiteSpace(entry.Id) ? fallbackId : entry.Id!.Trim();
        var protocol = (entry.Protocol ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            ProviderFactory.AnthropicKind => ProviderProtocol.Anthropic,
            ProviderFactory.OpenAiResponsesKind => ProviderProtocol.OpenAiResponses,
            ProviderFactory.GoogleGeminiKind => ProviderProtocol.GoogleGemini,
            ProviderKinds.Acp => ProviderProtocol.Acp,
            ProviderFactory.OpenAiCompatibleKind or "openai" or "" => preset.Protocol,
            _ => preset.Protocol,
        };

        var baseUrl = (entry.BaseUrl ?? string.Empty).Trim();
        if (baseUrl.Length == 0)
        {
            baseUrl = preset.BaseUrl;
        }

        var credentialKind = (entry.Auth?.Kind ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "api-key" or "apikey" or "env" or "secret" => ProviderCredentialKind.ApiKey,
            "github-copilot" => ProviderCredentialKind.GitHubCopilot,
            "kimi-code" => ProviderCredentialKind.KimiCode,
            "xai-subscription" => ProviderCredentialKind.XAiSubscription,
            "meta-subscription" => ProviderCredentialKind.MetaSubscription,
            "chatgpt-subscription" => ProviderCredentialKind.ChatGptSubscription,
            "none" => protocol == ProviderProtocol.Acp ? ProviderCredentialKind.None : PresetCredentialKind(preset.Auth),
            _ => PresetCredentialKind(preset.Auth),
        };

        var models = new List<string>();
        foreach (var name in entry.Models ?? [])
        {
            var trimmed = (name ?? string.Empty).Trim();
            if (trimmed.Length > 0 && !models.Contains(trimmed, StringComparer.Ordinal))
            {
                models.Add(trimmed);
            }
        }

        // An ACP provider keeps its empty model list: it is 「已安装，未探测」 until a probe reads the session's configOptions,
        // and it must not inherit a preset's seeds.
        if (models.Count == 0 && protocol != ProviderProtocol.Acp)
        {
            models.AddRange(preset.SeedModels);
        }

        var defaultModel = (entry.DefaultModel ?? string.Empty).Trim();
        if (defaultModel.Length == 0)
        {
            defaultModel = models.Count > 0 ? models[0] : string.Empty;
        }
        else if (!models.Contains(defaultModel, StringComparer.Ordinal))
        {
            models.Insert(0, defaultModel);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in entry.Headers ?? [])
        {
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(value))
            {
                headers[name.Trim()] = value.Trim();
            }
        }

        return new ProviderDefinition
        {
            Id = id,
            PresetId = entry.Preset ?? preset.Id,
            DisplayName = string.IsNullOrWhiteSpace(entry.Name) ? preset.DisplayName : entry.Name!.Trim(),
            Protocol = protocol,
            BaseUrl = baseUrl,
            Project = string.IsNullOrWhiteSpace(entry.Project) ? null : entry.Project!.Trim(),
            Location = string.IsNullOrWhiteSpace(entry.Location) ? null : entry.Location!.Trim(),
            CredentialKind = credentialKind,
            EnvironmentVariable = string.IsNullOrWhiteSpace(entry.Auth?.EnvironmentVariable)
                ? null
                : entry.Auth!.EnvironmentVariable!.Trim(),
            SecretReference = string.IsNullOrWhiteSpace(entry.Auth?.SecretReference)
                ? null
                : entry.Auth!.SecretReference!.Trim(),
            Models = models,
            DefaultModel = defaultModel,
            Thinking = ThinkingEfforts.TryParse(entry.Thinking, out var thinking) ? thinking : ThinkingEffort.Off,
            MaxOutputTokens = entry.MaxOutputTokens is > 0 ? entry.MaxOutputTokens : null,
            Overrides = FromMetadataDocument(entry.ModelMeta),
            Headers = headers,
            SendPromptCacheKey = entry.SendPromptCacheKey,
            PromptCacheTtl = ProviderDefinition.ParsePromptCacheTtl(entry.PromptCacheTtl),
            NativeCompaction = string.Equals(entry.Compaction?.Type?.Trim(), "native", StringComparison.OrdinalIgnoreCase),
            Acp = protocol == ProviderProtocol.Acp || !string.IsNullOrWhiteSpace(entry.Command)
                ? new AcpProviderConfig(
                    (entry.Command ?? string.Empty).Trim(),
                    [.. (entry.Arguments ?? []).Where(static argument => !string.IsNullOrWhiteSpace(argument))],
                    (entry.Environment ?? []).ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal),
                    string.IsNullOrWhiteSpace(entry.DataDir) ? null : entry.DataDir.Trim(),
                    string.IsNullOrWhiteSpace(entry.Agent) ? null : entry.Agent.Trim(),
                    string.IsNullOrWhiteSpace(entry.AgentVersion) ? null : entry.AgentVersion.Trim())
                : null,
        };
    }

    /// <summary>
    /// <c>promptCacheTtl</c>: <c>"auto"</c> (default — short lifetime until the session pauses, then the hour), <c>"5m"</c>,
    /// <c>"1h"</c>. Anything else reads as <c>auto</c>, which is the product default rather than a silent off switch.
    /// </summary>
    public static string? ParsePromptCacheTtl(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "5m" => "5m",
            "1h" => "1h",
            "auto" => "auto",
            _ => null,
        };

    /// <summary>
    /// The metadata overrides as resolved values: a window needs a positive number, and a price entry only counts when at
    /// least an input or an output price is present — a missing cache price is a genuine 0 for that path.
    /// </summary>
    internal static Dictionary<string, ModelMetadata> FromMetadataDocument(Dictionary<string, ModelMetadataSection>? overrides)
    {
        var metadata = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal);
        foreach (var (modelId, section) in overrides ?? [])
        {
            var id = (modelId ?? string.Empty).Trim();
            if (id.Length == 0 || section is null)
            {
                continue;
            }

            var window = section.ContextWindow is > 0 ? section.ContextWindow : null;
            var maxOutput = section.MaxOutputTokens is > 0 ? section.MaxOutputTokens : null;
            var pricing = section.Input is not null || section.Output is not null
                ? new ModelPricing(section.Input ?? 0, section.Output ?? 0, section.CacheRead ?? 0, section.CacheWrite ?? 0)
                : null;
            var entry = new ModelMetadata(window, pricing, maxOutput)
            {
                Capabilities = section.SystemUpdates is { } systemUpdates
                    ? new ModelCapabilities(null, null) { SystemUpdates = systemUpdates }
                    : null,
                NativeCompaction = ParseCompaction(section.Compaction),
            };
            if (entry.IsKnown)
            {
                metadata[id] = entry;
            }
        }

        return metadata;
    }

    internal static Dictionary<string, ModelMetadataSection> ToMetadataDocument(IReadOnlyDictionary<string, ModelMetadata> overrides)
    {
        var document = new Dictionary<string, ModelMetadataSection>(StringComparer.Ordinal);
        foreach (var (modelId, metadata) in overrides)
        {
            if (!metadata.IsKnown)
            {
                continue;
            }

            document[modelId] = new ModelMetadataSection
            {
                Compaction = metadata.NativeCompaction is { } native
                    ? new ProviderCompactionDocument { Type = native ? "native" : "summary" }
                    : null,
                ContextWindow = metadata.ContextWindow,
                MaxOutputTokens = metadata.MaxOutputTokens is > 0 ? metadata.MaxOutputTokens : null,
                SystemUpdates = metadata.Capabilities?.SystemUpdates,
                Input = metadata.Pricing?.Input,
                Output = metadata.Pricing?.Output,
                CacheRead = metadata.Pricing?.CacheRead,
                CacheWrite = metadata.Pricing?.CacheWrite,
            };
        }

        return document;
    }

    private static bool? ParseCompaction(ProviderCompactionDocument? compaction) =>
        compaction?.Type?.Trim().ToLowerInvariant() switch
        {
            "native" => true,
            "summary" => false,
            _ => null,
        };
}
