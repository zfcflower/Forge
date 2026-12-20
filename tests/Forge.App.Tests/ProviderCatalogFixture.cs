using Forge.Abstractions;
using Forge.App.Providers;
using Forge.Core.Providers;

namespace Forge.App.Tests;

/// <summary>A provider the fixture builds: only the fields model lookup, thinking steps and metadata resolution read.</summary>
internal sealed record FixtureProvider(
    string Id,
    string Name,
    string[] Models,
    int? MaxOutputTokens = null,
    IReadOnlyDictionary<string, ModelMetadata>? Overrides = null,
    ProviderProtocol Protocol = ProviderProtocol.OpenAiCompatible,
    bool NativeCompaction = false,
    AcpProviderConfig? Acp = null);

/// <summary>
/// A real <see cref="ProviderCatalog"/> over a throwaway directory and HTTP client. The tests that need the catalogue
/// exercise the same chain the app runs (the compiled thinking table, model metadata, per-provider lists) instead of a
/// stand-in that could disagree with it.
/// </summary>
internal sealed class ProviderCatalogFixture : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-catalog-");
    private readonly HttpClient http = new();
    private readonly ProviderSecretStore secrets;
    private readonly ProviderCredentials credentials;

    public ProviderCatalogFixture()
    {
        Directory.CreateDirectory(root);
        secrets = new ProviderSecretStore(root);
        credentials = new ProviderCredentials(http, secrets);
    }

    public ProviderCatalog Create(string? defaultId, params FixtureProvider[] providers) =>
        Create(defaultId, snapshot: null, providers);

    /// <summary>The same catalogue over a snapshot of the fetched catalog, so metadata resolution sees what the daily
    /// refresh would have delivered - without the network.</summary>
    public ProviderCatalog Create(string? defaultId, ModelCatalogSnapshot? snapshot, params FixtureProvider[] providers) =>
        CreateCore(defaultId, snapshot, ContextWindowDefault.Empty, providers);

    /// <summary>The same catalogue plus a global default window, to prove compaction ignores that display convenience.</summary>
    public ProviderCatalog Create(
        string? defaultId,
        ModelCatalogSnapshot snapshot,
        ContextWindowDefault defaultContextWindow,
        params FixtureProvider[] providers) =>
        CreateCore(defaultId, snapshot, defaultContextWindow, providers);

    private ProviderCatalog CreateCore(
        string? defaultId,
        ModelCatalogSnapshot? snapshot,
        ContextWindowDefault defaultContextWindow,
        FixtureProvider[] providers)
    {
        ModelCatalogStore? store = null;
        if (snapshot is not null)
        {
            store = new ModelCatalogStore(root);
            // The store reads its file on the pool from the constructor on: wait for that read to end before writing the snapshot
            // and before the test deletes the directory, or the read can still hold the file the delete needs.
            store.Loaded.GetAwaiter().GetResult();
            store.Apply(snapshot);
        }

        var definitions = new ProviderDefinition[providers.Length];
        for (var index = 0; index < providers.Length; index++)
        {
            var provider = providers[index];
            definitions[index] = new ProviderDefinition
            {
                Id = provider.Id,
                PresetId = "custom",
                DisplayName = provider.Name,
                Protocol = provider.Protocol,
                BaseUrl = "https://example.invalid",
                CredentialKind = ProviderCredentialKind.ApiKey,
                Models = provider.Models,
                DefaultModel = provider.Models.Length > 0 ? provider.Models[0] : string.Empty,
                MaxOutputTokens = provider.MaxOutputTokens,
                Overrides = provider.Overrides ?? new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
                NativeCompaction = provider.NativeCompaction,
                Acp = provider.Acp,
            };
        }

        if (store is not null)
        {
            // The store materializes the connected providers' model rows: apply the snapshot first (it wrote the file), then
            // lay the catalogue's rows over it, the same order the app runs at startup.
            store.UpdateProvidersAsync(
                    [.. definitions.Select(static definition => new ModelCatalogProviderRow(
                        definition.PresetId,
                        definition.Id,
                        definition.DisplayName,
                        definition.Models,
                        definition.DefaultModel))])
                .GetAwaiter().GetResult();
        }

        return ProviderCatalog.Create(
            definitions,
            defaultId,
            secrets,
            credentials,
            options: new ProviderCatalogOptions
            {
                DefaultContextWindow = defaultContextWindow,
                ModelCatalog = store,
            });
    }

    /// <summary>A snapshot with one window-1M model per entry, the shape the leak regression needs: two providers
    /// listing the same model id with different caps.</summary>
    public static ModelCatalogSnapshot Snapshot(params (string Provider, string Id, int? MaxOutput)[] entries)
    {
        var providers = new Dictionary<string, IReadOnlyDictionary<string, ModelCatalogModel>>(StringComparer.Ordinal);
        foreach (var group in entries.GroupBy(entry => entry.Provider, StringComparer.Ordinal))
        {
            var models = new Dictionary<string, ModelCatalogModel>(StringComparer.Ordinal);
            foreach (var entry in group)
            {
                models[entry.Id] = new ModelCatalogModel(1_000_000, entry.MaxOutput, null, null, null);
            }

            providers[group.Key] = models;
        }

        return new ModelCatalogSnapshot("https://catalog.example", null, DateTimeOffset.UtcNow, providers);
    }

    public void Dispose()
    {
        http.Dispose();
        TempDirectories.Delete(root);
    }
}
