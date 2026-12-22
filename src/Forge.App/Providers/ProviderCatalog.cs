using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.Core.Providers;
using Forge.Core.Providers.Internal;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Providers;

/// <summary>The four things a provider row can say about itself.</summary>
internal enum ProviderStatusKind
{
    /// <summary>Has a usable credential right now.</summary>
    Ready,

    /// <summary>Will authenticate with an API key, but no key is present.</summary>
    NeedsKey,

    /// <summary>Uses a sign-in (GitHub Copilot, Kimi For Coding, xAI, Meta or ChatGPT) that has not happened yet.</summary>
    NeedsSignIn,

    /// <summary>Configured, but something is wrong (no URL, an unreadable credential file).</summary>
    Error,

    /// <summary>An ACP provider that is installed but has not been probed yet: no model list exists until 「测试/刷新模型」 runs.</summary>
    Unprobed,
}

internal sealed record ProviderStatus(ProviderStatusKind Kind, LocText Detail)
{
    public static ProviderStatus Ready(LocText detail) => new(ProviderStatusKind.Ready, detail);

    public static ProviderStatus NeedsKey(LocText detail) => new(ProviderStatusKind.NeedsKey, detail);

    public static ProviderStatus NeedsSignIn(LocText detail) => new(ProviderStatusKind.NeedsSignIn, detail);

    public static ProviderStatus Error(LocText detail) => new(ProviderStatusKind.Error, detail);

    public static ProviderStatus Unprobed(LocText detail) => new(ProviderStatusKind.Unprobed, detail);
}

/// <summary>
/// Metadata the provider reported for its own models after a <c>/models</c> refresh, kept in memory: it is a cache of a
/// network answer, not configuration, so it never reaches <c>settings.json</c>. Keys are provider id + model id because two
/// providers can serve the same model name with different windows.
/// </summary>
internal sealed class ProviderModelCache
{
    private readonly Lock gate = new();
    private readonly Lock saveGate = new();
    private readonly Dictionary<string, Dictionary<string, ModelMetadata>> byProvider = new(StringComparer.Ordinal);
    private Dictionary<string, AcpSurfaceSnapshot> acpSurface = new(StringComparer.Ordinal);
    private readonly string? path;
    private readonly Task loaded;

    /// <summary>
    /// A cache over one provider's <c>/models</c> answers. With a <paramref name="path"/> the answers survive a restart:
    /// the file is read on the pool at construction and rewritten after each refresh, so prices a provider reports are
    /// still there tomorrow instead of falling back to the table until somebody presses refresh. Without a path (the transient editor provider) it stays in memory.
    /// </summary>
    public ProviderModelCache(string? path = null)
    {
        this.path = string.IsNullOrWhiteSpace(path) ? null : path;
        loaded = this.path is null ? Task.CompletedTask : Task.Run(LoadFromDisk);
    }

    /// <summary>
    /// Completes when the file has been read (immediately for a memory-only cache). Readers that must not answer from a
    /// half-filled cache wait on it; <see cref="ProviderServices"/> uses it to drop its memo once the file has landed.
    /// </summary>
    public Task Loaded => loaded;

    public ModelMetadata? Get(string providerId, string? modelId)
    {
        if (string.IsNullOrEmpty(modelId))
        {
            return null;
        }

        lock (gate)
        {
            return byProvider.TryGetValue(providerId, out var models) && models.TryGetValue(modelId, out var metadata)
                ? metadata
                : null;
        }
    }

    public IReadOnlyList<string>? ModelsOf(string providerId)
    {
        lock (gate)
        {
            return byProvider.TryGetValue(providerId, out var models) ? [.. models.Keys] : null;
        }
    }

    public void Set(string providerId, ProviderModelList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        lock (gate)
        {
            var models = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal);
            // Server order first: the menu must read the way the provider listed it, metadata or not.
            foreach (var id in list.Ids)
            {
                models[id] = ModelMetadata.Unknown;
            }

            foreach (var (modelId, metadata) in list.Metadata)
            {
                models[modelId] = metadata;
            }

            byProvider[providerId] = models;
        }
    }

    private void LoadFromDisk()
    {
        if (path is null)
        {
            return;
        }

        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            if (!ProviderModelsFile.TryRead(File.ReadAllBytes(path), out var lists, out var acp, out var error))
            {
                AppLogs.Providers.ZLogWarning($"{error}");
                return;
            }

            lock (gate)
            {
                // A refresh that already answered wins over the file: it is the newer answer.
                foreach (var (providerId, list) in lists)
                {
                    if (byProvider.ContainsKey(providerId))
                    {
                        continue;
                    }

                    var models = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal);
                    foreach (var id in list.Ids)
                    {
                        models[id] = list.Metadata.GetValueOrDefault(id) ?? ModelMetadata.Unknown;
                    }

                    byProvider[providerId] = models;
                }

                foreach (var (providerId, entry) in acp)
                {
                    if (!acpSurface.ContainsKey(providerId))
                    {
                        acpSurface[providerId] = entry;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.Providers.ZLogWarning($"model cache read failed: {exception.Message}");
        }
    }

    internal Dictionary<string, AcpSurfaceSnapshot> GetAcpSurface()
    {
        lock (gate)
        {
            return new Dictionary<string, AcpSurfaceSnapshot>(acpSurface, StringComparer.Ordinal);
        }
    }

    internal void SetAcpSurface(Dictionary<string, AcpSurfaceSnapshot> snapshot)
    {
        lock (gate)
        {
            acpSurface = new Dictionary<string, AcpSurfaceSnapshot>(snapshot, StringComparer.Ordinal);
        }

        _ = SaveAsync();
    }

    /// <summary>
    /// Writes the cache off the caller's thread. Awaiting it is part of a model-list refresh, so "the refresh finished" means
    /// "the file is on disk": a fire-and-forget write used to outlive the call and race anything that removed the data
    /// directory (a profile reset). A failed write only costs the persistence, never the in-memory answers.
    /// </summary>
    public Task SaveAsync(CancellationToken cancellationToken = default) => Task.Run(SaveNow, cancellationToken);

    /// <summary>
    /// Writes the cache on the calling thread. Used by <see cref="SaveAsync"/> on the pool, and by a caller that must have
    /// the file before continuing.
    /// </summary>
    internal void SaveNow()
    {
        if (path is null)
        {
            return;
        }

        // A save that overtakes the load would publish only what this process has fetched so far and drop every other
        // provider's entries from the file. Waiting for the read (a few milliseconds, on the caller's pool thread) keeps the
        // file a superset instead of a truncation.
        if (!loaded.IsCompleted)
        {
            try
            {
                loaded.GetAwaiter().GetResult();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLogs.Providers.ZLogWarning($"model cache load failed: {exception.Message}");
            }
        }

        try
        {
            Dictionary<string, ProviderModelList> snapshot;
            Dictionary<string, AcpSurfaceSnapshot> acpSnapshot;
            lock (gate)
            {
                snapshot = new Dictionary<string, ProviderModelList>(byProvider.Count, StringComparer.Ordinal);
                foreach (var (providerId, models) in byProvider)
                {
                    var metadata = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal);
                    foreach (var (modelId, entry) in models)
                    {
                        if (entry.IsKnown)
                        {
                            metadata[modelId] = entry;
                        }
                    }

                    snapshot[providerId] = new ProviderModelList([.. models.Keys], metadata);
                }

                acpSnapshot = new Dictionary<string, AcpSurfaceSnapshot>(acpSurface, StringComparer.Ordinal);
            }

            lock (saveGate)
            {
                Forge.IO.AtomicFile.WriteAllBytes(path, ProviderModelsFile.Write(snapshot, acpSnapshot));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.Providers.ZLogWarning($"model cache write failed: {exception.Message}");
        }
    }

    /// <summary>Reads the file on the calling thread (construction reads on the pool).</summary>
    internal void LoadNow() => LoadFromDisk();
}

/// <summary>
/// One provider as the rest of the app uses it: its stored definition, the credential state resolved from the secret store,
/// the environment and (for sign-ins) the local login, and a factory that produces an <see cref="IChatProvider"/>. The
/// status is cheap to read and is re-resolved when the settings page asks, so a row does not go stale after a key is pasted.
/// </summary>
internal sealed class ConnectedProvider
{
    private readonly ProviderSecretStore secrets;
    private readonly ProviderModelCache cache;
    private readonly ProviderCredentials credentials;
    private readonly ModelCatalogStore? modelCatalog;
    private readonly ModelMetadataMemo? memo;
    private readonly AcpModelSurface? acpSurface;

    public ConnectedProvider(
        ProviderDefinition definition,
        ProviderSecretStore secrets,
        ProviderModelCache cache,
        ProviderCredentials credentials,
        ModelCatalogStore? modelCatalog = null,
        ModelMetadataMemo? memo = null,
        AcpModelSurface? acpSurface = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        Definition = definition;
        this.secrets = secrets;
        this.cache = cache;
        this.credentials = credentials;
        this.modelCatalog = modelCatalog;
        this.memo = memo;
        this.acpSurface = acpSurface;
    }

    public ProviderDefinition Definition { get; }

    public string Id => Definition.Id;

    public string DisplayName => Definition.DisplayName;

    public string DefaultModel => Definition.DefaultModel;

    public ProviderProtocol Protocol => Definition.Protocol;

    public ProviderCredentialKind CredentialKind => Definition.CredentialKind;

    /// <summary>The models the menu offers: what the provider was configured with, or what its last refresh returned.
    /// An ACP provider's list is what its last probe read from the session's <c>configOptions</c> (never a static table).</summary>
    public IReadOnlyList<string> Models
    {
        get
        {
            if (Definition.Protocol == ProviderProtocol.Acp)
            {
                var probed = acpSurface?.ModelsOf(Id);
                if (probed is { Count: > 0 })
                {
                    return probed;
                }

                return Definition.Models;
            }

            var discovered = cache.ModelsOf(Id);
            return discovered is { Count: > 0 } ? discovered : Definition.Models;
        }
    }

    /// <summary>
    /// The API key: the environment variable wins over the stored secret, so rotating a key through the environment takes
    /// effect without editing the app, and an exported variable cannot be shadowed by an old pasted key.
    /// </summary>
    public string? ResolveApiKey()
    {
        if (!string.IsNullOrWhiteSpace(Definition.EnvironmentVariable))
        {
            var fromEnvironment = Environment.GetEnvironmentVariable(Definition.EnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
            {
                return fromEnvironment;
            }
        }

        var stored = secrets.Get(Definition.SecretReference);
        return string.IsNullOrWhiteSpace(stored) ? null : stored;
    }

    /// <summary>
    /// An opaque identity of the configured credential material, used to scope provider-native compaction windows to the
    /// account that produced them. Null while no credential material is available.
    /// </summary>
    public string? CredentialFingerprint()
    {
        var material = Definition.CredentialKind switch
        {
            ProviderCredentialKind.ApiKey => ResolveApiKey(),
            ProviderCredentialKind.GitHubCopilot => secrets.Get(ProviderCredentials.CopilotUserTokenReference(Id)),
            ProviderCredentialKind.KimiCode => secrets.Get(ProviderCredentials.KimiTokenReference(Id)),
            ProviderCredentialKind.XAiSubscription => secrets.Get(ProviderCredentials.XAiTokenReference(Id)),
            ProviderCredentialKind.MetaSubscription => secrets.Get(ProviderCredentials.MetaTokenReference(Id)),
            ProviderCredentialKind.ChatGptSubscription => secrets.Get(ProviderCredentials.ChatGptTokenReference(Id)),
            _ => null,
        };
        if (string.IsNullOrEmpty(material))
        {
            return null;
        }

        var bytes = Encoding.UTF8.GetBytes(string.Concat(Definition.CredentialKind, "\0", material));
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    /// <summary>True when the key comes from the environment, which is what the row's summary says.</summary>
    public bool KeyComesFromEnvironment =>
        !string.IsNullOrWhiteSpace(Definition.EnvironmentVariable) &&
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Definition.EnvironmentVariable));

    public string? EnvironmentVariable => Definition.EnvironmentVariable;

    public bool HasStoredKey => secrets.Has(Definition.SecretReference);

    /// <summary>
    /// The status right now. Only local state is read — no network: a provider whose token needs refreshing still counts as
    /// connected, because the refresh happens on the first turn or when the user asks for it.
    /// </summary>
    public ProviderStatus Status
    {
        get
        {
            // An ACP provider has no FORGE credential and no URL: its state is whether it has been probed (a model list read
            // from the agent's own configOptions) - 「已安装，未探测」 until then.
            if (Definition.Protocol == ProviderProtocol.Acp)
            {
                return Models.Count > 0
                    ? ProviderStatus.Ready(ProviderStrings.ProvidersStatusAcpText(Models.Count))
                    : ProviderStatus.Unprobed(ProviderStrings.ProvidersStatusAcpUnprobedText());
            }

            if (string.IsNullOrWhiteSpace(Definition.BaseUrl))
            {
                return ProviderStatus.Error(ProviderStrings.ProvidersStatusNoBaseUrlText());
            }

            return Definition.CredentialKind switch
            {
                ProviderCredentialKind.ApiKey => ResolveApiKey() is { Length: > 0 }
                    ? ProviderStatus.Ready(KeyComesFromEnvironment
                        ? ProviderStrings.ReadyEnvironmentText(Definition.EnvironmentVariable!)
                        : ProviderStrings.StoredKeyReadyText())
                    : ProviderStatus.NeedsKey(string.IsNullOrWhiteSpace(Definition.EnvironmentVariable)
                        ? ProviderStrings.ProvidersStatusNeedsKeyText()
                        : ProviderStrings.ProvidersStatusNeedsKeyVariableText(Definition.EnvironmentVariable!)),
                ProviderCredentialKind.GitHubCopilot => credentials.HasCopilotLogin(Id)
                    ? ProviderStatus.Ready(ProviderStrings.ProvidersStatusCopilotText())
                    : ProviderStatus.NeedsSignIn(ProviderStrings.ProvidersStatusCopilotSignInText()),
                ProviderCredentialKind.KimiCode => credentials.HasKimiLogin(Id)
                    ? ProviderStatus.Ready(ProviderStrings.ProvidersStatusKimiText())
                    : ProviderStatus.NeedsSignIn(ProviderStrings.ProvidersStatusKimiSignInText()),
                ProviderCredentialKind.XAiSubscription => credentials.HasXAiLogin(Id)
                    ? ProviderStatus.Ready(ProviderStrings.ProvidersStatusXaiText())
                    : ProviderStatus.NeedsSignIn(ProviderStrings.ProvidersStatusXaiSignInText()),
                ProviderCredentialKind.MetaSubscription => credentials.HasMetaLogin(Id)
                    ? ProviderStatus.Ready(ProviderStrings.ProvidersStatusMetaText())
                    : ProviderStatus.NeedsSignIn(ProviderStrings.ProvidersStatusMetaSignInText()),
                ProviderCredentialKind.ChatGptSubscription => credentials.HasChatGptLogin(Id)
                    ? ProviderStatus.Ready(ProviderStrings.ProvidersStatusChatGptText())
                    : ProviderStatus.NeedsSignIn(ProviderStrings.ProvidersStatusChatGptSignInText()),
                _ => ProviderStatus.Error(ProviderStrings.ProvidersStatusNoCredentialText()),
            };
        }
    }

    /// <summary>
    /// The metadata chain for one model: built-in table → the fetched catalog snapshot → what this provider reported →
    /// the user's override. A model the provider does not serve still resolves through the first two layers, because a
    /// session can be resumed with a model that was removed from the list and its window is still worth showing.
    /// </summary>
    public ModelMetadata MetadataFor(string? modelId)
    {
        if (string.IsNullOrEmpty(modelId))
        {
            return ModelMetadata.Unknown;
        }

        if (memo is not null && memo.TryGet(Id, modelId, out var cached))
        {
            return cached;
        }

        var resolved = ModelMetadataResolver.Resolve(
            modelId,
            modelCatalog?.Lookup(Definition.PresetId, Definition.Id, Definition.DisplayName, modelId),
            cache.Get(Id, modelId),
            Definition.Overrides.TryGetValue(modelId, out var overridden) ? overridden : null);
        if (resolved.NativeCompaction is null && Definition.NativeCompaction)
        {
            resolved = resolved with { NativeCompaction = true };
        }

        memo?.Set(Id, modelId, resolved);
        return resolved;
    }

    /// <summary>
    /// The output cap the user pinned for one model on this provider: the per-model <c>modelMeta</c> override, else the
    /// provider-level figure. The only cap a request may carry: the catalogue's limit is the model's <em>capability</em> -
    /// a display and compaction figure an aggregator re-derives rather than reports - so <see cref="MetadataFor"/> serves
    /// that and this serves the wire. Null when nothing is pinned, which sends no cap at all.
    /// </summary>
    public int? UserMaxOutput(string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId)
        && Definition.Overrides.TryGetValue(modelId, out var overridden)
        && overridden.MaxOutputTokens is { } pinned
            ? pinned
            : Definition.MaxOutputTokens;

    /// <summary>
    /// The output cap a request for this model carries. The user's pin wins; with none, the catalogue's output limit is used
    /// for the protocols that would otherwise send nothing at all (compatible, Responses and Google), clamped by
    /// <see cref="OutputCeiling.Compatible"/> - an accurate reserve is worth far more than the silence it replaces. The
    /// Anthropic protocol stays null here: its adapter always sends <c>max_tokens</c> of its own and derives it from the pin
    /// alone, so a catalogue figure must not be slipped in underneath it.
    /// </summary>
    public int? WireMaxOutput(string? modelId) =>
        UserMaxOutput(modelId)
        ?? (Definition.Protocol == ProviderProtocol.Anthropic
            ? null
            : OutputCeiling.Compatible(null, MetadataFor(modelId).MaxOutputTokens));

    /// <summary>
    /// The reasoning steps this model accepts: the compiled table first, because it was checked against the providers, then
    /// the fetched catalog for a model the table does not know, then Off alone. A model nobody described never gets a step
    /// it may reject.
    /// </summary>
    public IReadOnlyList<ThinkingEffort> ThinkingStepsFor(string? modelId)
    {
        // An ACP provider's steps are what the agent's own configOptions offer for this model: the
        // static table and the fetched catalogue describe HTTP models and never answer here. Off alone when the agent
        // reports no thinking option; a value outside the enum is kept out of the list (and remembered for the reason shown).
        if (Definition.Protocol == ProviderProtocol.Acp)
        {
            return acpSurface?.ThinkingStepsFor(Id, modelId) ?? [ThinkingEffort.Off];
        }

        var known = ThinkingLevels.For(modelId);
        return known.Count > 1
            ? known
            : modelCatalog?.ReasoningStepsFor(Definition.PresetId, Definition.Id, Definition.DisplayName, modelId) ?? known;
    }

    /// <summary>The config values an ACP agent offered for this model that the seven-step enum cannot express, so the UI can
    /// say why they are not selectable; empty for every other provider or a model with none.</summary>
    public IReadOnlyList<string> UnmappedThinkingValues(string? modelId) =>
        Definition.Protocol == ProviderProtocol.Acp ? acpSurface?.UnmappedFor(Id, modelId) ?? [] : [];

    /// <summary>
    /// Builds the provider for one turn. A key provider is built immediately; a sign-in provider is built behind a
    /// <see cref="CredentialedChatProvider"/>, which resolves (and refreshes) its credential on the first stream read so a
    /// turn never blocks the UI thread on the token endpoint.
    /// </summary>
    public IChatProvider CreateProvider(HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (Definition.Protocol == ProviderProtocol.Acp)
        {
            // A loop-owning provider is built by the session that owns its channel (SessionRuntime's Providers closure), never
            // from the catalogue: the channel holds the child process and the agent session, which are per-session state.
            return Missing(ProviderStrings.ProvidersStatusAcpNoChannelText());
        }

        switch (Definition.CredentialKind)
        {
            case ProviderCredentialKind.ApiKey:
                var key = ResolveApiKey();
                return key is { Length: > 0 }
                    ? Build(key)
                    : Missing(ProviderStrings.ProvidersStatusNeedsKeyText());

            case ProviderCredentialKind.GitHubCopilot:
            case ProviderCredentialKind.KimiCode:
            case ProviderCredentialKind.XAiSubscription:
            case ProviderCredentialKind.MetaSubscription:
            case ProviderCredentialKind.ChatGptSubscription:
                return new CredentialedChatProvider(
                    Id,
                    Definition.CredentialKind,
                    Definition.BaseUrl,
                    credentials,
                    (key, baseUrl, style, extraHeaders) => ChatProviderPipeline.Build(
                        ProviderFactory.Create(BuildConfig(key, baseUrl, style, extraHeaders), http, Options),
                        new RetryMiddleware(ProviderRateLimiter.Shared)),
                    supportsNativeCompaction: Definition.Protocol == ProviderProtocol.OpenAiResponses);

            default:
                return Missing(ProviderStrings.ProvidersStatusNoCredentialText());
        }

        IChatProvider Build(string apiKey) => ChatProviderPipeline.Build(
            ProviderFactory.Create(
                BuildConfig(apiKey, Definition.BaseUrl, ProviderAuthStyle.Default),
                http,
                Options),
            new RetryMiddleware(ProviderRateLimiter.Shared));

        IChatProvider Missing(LocText reason) => new MissingCredentialProvider(Id, reason);
    }

    /// <summary>
    /// The per-provider wire switches outside the credential and the URL, chiefly the cache knobs. The two body fields are sent
    /// for the protocols that define them (compatible and Responses) unless the provider entry turns them off with
    /// <c>sendPromptCacheKey: false</c>; an endpoint that refuses a field answers 400 and the adapter drops it for that endpoint
    /// for the rest of the process. The header-based wirings (xAI, Copilot) stay vendor-specific, because they are not the same
    /// knob under another name.
    /// </summary>
    internal ProviderOptions Options => new()
    {
        // The two body fields belong to the protocols that define them. Anthropic takes breakpoints instead and Google caches
        // on its own terms, so neither is sent a field its server would read as an unknown one.
        SendPromptCacheKey = Definition.SendPromptCacheKey
            ?? Definition.Protocol is ProviderProtocol.OpenAiCompatible or ProviderProtocol.OpenAiResponses,
        SendPromptCacheRetention = Definition.SendPromptCacheKey
            ?? Definition.Protocol is ProviderProtocol.OpenAiCompatible or ProviderProtocol.OpenAiResponses,
        SendConversationCacheHeader = Definition.Preset.CacheWiring is ProviderCacheWiring.XAi,
        SendInteractionId = Definition.Preset.CacheWiring is ProviderCacheWiring.Copilot,
    };

    /// <summary>
    /// The wire config this definition produces once a credential is known. Shared with the credentialed provider so the
    /// headers, protocol and preamble are decided in one place. <paramref name="credentialHeaders"/> carries the headers that
    /// belong to the credential itself (a plan that has to be named on every request), which only its resolver can build.
    /// </summary>
    internal ProviderConfig BuildConfig(
        string apiKey,
        string baseUrl,
        ProviderAuthStyle style,
        IReadOnlyDictionary<string, string>? credentialHeaders = null)
    {
        Dictionary<string, string>? headers = null;
        if (Definition.Headers.Count > 0)
        {
            headers = new Dictionary<string, string>(Definition.Headers, StringComparer.OrdinalIgnoreCase);
        }

        // Headers that come with the credential itself: a ChatGPT plan has to be named on every request, and the caller that
        // resolved the token is the only one that knows the account id.
        if (credentialHeaders is { Count: > 0 })
        {
            headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in credentialHeaders)
            {
                headers[name] = value;
            }
        }

        if (Definition.CredentialKind == ProviderCredentialKind.GitHubCopilot)
        {
            // GitHub binds the minted session token to the integration id it was exchanged under (HMAC), so every API
            // call has to name the same one; the editor version is the client identification its endpoint expects.
            headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            headers["Copilot-Integration-Id"] = ProviderServices.CopilotIntegrationId;
            headers["Editor-Version"] = ProviderServices.CopilotEditorVersion;
            headers["Editor-Plugin-Version"] = ProviderServices.CopilotEditorPluginVersion;
        }

        return new ProviderConfig(
            Id,
            // The protocol decides the wire format the Core factory builds; the fallback is Chat Completions, which is what a
            // vendor that only exposes one kind of endpoint speaks.
            Definition.Protocol switch
            {
                ProviderProtocol.Anthropic => ProviderFactory.AnthropicKind,
                ProviderProtocol.OpenAiResponses => ProviderFactory.OpenAiResponsesKind,
                ProviderProtocol.GoogleGemini => ProviderFactory.GoogleGeminiKind,
                _ => ProviderFactory.OpenAiCompatibleKind,
            },
            baseUrl,
            apiKey,
            headers,
            style,
            Definition.Google);
    }

    public override string ToString() => "ConnectedProvider(" + Id + ", " + Definition.Protocol + ")";
}

/// <summary>A provider whose credential is missing: every turn fails with the sentence the settings row shows.</summary>
internal sealed class MissingCredentialProvider(string id, LocText reason) : IChatProvider
{
    public string Id => id;

    public IAsyncEnumerable<ChatStreamEvent> StreamAsync(ChatRequest request, CancellationToken ct) =>
        throw new ProviderException(reason.Resolve(), retryable: false);
}

/// <summary>
/// The non-provider settings a catalogue is built with: the global context window (an absolute count or a share of each
/// model's own window), the catalog address, and the fetched catalog layer itself. Grouped so
/// <see cref="ProviderCatalog.Create"/> stays readable as providers grow.
/// </summary>
internal sealed record ProviderCatalogOptions(
    ContextWindowDefault DefaultContextWindow = default,
    string? ModelCatalogSourceUrl = null,
    ModelCatalogStore? ModelCatalog = null,
    ModelMetadataMemo? Memo = null,
    List<RemovedProviderNotice>? Removed = null);

/// <summary>
/// A stored provider entry the app no longer connects: today the removed Claude direct-disguise credential
/// (<c>auth.kind = "claude-subscription"</c>). The settings page lists it as removed and points at the ACP Claude Code
/// entry; the next save drops it from the file.
/// </summary>
internal sealed record RemovedProviderNotice(string Id, string Name);

/// <summary>
/// Every connected provider plus the default one. Immutable: editing the list produces a new catalogue, which the
/// composition root swaps in; a running session keeps the instance it captured, so a half-saved edit cannot change the
/// provider under an in-flight turn.
/// </summary>
internal sealed class ProviderCatalog
{
    private readonly ProviderModelCache cache;
    private readonly ModelCatalogStore? modelCatalog;

    private ProviderCatalog(
        IReadOnlyList<ConnectedProvider> providers,
        ConnectedProvider? defaultProvider,
        LocText status,
        ProviderModelCache cache,
        ProviderCatalogOptions? options = null)
    {
        Providers = providers;
        Default = defaultProvider;
        StatusText = status;
        this.cache = cache;
        modelCatalog = options?.ModelCatalog;
        RemovedProviders = options?.Removed is { Count: > 0 } removed ? [.. removed] : [];
        DefaultContextWindow = options?.DefaultContextWindow ?? ContextWindowDefault.Empty;
        ModelCatalogSourceUrl = string.IsNullOrWhiteSpace(options?.ModelCatalogSourceUrl)
            ? ModelCatalogFetcher.DefaultSourceUrl
            : options.ModelCatalogSourceUrl!.Trim();
    }

    /// <summary>
    /// Stored provider entries the app no longer connects (the removed Claude direct disguise). The settings page lists each
    /// as removed and points at the ACP Claude Code entry; the next save drops them from the file.
    /// </summary>
    public IReadOnlyList<RemovedProviderNotice> RemovedProviders { get; }

    /// <summary>The connected providers in stored order.</summary>
    public IReadOnlyList<ConnectedProvider> Providers { get; }

    /// <summary>The provider a new session starts on; <c>null</c> only when the list is empty.</summary>
    public ConnectedProvider? Default { get; }

    /// <summary>
    /// The API key of a configured DeepSeek model provider, or <c>null</c> when none is: the DeepSeek search backend shares it,
    /// because the model and search APIs bill the same account. Matched by host, since the provider's id and name are the
    /// user's to choose.
    /// </summary>
    public string? DeepSeekApiKey() =>
        Providers.FirstOrDefault(provider => IsDeepSeekHost(provider.Definition.BaseUrl))?.ResolveApiKey();

    private static bool IsDeepSeekHost(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals("deepseek.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".deepseek.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>Why there is no provider (or a summary of the default one), resolved in the current UI language.</summary>
    public LocText StatusText { get; }

    public bool IsConfigured => Default is not null;

    public ProviderModelCache Models => cache;

    /// <summary>The fetched catalog layer (null when no catalogue is built).</summary>
    public ModelCatalogStore? ModelCatalog => modelCatalog;

    /// <summary>
    /// The context window every model uses when it has no per-model override, or <see cref="ContextWindowDefault.Empty"/> to
    /// use each model's catalog value. An absolute count sits above the catalog (and what the provider reports) and below a
    /// per-model override, matching the reference product's "default uses the catalog limit, a global value overrides it,
    /// each model can still differ"; a share scales whatever window those layers already found.
    /// </summary>
    public ContextWindowDefault DefaultContextWindow { get; }

    /// <summary>The catalog address the daily refresh fetches; the default when the user never changed it.</summary>
    public string ModelCatalogSourceUrl { get; }

    /// <summary>
    /// No connected provider. The model catalog layer still rides along, so the same chain answers whether or not anything
    /// is configured (the settings page's model table reads it either way).
    /// </summary>
    public static ProviderCatalog Empty(LocText status, ProviderCatalogOptions? options = null) =>
        new([], null, status, new ProviderModelCache(), options);

    public static ProviderCatalog Create(
        IReadOnlyList<ProviderDefinition> definitions,
        string? defaultId,
        ProviderSecretStore secrets,
        ProviderCredentials credentials,
        ProviderModelCache? cache = null,
        ProviderCatalogOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(credentials);

        var sharedCache = cache ?? new ProviderModelCache();
        var sharedCredentials = credentials;
        var providers = new List<ConnectedProvider>(definitions.Count);
        foreach (var definition in definitions)
        {
            providers.Add(new ConnectedProvider(
                definition,
                secrets,
                sharedCache,
                sharedCredentials,
                options?.ModelCatalog,
                options?.Memo,
                AcpModelSurface.Shared));
        }

        // An installed-but-unprobed ACP provider has no model list yet, so it is never the provider a new session starts on
        // a default that names one falls back to the first usable provider.
        var defaultProvider =
            providers.FirstOrDefault(provider => string.Equals(provider.Id, defaultId, StringComparison.Ordinal) && !provider.Definition.IsUnprobed) ??
            providers.FirstOrDefault(provider => !provider.Definition.IsUnprobed);
        var status = defaultProvider is null
            ? ProviderStrings.ProvidersStoreSectionMissingText()
            : ProviderStrings.ProvidersStoreReadyText(defaultProvider.DisplayName + " · " + defaultProvider.DefaultModel);
        return new ProviderCatalog(providers, defaultProvider, status, sharedCache, options);
    }

    /// <summary>The provider with this id, or <c>null</c>; a missing id means the caller wants the default.</summary>
    public ConnectedProvider? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return Default;
        }

        foreach (var provider in Providers)
        {
            if (string.Equals(provider.Id, id, StringComparison.Ordinal))
            {
                return provider;
            }
        }

        return null;
    }

    /// <summary>
    /// The default model settings (provider + model + effort), or an empty model when nothing is configured. Never an ACP
    /// provider: its model list is empty until probed and it only runs inside a root session's channel, so no default
    /// resolution (automation, sub-agent fallback) may land on it.
    /// </summary>
    public ModelSettings DefaultModelSettings
    {
        get
        {
            var chosen = Providers.FirstOrDefault(static provider => !provider.Definition.IsAcp);
            return chosen is null ? new ModelSettings(string.Empty) : chosen.Definition.DefaultModelSettings;
        }
    }

    /// <summary>
    /// Metadata for a model in the context of the provider that serves it. The session readout knows both, so the same
    /// model id on two providers is not priced with the wrong provider's prices; without a provider id the default one is
    /// asked first, then the first provider whose chain knows the model.
    /// </summary>
    public ModelMetadata MetadataFor(string? modelId, string? providerId = null)
    {
        if (string.IsNullOrEmpty(modelId))
        {
            return ModelMetadata.Unknown;
        }

        if (!string.IsNullOrWhiteSpace(providerId) && Find(providerId) is { } chosen)
        {
            return WithDefaultWindow(chosen, chosen.MetadataFor(modelId), modelId);
        }

        if (Default is { } defaultProvider)
        {
            var resolved = WithDefaultWindow(defaultProvider, defaultProvider.MetadataFor(modelId), modelId);
            if (resolved.IsKnown)
            {
                return resolved;
            }
        }

        foreach (var provider in Providers)
        {
            var resolved = WithDefaultWindow(provider, provider.MetadataFor(modelId), modelId);
            if (resolved.IsKnown)
            {
                return resolved;
            }
        }

        var table = ModelMetadataResolver.Resolve(modelId, modelCatalog?.Lookup(null, null, null, modelId), providerMetadata: null, userOverride: null);
        var effective = DefaultContextWindow.Resolve(table.ContextWindow);
        return effective == table.ContextWindow ? table : table with { ContextWindow = effective };
    }

    /// <summary>
    /// The raw context window (<c>limit.context</c>) from the metadata chain without the global
    /// <c>modelCatalog.defaultContextWindow</c> override, used where OpenCode fits output against <c>limit.context</c>.
    /// </summary>
    public int? ContextLimit(string? modelId, string? providerId = null)
    {
        var metadata = RawMetadataFor(modelId, providerId);
        return metadata.ContextWindow is > 0 ? metadata.ContextWindow : null;
    }

    /// <summary>The opaque credential identity serving a model, for scoping provider-native compaction windows.</summary>
    public string? CredentialFingerprint(ModelSettings model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return Find(model.ProviderId)?.CredentialFingerprint();
    }

    /// <summary>
    /// The input window compaction sizes requests against, from the metadata chain without the global
    /// <c>modelCatalog.defaultContextWindow</c> convenience: the smaller of <see cref="ModelMetadata.InputLimit"/> and
    /// <see cref="ModelMetadata.ContextWindow"/> when both are stated, otherwise either one that is. Null when unknown.
    /// </summary>
    public int? CompactionWindow(string? modelId, string? providerId = null)
    {
        var metadata = RawMetadataFor(modelId, providerId);
        var input = metadata.InputLimit is > 0 ? metadata.InputLimit : null;
        var context = metadata.ContextWindow is > 0 ? metadata.ContextWindow : null;
        return input is { } limit && context is { } window
            ? Math.Min(limit, window)
            : input ?? context;
    }

    private ModelMetadata RawMetadataFor(string? modelId, string? providerId)
    {
        if (string.IsNullOrEmpty(modelId))
        {
            return ModelMetadata.Unknown;
        }

        if (!string.IsNullOrWhiteSpace(providerId) && Find(providerId) is { } chosen)
        {
            return chosen.MetadataFor(modelId);
        }

        if (Default is { } defaultProvider)
        {
            var resolved = defaultProvider.MetadataFor(modelId);
            if (resolved.IsKnown)
            {
                return resolved;
            }
        }

        foreach (var provider in Providers)
        {
            var resolved = provider.MetadataFor(modelId);
            if (resolved.IsKnown)
            {
                return resolved;
            }
        }

        return ModelMetadataResolver.Resolve(
            modelId,
            modelCatalog?.Lookup(null, null, null, modelId),
            providerMetadata: null,
            userOverride: null);
    }

    /// <summary>
    /// The reasoning steps for a model, in the context of the provider that serves it (a model id can be served by two
    /// providers with different step maps). Same order as <see cref="MetadataFor"/>: the provider that actually serves the
    /// model first, then the default one, then any provider that knows it, then the compiled table.
    /// </summary>
    public IReadOnlyList<ThinkingEffort> ThinkingStepsFor(string? modelId, string? providerId = null)
    {
        if (!string.IsNullOrWhiteSpace(providerId) && Find(providerId) is { } chosen)
        {
            return chosen.ThinkingStepsFor(modelId);
        }

        if (Default is { } defaultProvider)
        {
            var steps = defaultProvider.ThinkingStepsFor(modelId);
            if (steps.Count > 1)
            {
                return steps;
            }
        }

        foreach (var provider in Providers)
        {
            var steps = provider.ThinkingStepsFor(modelId);
            if (steps.Count > 1)
            {
                return steps;
            }
        }

        return ThinkingLevels.For(modelId);
    }

    private ModelMetadata WithDefaultWindow(ConnectedProvider provider, ModelMetadata resolved, string modelId) =>
        WithGlobalWindow(
            DefaultContextWindow,
            provider.Definition.Overrides.TryGetValue(modelId, out var overridden) ? overridden.ContextWindow : null,
            resolved);

    /// <summary>
    /// Applies the global context window over the resolved metadata. An absolute count wins over a per-model override that
    /// only carries prices (setting prices must not silently drop the global limit) and loses to one that names a window
    /// (<paramref name="namedWindow"/>, whether it is the saved one or the staged one a preview is showing), exactly as
    /// before. A share scales the window the chain already found — catalog snapshot, provider report or a per-model
    /// override — and leaves the model unknown when none of them knows one.
    /// </summary>
    internal static ModelMetadata WithGlobalWindow(ContextWindowDefault global, int? namedWindow, ModelMetadata resolved)
    {
        if (global.IsEmpty)
        {
            return resolved;
        }

        if (global.Tokens is { } tokens)
        {
            return namedWindow is > 0 || resolved.ContextWindow == tokens
                ? resolved
                : resolved with { ContextWindow = tokens };
        }

        var scaled = global.Resolve(resolved.ContextWindow);
        return scaled == resolved.ContextWindow ? resolved : resolved with { ContextWindow = scaled };
    }

    /// <summary>The provider behind a model request: its own <see cref="ModelSettings.ProviderId"/>, else the default.</summary>
    public IChatProvider CreateProvider(ModelSettings settings, HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var provider = Find(settings.ProviderId);
        if (provider is null)
        {
            AppLogs.Providers.ZLogWarning($"unknown provider id in a model request; falling back to the default");
            provider = Default;
        }

        return provider?.CreateProvider(http) ?? MissingCredentialProviderForNoProvider();
    }

    /// <summary>
    /// Non-root predicate for HTTP-only surfaces that have no session ACP channel (compaction summaries, automations, and
    /// default-model resolution outside a root session): excludes all ACP providers.
    /// </summary>
    public bool SelectableOutsideRoot(string? providerId)
    {
        var provider = Find(providerId) ?? Default;
        return provider is not null && !provider.Definition.IsAcp;
    }

    /// <summary>
    /// Sub-agent eligibility predicate consulted by <c>spawn_agent</c>, <c>models</c>, and non-compaction agent defaults:
    /// allows HTTP providers and probed ACP providers (multiplexed over the session's shared ACP channel), while excluding
    /// unprobed ACP providers whose model list has not been discovered yet.
    /// </summary>
    public bool SelectableForSubAgent(string? providerId)
    {
        var provider = Find(providerId) ?? Default;
        return provider is not null && !provider.Definition.IsUnprobed;
    }

    private static IChatProvider MissingCredentialProviderForNoProvider() =>
        new MissingCredentialProvider("unconfigured", ProviderStrings.ProvidersStoreSectionMissingText());
}
