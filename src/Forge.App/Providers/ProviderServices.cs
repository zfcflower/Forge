using System.Globalization;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Acp.Registry;
using Forge.App.Localization;
using Forge.Core.Providers;

namespace Forge.App.Providers;

/// <summary>
/// The provider feature's service: the stored definitions, the encrypted secrets behind them, the in-memory model cache and
/// the credential resolvers, plus the two operations the UI drives (save, refresh a model list). AppComposition owns one
/// instance for the whole process; a runtime factory closure over <see cref="CreateProvider"/> therefore always sees the
/// current catalogue, so a provider added while a session is open is reachable without a restart.
/// </summary>
internal sealed class ProviderServices
{
    /// <summary>The product id GitHub binds a Copilot token to; must match the one used when minting it.</summary>
    internal const string CopilotIntegrationId = "copilot-chat";

    /// <summary>Advertised client version for Copilot's endpoints; a fixed literal, not the assembly version.</summary>
    internal const string CopilotEditorVersion = "Forge/1.0";

    /// <summary>
    /// The plugin version Copilot's endpoints expect beside <see cref="CopilotEditorVersion"/>. Lowercase by contract:
    /// it is the identifier of the CLI the token was minted for, and <see cref="CopilotAuthentication"/> sends the same
    /// literal on the sign-in calls, so an API call that spelled it differently would not match the token's client.
    /// </summary>
    internal const string CopilotEditorPluginVersion = "forge/1.0";

    private readonly HttpClient http;
    private readonly HttpClient metadataHttp;
    private readonly string dataDirectory;
    private readonly AcpHostPool? acpHosts;
    private AcpInstaller? acpInstaller;
    private ProviderCatalog catalog;

    /// <param name="metadataHttp">Optional compressed HTTP client for non-streaming metadata requests (<c>/models</c>); defaults to <paramref name="http"/>.</param>
    /// <param name="acpHosts">Shared application ACP host pool; invalidated when ACP provider configs or credentials change.</param>
    public ProviderServices(
        string settingsPath,
        string dataDirectory,
        HttpClient http,
        TimeProvider? time = null,
        HttpClient? metadataHttp = null,
        AcpHostPool? acpHosts = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(http);
        this.http = http;
        this.metadataHttp = metadataHttp ?? http;
        this.dataDirectory = dataDirectory;
        this.acpHosts = acpHosts;
        Store = new ProviderStore(settingsPath);
        Secrets = new ProviderSecretStore(dataDirectory);
        // Both caches live beside settings.json and are read on the pool: a cold start shows unknown prices until they
        // arrive instead of blocking the window on a JSON parse.
        Cache = new ProviderModelCache(Path.Combine(dataDirectory, ProviderModelsFile.FileName));
        ModelCatalog = new ModelCatalogStore(dataDirectory, time);
        AcpModelSurface.Shared.Attach(Cache);
        // One memo for the whole process: the chain's inputs all live here, so the invalidation points do too.
        Memo = new ModelMetadataMemo();
        ModelCatalog.Changed += (_, _) => Memo.Invalidate();
        // The provider cache also lands asynchronously; an answer resolved before it did would be remembered as "the catalog
        // knows nothing" until the next save, so the memo is dropped again when the file has been read.
        _ = InvalidateMemoWhenModelListsLoadAsync();
        Credentials = new ProviderCredentials(http, Secrets, time);
        // Warm the encrypted store on the pool: the first reader would otherwise be the settings page (UI thread) or the
        // first provider status line, and decrypting on the UI thread is exactly what the shell must not do.
        _ = Secrets.WarmAsync();
        catalog = Store.Load(Secrets, Credentials, Cache, ModelCatalog);
        _ = ModelCatalog.UpdateProvidersAsync(CatalogRows(catalog));
    }

    /// <summary>The rows the catalog cache materializes: every connected provider's configured models (the applied rows).</summary>
    private static IReadOnlyList<ModelCatalogProviderRow> CatalogRows(ProviderCatalog catalog) =>
        [.. catalog.Providers.Select(provider => new ModelCatalogProviderRow(
            provider.Definition.PresetId,
            provider.Id,
            provider.DisplayName,
            provider.Definition.Models,
            provider.Definition.DefaultModel))];

    public ProviderStore Store { get; }

    public ProviderSecretStore Secrets { get; }

    public ProviderModelCache Cache { get; }

    /// <summary>The fetched model catalog (<c>model-catalog.json</c>): the weakest layer of the metadata chain.</summary>
    public ModelCatalogStore ModelCatalog { get; }

    /// <summary>Resolved metadata per (provider, model); dropped whenever the catalog, a model list or settings change.</summary>
    public ModelMetadataMemo Memo { get; }

    public ProviderCredentials Credentials { get; }

    /// <summary>The current catalogue; replaced whole on every save, so readers never see a half-applied edit.</summary>
    public ProviderCatalog Catalog => catalog;

    /// <summary>
    /// Opens a sign-in program in a terminal of the active session and calls <c>ended</c> once it exits; false when no
    /// terminal could be opened. Set by the main window; without it the UI shows the command line instead.
    /// </summary>
    public Func<IReadOnlyList<string>, IReadOnlyDictionary<string, string>, Action, bool>? RunInTerminal { get; set; }

    /// <summary>Raised on the thread that saved or reloaded, after <see cref="Catalog"/> has been replaced.</summary>
    public event EventHandler? Changed;

    /// <summary>Re-reads <c>settings.json</c>; the running sessions keep the catalogue they already captured.</summary>
    public ProviderCatalog Reload()
    {
        // A reload is the moment the account or its settings may have changed, so what this process learned about refused betas is
        // forgotten: an account that was fixed must not stay on the reduced shape until the next launch.
        ProviderDegradations.Clear();
        catalog = Store.Load(Secrets, Credentials, Cache, ModelCatalog);
        ModelCatalog.UpdateProvidersAsync(CatalogRows(catalog)).GetAwaiter().GetResult();
        Memo.Invalidate();
        Changed?.Invoke(this, EventArgs.Empty);
        return catalog;
    }

    /// <summary>
    /// The same reload, off the caller's thread: the settings page's refresh is a user action, and reading the file plus
    /// building the catalogue is file work the UI thread must not do.
    /// </summary>
    public async Task<ProviderCatalog> ReloadAsync(CancellationToken cancellationToken = default)
    {
        var loaded = await Task.Run(
            () =>
            {
                Secrets.WarmAsync(CancellationToken.None).GetAwaiter().GetResult();
                return Store.Load(Secrets, Credentials, Cache, ModelCatalog);
            },
            cancellationToken).ConfigureAwait(true);
        ProviderDegradations.Clear();
        await ModelCatalog.UpdateProvidersAsync(CatalogRows(loaded)).ConfigureAwait(true);
        Memo.Invalidate();
        catalog = loaded;
        Changed?.Invoke(this, EventArgs.Empty);
        return catalog;
    }

    /// <summary>
    /// Writes the definitions and swaps the catalogue in. The file write runs on the pool; the swap happens after it, so a
    /// failed write leaves both the file and the live catalogue untouched.
    /// </summary>
    public async Task SaveAsync(
        IReadOnlyList<ProviderDefinition> definitions,
        string? defaultId,
        ContextWindowDefault defaultContextWindow,
        string? modelCatalogSourceUrl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        IReadOnlyList<ProviderDefinition> frozen = [.. definitions];
        // Null means "the page did not touch the address"; the URL is only ever changed from the catalog row.
        var sourceUrl = modelCatalogSourceUrl ?? catalog.ModelCatalogSourceUrl;
        var staleAcpProviders = ChangedAcpSurfaceProviders(frozen);
        await Task.Run(() => Store.Save(frozen, defaultId, defaultContextWindow, sourceUrl), cancellationToken).ConfigureAwait(true);
        // Re-read rather than rebuild from the arguments: the file also holds the wire claim, and a catalogue assembled from the save
        // call alone would silently drop it until the next launch.
        catalog = await Task.Run(() => Store.Load(Secrets, Credentials, Cache, ModelCatalog), cancellationToken).ConfigureAwait(true);
        foreach (var providerId in staleAcpProviders)
        {
            AcpModelSurface.Shared.Forget(providerId);
            acpHosts?.Invalidate(providerId);
        }

        await ModelCatalog.UpdateProvidersAsync(CatalogRows(catalog)).ConfigureAwait(true);
        Memo.Invalidate();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // A removed ACP provider or one whose command/launch configuration changed no longer owns the models and thinking
    // levels its last probe cached under the old id.
    private IReadOnlyList<string> ChangedAcpSurfaceProviders(IReadOnlyList<ProviderDefinition> next)
    {
        var previous = new Dictionary<string, AcpProviderConfig?>(StringComparer.Ordinal);
        foreach (var provider in catalog.Providers)
        {
            if (provider.Definition.Protocol == ProviderProtocol.Acp)
            {
                previous[provider.Definition.Id] = provider.Definition.Acp;
            }
        }

        if (previous.Count == 0)
        {
            return [];
        }

        var incoming = new Dictionary<string, AcpProviderConfig?>(StringComparer.Ordinal);
        foreach (var definition in next)
        {
            if (definition.Protocol == ProviderProtocol.Acp)
            {
                incoming[definition.Id] = definition.Acp;
            }
        }

        var stale = new List<string>(previous.Count);
        foreach (var (id, config) in previous)
        {
            if (!incoming.TryGetValue(id, out var updated) || !SameAcpLaunch(config, updated))
            {
                stale.Add(id);
            }
        }

        return stale;
    }

    private static bool SameAcpLaunch(AcpProviderConfig? left, AcpProviderConfig? right) =>
        left is not null
        && right is not null
        && string.Equals(left.Command, right.Command, StringComparison.Ordinal)
        && left.Arguments.Count == right.Arguments.Count
        && left.Arguments.SequenceEqual(right.Arguments, StringComparer.Ordinal)
        && left.Environment.Count == right.Environment.Count
        && left.Environment.All(pair =>
            right.Environment.TryGetValue(pair.Key, out var value)
            && string.Equals(pair.Value, value, StringComparison.Ordinal))
        && string.Equals(left.DataDirectory, right.DataDirectory, StringComparison.Ordinal)
        && string.Equals(left.AgentId, right.AgentId, StringComparison.Ordinal)
        && string.Equals(left.AgentVersion, right.AgentVersion, StringComparison.Ordinal);

    /// <summary>
    /// Saves one provider's cache lifetime and swaps the catalogue in, so the next turn uses it. Only the field named here changes; every
    /// other setting is carried over from the live catalogue, which is what keeps one row's control from rewriting another row's data.
    /// </summary>
    public async Task SaveCacheTtlAsync(string providerId, string? ttl, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var normalized = string.IsNullOrWhiteSpace(ttl) || ttl == "auto" ? null : ttl;
        ProviderDefinition[] definitions = [.. catalog.Providers.Select(provider =>
            string.Equals(provider.Id, providerId, StringComparison.Ordinal)
                ? provider.Definition with { PromptCacheTtl = normalized }
                : provider.Definition)];
        await SaveAsync(definitions, catalog.Default?.Id, catalog.DefaultContextWindow, catalog.ModelCatalogSourceUrl, cancellationToken)
            .ConfigureAwait(true);
    }

    private async Task InvalidateMemoWhenModelListsLoadAsync()
    {
        try
        {
            await Cache.Loaded.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A cache that could not be read is the same as an empty one; the memo holding pre-load answers is still wrong.
        }

        Memo.Invalidate();
    }

    /// <summary>Builds the provider for one model request from the live catalogue.</summary>
    public IChatProvider CreateProvider(ModelSettings settings) => catalog.CreateProvider(settings, http);

    /// <summary>
    /// A catalogue of one, for a definition that is not saved yet (the editor's "refresh models" before the first save).
    /// It shares the secrets, the model cache and the credential resolvers, so a pasted key works immediately.
    /// </summary>
    public ConnectedProvider CreateTransient(ProviderDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var transient = ProviderCatalog.Create(
            [definition],
            definition.Id,
            Secrets,
            Credentials,
            Cache,
            // No memo: a transient definition is not saved, so a (provider, model) memo entry could not be invalidated by
            // the normal "config saved" path and would keep answering for a definition that no longer exists.
            new ProviderCatalogOptions(ModelCatalog: ModelCatalog));
        return transient.Default ?? new ConnectedProvider(definition, Secrets, Cache, Credentials, ModelCatalog);
    }

    /// <summary>
    /// The connection test for a preset that cannot list its models (Anthropic-protocol vendors): one tiny turn through the
    /// provider's own chat path. The first stream event proves the endpoint, the credential and the model id together; the
    /// reply text is discarded.
    /// </summary>
    public async Task VerifyChatAsync(ConnectedProvider provider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrWhiteSpace(provider.DefaultModel))
        {
            throw new ProviderException(ProviderStrings.ProvidersStatusNoModelForTestText().Resolve(), retryable: false);
        }

        var chat = provider.CreateProvider(http);
        var request = new ChatRequest(
            string.Empty,
            [],
            [ChatMessage.User("ping")],
            new ModelSettings(provider.DefaultModel, ThinkingEffort.Off, MaxOutputTokens: 16, ProviderId: provider.Id));
        await foreach (var _ in chat.StreamAsync(request, cancellationToken).ConfigureAwait(false))
        {
            return;
        }
    }

    /// <summary>
    /// Asks one provider for its model list and stores the answer in the in-memory cache (ids and any metadata the server
    /// reports). The headers are the provider's own credentials, built exactly the way a chat request builds them.
    /// </summary>
    public async Task<ProviderModelList> RefreshModelsAsync(ConnectedProvider provider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var request = await ListRequestAsync(provider, cancellationToken).ConfigureAwait(false);
        var list = await ProviderModelListing
            .FetchAsync(request.BaseUrl, request.Headers, metadataHttp, cancellationToken, request.Query, request.Shape)
            .ConfigureAwait(false);
        Cache.Set(provider.Id, list);
        // Awaited, not fire-and-forget: the refresh is only finished once the answers are also on disk for the next start.
        await Cache.SaveAsync(cancellationToken).ConfigureAwait(false);
        catalog = Store.Load(Secrets, Credentials, Cache, ModelCatalog);
        Memo.Invalidate();
        Changed?.Invoke(this, EventArgs.Empty);
        return list;
    }

    /// <summary>
    /// The URL and headers for a <c>/models</c> call. Sign-in providers resolve their credential here (a network call for
    /// Copilot's session token), which is why listing is asynchronous like a turn.
    /// </summary>
    private async Task<(string BaseUrl, string? Query, IReadOnlyDictionary<string, string> Headers, ModelListingShape Shape)> ListRequestAsync(
        ConnectedProvider provider,
        CancellationToken cancellationToken)
    {
        var definition = provider.Definition;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var baseUrl = definition.BaseUrl;
        switch (definition.CredentialKind)
        {
            case ProviderCredentialKind.ApiKey:
                var key = provider.ResolveApiKey() ?? string.Empty;
                if (key.Length > 0)
                {
                    if (definition.Protocol == ProviderProtocol.Anthropic)
                    {
                        headers["x-api-key"] = key;
                        headers["anthropic-version"] = AnthropicProvider.Version;
                    }
                    else if (definition.Protocol == ProviderProtocol.GoogleGemini)
                    {
                        // Both of Google's endpoints take the key in this header, on the listing as on a turn.
                        headers["x-goog-api-key"] = key;
                    }
                    else
                    {
                        headers["Authorization"] = "Bearer " + key;
                    }
                }

                break;

            case ProviderCredentialKind.GitHubCopilot:
                var session = await Credentials.GetCopilotSessionAsync(provider.Id, cancellationToken).ConfigureAwait(false);
                baseUrl = session.ApiBaseUrl;
                headers["Authorization"] = "Bearer " + session.Token;
                headers["Copilot-Integration-Id"] = CopilotIntegrationId;
                headers["Editor-Version"] = CopilotEditorVersion;
                headers["Editor-Plugin-Version"] = CopilotEditorPluginVersion;
                break;

            case ProviderCredentialKind.KimiCode:
                var accessToken = await Credentials.GetKimiAccessTokenAsync(provider.Id, cancellationToken).ConfigureAwait(false);
                headers["Authorization"] = "Bearer " + accessToken;
                break;

            case ProviderCredentialKind.XAiSubscription:
                var xaiAccessToken = await Credentials.GetXAiAccessTokenAsync(provider.Id, cancellationToken).ConfigureAwait(false);
                headers["Authorization"] = "Bearer " + xaiAccessToken;
                break;

            // Meta and ChatGPT list no models of their own kind here, but the headers are built the same way a chat request
            // builds them, so a listing call (or a connection test that reuses it) carries the same credential.
            case ProviderCredentialKind.MetaSubscription:
                var metaApiKey = await Credentials.GetMetaApiKeyAsync(provider.Id, cancellationToken).ConfigureAwait(false);
                headers["Authorization"] = "Bearer " + metaApiKey;
                break;

            case ProviderCredentialKind.ChatGptSubscription:
                var chatGpt = await Credentials.GetChatGptTokenAsync(provider.Id, cancellationToken).ConfigureAwait(false);
                ChatGptAuthentication.ApplyHeaders(headers, chatGpt.AccessToken, chatGpt.AccountId);
                break;
        }

        foreach (var (name, value) in definition.Headers)
        {
            headers[name] = value;
        }

        // The protocol, not the preset, decides where a listing hangs: Anthropic's lives under the version segment its
        // messages path uses, which the base deliberately does not carry, and Google's moves to the regional publisher
        // root when the entry names a project.
        var (root, query, shape) = ProviderModelListing.ListRequest(definition.Protocol, baseUrl, definition.Google);
        return (root, query, headers, shape);
    }

    /// <summary>
    /// The ACP installer over this installation's data root (<c>acp/agents/&lt;id&gt;/&lt;version&gt;/&lt;platform&gt;</c>). It reuses
    /// the same download/extract guards as the dependency installer; nothing is fetched until an
    /// install or a registry read asks it to.
    /// </summary>
    public AcpInstaller AcpInstaller => acpInstaller ??= new AcpInstaller(http, dataDirectory);

    /// <summary>Reads the ACP registry through the six-hour cache, falling back to the cached copy when the fetch fails.</summary>
    public Task<Forge.Acp.Registry.AcpRegistryIndex> LoadAcpRegistryAsync(
        string? sourceUrl = null,
        CancellationToken cancellationToken = default) =>
        AcpInstaller.RegistryClient.ReadAsync(sourceUrl, cancellationToken, forceRefresh: false);

    /// <summary>Reads the ACP registry, optionally bypassing the six-hour cache to refresh immediately.</summary>
    public Task<Forge.Acp.Registry.AcpRegistryIndex> LoadAcpRegistryAsync(
        string? sourceUrl,
        bool forceRefresh,
        CancellationToken cancellationToken = default) =>
        AcpInstaller.RegistryClient.ReadAsync(sourceUrl, cancellationToken, forceRefresh);

    /// <summary>
    /// Stores one <c>env_var</c> sign-in's values in the encrypted secret store and records only the
    /// <see cref="AcpEnvironment.Placeholder"/> references in the provider's environment; other entries stay untouched.
    /// </summary>
    public Task SaveAcpEnvironmentValuesAsync(
        ConnectedProvider provider,
        IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return SaveAcpEnvironmentValuesAsync(provider.Id, values, cancellationToken);
    }

    /// <summary>Stores the sign-in values for one connected provider under its id and saves its environment references.</summary>
    public async Task SaveAcpEnvironmentValuesAsync(
        string providerId,
        IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            throw new ArgumentException("At least one environment value is required.", nameof(values));
        }

        var validated = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            if (!AcpEnvironment.IsValidVariableName(name))
            {
                throw new ArgumentException($"'{name}' is not a valid environment variable name.", nameof(values));
            }

            if (string.IsNullOrWhiteSpace(value) || value.Contains('\r') || value.Contains('\n') || value.Contains('\0'))
            {
                throw new ArgumentException($"The value for '{name}' cannot be empty or contain a newline.", nameof(values));
            }

            validated[name] = value;
        }

        var provider = catalog.Find(providerId)
            ?? throw new InvalidOperationException($"Provider '{providerId}' is not connected.");
        var config = provider.Definition.Acp
            ?? throw new InvalidOperationException($"Provider '{providerId}' is not an ACP provider.");
        await Task.Run(
                () =>
                {
                    foreach (var (name, value) in validated)
                    {
                        Secrets.Set(AcpEnvironment.Reference(providerId, name), value);
                    }
                },
                cancellationToken)
            .ConfigureAwait(true);

        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in config.Environment)
        {
            environment[name] = value;
        }

        foreach (var name in validated.Keys)
        {
            environment[name] = AcpEnvironment.Placeholder(providerId, name);
        }

        var updated = provider.Definition with { Acp = config with { Environment = environment } };
        var definitions = catalog.Providers.Select(candidate => candidate.Definition).ToList();
        var index = definitions.FindIndex(candidate => string.Equals(candidate.Id, updated.Id, StringComparison.Ordinal));
        if (index >= 0)
        {
            definitions[index] = updated;
        }
        else
        {
            definitions.Add(updated);
        }

        await SaveAsync(
                definitions,
                catalog.Default?.Id,
                catalog.DefaultContextWindow,
                catalog.ModelCatalogSourceUrl,
                cancellationToken)
            .ConfigureAwait(true);
        // Secret values may change while their placeholder strings stay identical, so force a rolling host restart.
        acpHosts?.Invalidate(providerId);
    }

    /// <summary>Triggers rolling replacement of the shared ACP host for <paramref name="providerId"/> (e.g., after sign-in).</summary>
    internal void InvalidateAcpHost(string providerId) => acpHosts?.Invalidate(providerId);

    /// <summary>Sends the agent's <c>authenticate</c> request through the shared host pool and rolls the host over on success.</summary>
    public async Task AuthenticateAcpAgentAsync(
        ConnectedProvider provider,
        string methodId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(methodId);
        var config = provider.Definition.Acp
            ?? throw new InvalidOperationException($"Provider '{provider.Id}' is not an ACP provider.");
        var hostOptions = new AcpHostOptions
        {
            ProviderId = provider.Id,
            Command = config.Command,
            Arguments = config.Arguments,
            Environment = AcpEnvironment.Resolve(config.Environment, provider.Id, Secrets.Get),
            DataDirectory = config.DataDirectory,
            AgentId = config.AgentId,
            AgentVersion = config.AgentVersion,
            ClientVersion = string.Empty,
            HostWorkingDirectory = AcpWorkingDirectory(),
        };
        var ownsHost = acpHosts is null;
        var host = acpHosts is not null ? acpHosts.GetOrCreate(hostOptions) : new AcpHost(hostOptions);
        try
        {
            await host.AuthenticateAsync(methodId, cancellationToken).ConfigureAwait(true);
            acpHosts?.Invalidate(provider.Id);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidOperationException(
                $"ACP authentication for '{provider.DisplayName}' failed: {exception.Message}",
                exception);
        }
        finally
        {
            if (ownsHost)
            {
                await host.DisposeAsync().ConfigureAwait(true);
            }
        }
    }

    /// <summary>
    /// Builds the program and environment for a terminal sign-in method: the provider's executable/package runner, the
    /// data-directory isolation variables and the method's own arguments/environment overrides.
    /// </summary>
    public AcpTerminalCommand AcpTerminalSignInCommand(ConnectedProvider provider, AcpAuthMethod method)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(method);
        if (method.Kind != AcpAuthMethodKind.Terminal)
        {
            throw new InvalidOperationException($"The ACP authentication method '{method.Id}' is not a terminal sign-in method.");
        }

        var config = provider.Definition.Acp
            ?? throw new InvalidOperationException($"Provider '{provider.Id}' is not an ACP provider.");
        if (string.IsNullOrWhiteSpace(config.Command))
        {
            throw new InvalidOperationException($"Provider '{provider.Id}' has no command.");
        }

        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in AcpEnvironment.Resolve(config.Environment, provider.Id, Secrets.Get))
        {
            environment[name] = value;
        }

        var displayEnvironment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in AcpHost.DataDirectoryEnvironment(config.DataDirectory, config.AgentId, config.Command))
        {
            environment[name] = value;
            if (value is not null)
            {
                displayEnvironment[name] = value;
            }
        }

        foreach (var (name, value) in method.Environment)
        {
            environment[name] = value;
            displayEnvironment[name] = value;
        }

        var program = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(method.Command))
        {
            program.Add(method.Command);
            program.AddRange(method.Arguments);
        }
        else
        {
            program.Add(config.Command);
            program.AddRange(RunnerPackageArguments(config.Command, config.Arguments));
            program.AddRange(method.Arguments);
        }

        var terminalEnvironment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in environment)
        {
            if (value is not null)
            {
                terminalEnvironment[name] = value;
            }
        }

        return new AcpTerminalCommand(program, terminalEnvironment, displayEnvironment);
    }

    private static IReadOnlyList<string> RunnerPackageArguments(string command, IReadOnlyList<string> arguments)
    {
        var runner = Path.GetFileNameWithoutExtension(command.Trim());
        if (string.Equals(runner, "npx", StringComparison.OrdinalIgnoreCase))
        {
            if (arguments.Count == 0)
            {
                return [];
            }

            return arguments.Count > 1 && string.Equals(arguments[0], "--yes", StringComparison.Ordinal)
                ? [arguments[0], arguments[1]]
                : [arguments[0]];
        }

        if (string.Equals(runner, "uvx", StringComparison.OrdinalIgnoreCase))
        {
            return arguments.Count > 0 ? [arguments[0]] : [];
        }

        return [];
    }

    /// <summary>
    /// Installs or updates one registry entry on this machine and saves it as an ACP provider. Every connected provider that
    /// names this registry id is updated in place (preserving its id, name, data directory, models and user environment
    /// overrides); when none exists a new provider is created. A failed install throws <see cref="AcpInstallException"/> and
    /// writes nothing. An unverified binary is refused unless <paramref name="allowUnverified"/> explicitly confirms it.
    /// </summary>
    public async Task<ConnectedProvider?> InstallAcpAgentAsync(
        AcpRegistryEntry entry,
        bool allowUnverified,
        Action<AcpInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var platform = AcpRegistryDocument.PlatformOf();
        var installed = await AcpInstaller.InstallAsync(entry, platform, allowUnverified, progress, cancellationToken).ConfigureAwait(true);
        var existing = catalog.Providers
            .Where(provider => string.Equals(provider.Definition.Acp?.AgentId, entry.Id, StringComparison.Ordinal))
            .ToList();
        var definitions = catalog.Providers.Select(provider => provider.Definition).ToList();
        if (existing.Count == 0)
        {
            var created = AcpDefinitions.New(catalog.Providers, entry.Name) with
            {
                Acp = new AcpProviderConfig(
                    installed.Command,
                    installed.Arguments,
                    CopyEnvironment(installed.Environment),
                    null,
                    entry.Id,
                    installed.Version ?? entry.Version),
            };
            definitions.Add(created);
            await SaveAsync(
                    definitions,
                    catalog.Default?.Id,
                    catalog.DefaultContextWindow,
                    catalog.ModelCatalogSourceUrl,
                    cancellationToken)
                .ConfigureAwait(true);
            return catalog.Find(created.Id);
        }

        foreach (var provider in existing)
        {
            var current = provider.Definition.Acp!;
            var updated = provider.Definition with
            {
                Acp = new AcpProviderConfig(
                    installed.Command,
                    installed.Arguments,
                    MergedAcpEnvironment(installed.Environment, current.Environment),
                    current.DataDirectory,
                    entry.Id,
                    installed.Version ?? entry.Version),
            };
            var index = definitions.FindIndex(candidate => string.Equals(candidate.Id, provider.Definition.Id, StringComparison.Ordinal));
            if (index >= 0)
            {
                definitions[index] = updated;
            }
            else
            {
                definitions.Add(updated);
            }
        }

        await SaveAsync(
                definitions,
                catalog.Default?.Id,
                catalog.DefaultContextWindow,
                catalog.ModelCatalogSourceUrl,
                cancellationToken)
            .ConfigureAwait(true);
        return catalog.Find(existing[0].Definition.Id);
    }

    /// <summary>
    /// Adds another isolated account instance of a registry agent without changing existing instances. A valid installed
    /// binary marker for the same entry/version/platform is reused without downloading; otherwise the entry is installed
    /// normally under <paramref name="allowUnverified"/>.
    /// </summary>
    public async Task<ConnectedProvider?> AddAcpAgentAccountAsync(
        AcpRegistryEntry entry,
        bool allowUnverified,
        Action<AcpInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var platform = AcpRegistryDocument.PlatformOf();
        AcpInstallResult installed;
        if (ReusableBinaryMarker(entry, platform) is { } marker)
        {
            var binary = entry.Distribution.Binary!;
            IReadOnlyList<string> arguments = marker.Marker.Arguments is { } saved ? saved : binary.Arguments;
            installed = new AcpInstallResult(marker.Marker.Command!, arguments, marker.Version, binary.Environment);
        }
        else
        {
            installed = await AcpInstaller.InstallAsync(entry, platform, allowUnverified, progress, cancellationToken).ConfigureAwait(true);
        }

        return await CreateAcpAccountAsync(entry, installed, installed.Version ?? entry.Version, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// Adds a provider that runs a detected local CLI instead of downloading anything. It keeps the agent's default
    /// configuration root (no data-directory override) so an existing CLI sign-in and settings are reused, and records the
    /// registry version it was added at; another account can still be added later with its own isolated folder.
    /// </summary>
    public async Task<ConnectedProvider?> AddLocalAcpAgentAsync(
        AcpRegistryEntry entry,
        AcpLocalCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(command);
        var baseName = string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name.Trim();
        var definition = AcpDefinitions.New(catalog.Providers, UniqueAcpDisplayName(baseName)) with
        {
            Acp = new AcpProviderConfig(
                command.Command,
                command.Arguments,
                CopyEnvironment(command.Environment),
                null,
                entry.Id,
                entry.Version),
        };
        var definitions = catalog.Providers.Select(provider => provider.Definition).ToList();
        definitions.Add(definition);
        await SaveAsync(
                definitions,
                catalog.Default?.Id,
                catalog.DefaultContextWindow,
                catalog.ModelCatalogSourceUrl,
                cancellationToken)
            .ConfigureAwait(true);
        return catalog.Find(definition.Id);
    }

    private AcpInstalledAgent? ReusableBinaryMarker(AcpRegistryEntry entry, string platform)
    {
        if (entry.Distribution.Binary is null)
        {
            return null;
        }

        var marker = AcpInstaller.InstalledOf(entry.Id, platform);
        return marker is not null
            && string.Equals(marker.Id, entry.Id, StringComparison.Ordinal)
            && string.Equals(marker.Version, entry.Version, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(marker.Marker.Command)
            && File.Exists(marker.Marker.Command)
                ? marker
                : null;
    }

    private async Task<ConnectedProvider?> CreateAcpAccountAsync(
        AcpRegistryEntry entry,
        AcpInstallResult installed,
        string? agentVersion,
        CancellationToken cancellationToken)
    {
        var baseName = string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name.Trim();
        var definition = AcpDefinitions.New(catalog.Providers, UniqueAcpDisplayName(baseName));
        var accountId = UniqueAccountId(definition.Id);
        var accountDirectory = AccountDirectory(accountId);
        Directory.CreateDirectory(accountDirectory);
        definition = definition with
        {
            Id = accountId,
            Acp = new AcpProviderConfig(
                installed.Command,
                installed.Arguments,
                CopyEnvironment(installed.Environment),
                accountDirectory,
                entry.Id,
                agentVersion),
        };
        var definitions = catalog.Providers.Select(provider => provider.Definition).ToList();
        definitions.Add(definition);
        await SaveAsync(
                definitions,
                catalog.Default?.Id,
                catalog.DefaultContextWindow,
                catalog.ModelCatalogSourceUrl,
                cancellationToken)
            .ConfigureAwait(true);
        return catalog.Find(definition.Id);
    }

    private string UniqueAcpDisplayName(string baseName)
    {
        var names = catalog.Providers
            .Select(static provider => provider.DisplayName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains(baseName))
        {
            return baseName;
        }

        for (var suffix = 2; ; suffix++)
        {
            var candidate = baseName + " " + suffix.ToString(CultureInfo.InvariantCulture);
            if (!names.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private string UniqueAccountId(string baseId)
    {
        var id = baseId;
        for (var suffix = 2;
             catalog.Providers.Any(provider => string.Equals(provider.Id, id, StringComparison.Ordinal))
             || Directory.Exists(AccountDirectory(id))
             || File.Exists(AccountDirectory(id));
             suffix++)
        {
            id = baseId + "-" + suffix.ToString(CultureInfo.InvariantCulture);
        }

        return id;
    }

    private string AccountDirectory(string providerId) =>
        Path.Combine(Path.GetFullPath(dataDirectory), "acp", "accounts", providerId);

    // Registry and detected-CLI distributions are external metadata: a value shaped like a Forge secret reference is
    // dropped instead of being allowed to point at the encrypted store.
    private static Dictionary<string, string?> CopyEnvironment(IReadOnlyDictionary<string, string?> environment)
    {
        var copy = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in environment)
        {
            if (!AcpEnvironment.HasPlaceholder(value))
            {
                copy[name] = value;
            }
        }

        return copy;
    }

    private static Dictionary<string, string?> MergedAcpEnvironment(
        IReadOnlyDictionary<string, string?> registry,
        IReadOnlyDictionary<string, string?>? existing)
    {
        var environment = CopyEnvironment(registry);
        if (existing is not null)
        {
            foreach (var (name, value) in existing)
            {
                environment[name] = value;
            }
        }

        return environment;
    }

    /// <summary>
    /// 「测试/刷新模型」 on one ACP provider: probes a fresh session, records what the agent's
    /// <c>configOptions</c> listed into <see cref="AcpModelSurface"/> and saves the probed model list into the definition.
    /// Nothing is saved when the probe fails; the returned result carries the reason (and whether it looks like a sign-in
    /// problem, which the form turns into the agent's own login guidance).
    /// </summary>
    public async Task<AcpProbeResult> ProbeAcpProviderAsync(ConnectedProvider provider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Definition.Acp is null)
        {
            throw new InvalidOperationException($"Provider '{provider.Id}' is not an ACP provider.");
        }

        var result = await ProbeAcpCoreAsync(provider.Id, provider.Definition, reusePool: true, cancellationToken).ConfigureAwait(true);
        if (!result.Ok || result.Models.Count == 0)
        {
            return result;
        }

        var preferred = provider.Definition.Models.Count > 0 && result.Models.Contains(provider.Definition.DefaultModel, StringComparer.Ordinal)
            ? provider.Definition.DefaultModel
            : result.Models[0];
        var updated = provider.Definition with { Models = [.. result.Models], DefaultModel = preferred };
        await SaveAsync(
                [.. catalog.Providers.Select(candidate => string.Equals(candidate.Id, provider.Id, StringComparison.Ordinal) ? updated : candidate.Definition)],
                catalog.Default?.Id,
                catalog.DefaultContextWindow,
                catalog.ModelCatalogSourceUrl,
                cancellationToken)
            .ConfigureAwait(true);
        return result;
    }

    /// <summary>
    /// Runs one probe session for a definition that need not be saved yet (the editor tests an ACP provider before saving);
    /// the answer fills <see cref="AcpModelSurface"/> under <paramref name="providerId"/> and nothing is written.
    /// </summary>
    public Task<AcpProbeResult> ProbeAcpDefinitionAsync(string providerId, ProviderDefinition definition, CancellationToken cancellationToken = default) =>
        ProbeAcpCoreAsync(providerId, definition, reusePool: false, cancellationToken);

    private Task<AcpProbeResult> ProbeAcpCoreAsync(
        string providerId,
        ProviderDefinition definition,
        bool reusePool,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(definition);
        var config = definition.Acp
            ?? throw new InvalidOperationException($"Provider '{definition.Id}' is not an ACP provider.");
        var resolved = config with { Environment = AcpEnvironment.Resolve(config.Environment, definition.Id, Secrets.Get) };
        return AcpProbe.RunAsync(providerId, resolved, AcpWorkingDirectory(), string.Empty, acpHosts, reusePool, cancellationToken);
    }

    private string AcpWorkingDirectory()
    {
        var workingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(workingDirectory) ? dataDirectory : workingDirectory;
    }

    /// <summary>The sentence the shell shows when nothing is connected, resolved in the current language.</summary>
    public LocText StatusText => catalog.StatusText;

    public bool IsConfigured => catalog.IsConfigured;
}
