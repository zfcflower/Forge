using Forge.Core.Providers;
using Forge.IO;
using Forge.Logging;

namespace Forge.App.Cushty.Backend;

internal enum ForgeModelCatalogRefreshMode
{
    /// <summary>The daily 05:00 run: always asks the source and always refreshes the provider lists.</summary>
    Scheduled,

    /// <summary>The startup catch-up or an explicit refresh: skipped when today's catalog is already on disk unless forced.</summary>
    Manual,

    /// <summary>The startup catch-up: snapshot only, and only when today's is missing.</summary>
    Startup,
}

internal enum ForgeModelCatalogRefreshOutcome
{
    Updated,
    NotModified,
    Skipped,
    Failed,
}

internal sealed record ForgeModelCatalogRefreshResult(
    ForgeModelCatalogRefreshOutcome Outcome,
    int ProviderCount = 0,
    int ModelCount = 0,
    int ProviderLists = 0,
    string? Failure = null,
    IReadOnlyList<string>? ProviderProblems = null);

/// <summary>
/// The one place the model catalog is refreshed: fetch (conditionally, with the stored ETag), store, then refresh every
/// ready provider's own model list. The automation runner, the startup catch-up and the settings page share one instance
/// and one single-flight guard.
/// </summary>
internal sealed class ForgeModelCatalogRefreshService : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string settingsPath;
    private readonly string dataDirectory;
    private readonly Func<string?>? sourceUrlProvider;
    private volatile bool busy;
    private int active;
    private int disposed;
    private int gateDisposed;

    public ForgeModelCatalogRefreshService(
        string settingsPath,
        string dataDirectory,
        Func<string?>? sourceUrlProvider = null)
    {
        this.settingsPath = settingsPath ?? string.Empty;
        this.dataDirectory = dataDirectory ?? string.Empty;
        this.sourceUrlProvider = sourceUrlProvider;
    }

    public bool IsBusy => busy;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref active) == 0)
        {
            DisposeGate();
        }
    }

    private void DisposeGate()
    {
        if (Interlocked.Exchange(ref gateDisposed, 1) == 0)
        {
            gate.Dispose();
        }
    }

    public event Action? Changed;

    // The single-flight busy state and change event are consumed by the settings page and the workbench refresh path.

    public bool IsFromToday()
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return false;
        }

        var path = Path.Combine(dataDirectory, "model-catalog.json");
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var bytes = File.ReadAllBytes(path);
            return ModelCatalogJson.TryReadHeader(bytes, out var header, out _) &&
                   header is not null &&
                   DateOnly.FromDateTime((header.CheckedAt ?? header.FetchedAt).ToLocalTime().DateTime) ==
                   DateOnly.FromDateTime(DateTime.Now);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("model-catalog", $"reading the catalog header failed: {exception.Message}", exception);
            return false;
        }
    }

    public async Task<ForgeModelCatalogRefreshResult> RefreshAsync(
        ForgeModelCatalogRefreshMode mode,
        bool force,
        CancellationToken ct)
    {
        Interlocked.Increment(ref active);
        try
        {
            if (Volatile.Read(ref disposed) != 0 ||
                !await gate.WaitAsync(0, ct).ConfigureAwait(false))
            {
                return new ForgeModelCatalogRefreshResult(ForgeModelCatalogRefreshOutcome.Skipped);
            }

            busy = true;
            RaiseChanged();
            try
            {
                if (!force && mode is not ForgeModelCatalogRefreshMode.Scheduled && IsFromToday())
                {
                    return new ForgeModelCatalogRefreshResult(ForgeModelCatalogRefreshOutcome.Skipped);
                }

                var configuredSource = sourceUrlProvider is not null
                    ? sourceUrlProvider()
                    : ForgeSettingsStore.LoadModelCatalogSettings(settingsPath).SourceUrl;
                var source = string.IsNullOrWhiteSpace(configuredSource)
                    ? ModelCatalogFetcher.DefaultSourceUrl
                    : configuredSource.Trim();
                var catalogPath = string.IsNullOrWhiteSpace(dataDirectory)
                    ? null
                    : Path.Combine(dataDirectory, "model-catalog.json");
                byte[]? existingBytes = null;
                ModelCatalogJson.ModelCatalogHeader? header = null;
                try
                {
                    if (catalogPath is not null && File.Exists(catalogPath))
                    {
                        existingBytes = await File.ReadAllBytesAsync(catalogPath, ct).ConfigureAwait(false);
                        ModelCatalogJson.TryReadHeader(existingBytes, out header, out _);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    ForgeLog.Warn("model-catalog", $"the catalog could not be read before refresh: {exception.Message}", exception);
                    existingBytes = null;
                    header = null;
                }

                var etag = header is not null && string.Equals(header.SourceUrl, source, StringComparison.Ordinal)
                    ? header.ETag
                    : null;
                var now = DateTimeOffset.UtcNow;
                using var http = ForgeNetworkRuntime.CreateMetadataClient();
                var fetched = await ModelCatalogFetcher.FetchAsync(http, source, etag, now, ct: ct).ConfigureAwait(false);
                if (fetched.Status == ModelCatalogFetchStatus.Failed)
                {
                    return new ForgeModelCatalogRefreshResult(
                        ForgeModelCatalogRefreshOutcome.Failed,
                        Failure: fetched.Message);
                }

                var updated = fetched.Status == ModelCatalogFetchStatus.Updated;
                var providerCount = header?.ProviderCount ?? 0;
                var modelCount = header?.ModelCount ?? 0;
                if (updated && fetched.Snapshot is { } snapshot)
                {
                    if (catalogPath is not null)
                    {
                        Directory.CreateDirectory(dataDirectory);
                        AtomicFile.WriteAllBytes(catalogPath, ModelCatalogJson.Write(snapshot), cancellationToken: ct);
                    }

                    providerCount = snapshot.Providers.Count;
                    modelCount = snapshot.ModelCount;
                }
                else if (catalogPath is not null &&
                         existingBytes is not null &&
                         ModelCatalogJson.TryRead(existingBytes, out var existingSnapshot, out _) &&
                         existingSnapshot is not null)
                {
                    AtomicFile.WriteAllBytes(
                        catalogPath,
                        ModelCatalogJson.Write(existingSnapshot with { CheckedAt = now }),
                        cancellationToken: ct);
                }

                var lists = mode == ForgeModelCatalogRefreshMode.Startup
                    ? (Refreshed: 0, Problems: (IReadOnlyList<string>)Array.Empty<string>())
                    : await RefreshProviderListsAsync(ct).ConfigureAwait(false);
                return new ForgeModelCatalogRefreshResult(
                    updated ? ForgeModelCatalogRefreshOutcome.Updated : ForgeModelCatalogRefreshOutcome.NotModified,
                    providerCount,
                    modelCount,
                    lists.Refreshed,
                    ProviderProblems: lists.Problems);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("model-catalog", $"refresh failed: {exception.Message}", exception);
                return new ForgeModelCatalogRefreshResult(ForgeModelCatalogRefreshOutcome.Failed, Failure: exception.Message);
            }
            finally
            {
                busy = false;
                gate.Release();
                RaiseChanged();
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref active) == 0 && Volatile.Read(ref disposed) != 0)
            {
                DisposeGate();
            }
        }
    }

    private async Task<(int Refreshed, IReadOnlyList<string> Problems)> RefreshProviderListsAsync(CancellationToken ct)
    {
        var providers = ForgeSettingsStore.ListEditableProviders(settingsPath, dataDirectory);
        var refreshed = 0;
        List<string>? problems = null;
        for (var i = 0; i < providers.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var provider = providers[i];
            if (!IsProviderReady(provider))
            {
                continue;
            }

            try
            {
                var list = await ForgeProviderProbe.FetchModelsAsync(dataDirectory, provider, null, ct).ConfigureAwait(false);
                ForgeProviderProbe.WriteCachedModels(dataDirectory, provider.Id, list);
                refreshed++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("model-catalog", $"refreshing the model list of '{provider.Name}' failed: {exception.Message}", exception);
                (problems ??= []).Add(provider.Name + ": " + exception.Message);
            }
        }

        return (refreshed, problems ?? []);
    }

    internal static bool IsProviderReady(ForgeEditableProvider provider)
    {
        if (provider.IsAcp || string.IsNullOrWhiteSpace(provider.BaseUrl))
        {
            return false;
        }

        var preset = ProviderPresets.FindOrDefault(provider.PresetId);
        if (!preset.SupportsModelListing)
        {
            return false;
        }

        var authKind = string.IsNullOrWhiteSpace(provider.AuthKind) ? "api-key" : provider.AuthKind.Trim().ToLowerInvariant();
        if (authKind != "api-key")
        {
            return provider.HasStoredSecret;
        }

        return provider.HasStoredSecret ||
               (!string.IsNullOrWhiteSpace(provider.ApiKeyEnv) &&
                !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(provider.ApiKeyEnv)));
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("model-catalog", $"a refresh listener failed: {exception.Message}", exception);
        }
    }
}
