using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Logging;
using Forge.Core.Providers;
using Forge.IO;
using ZLogger;

namespace Forge.App.Providers;

/// <summary>
/// The cache file's header and counts, the only part of the fetched catalog that stays in memory besides the resolved
/// rows of the connected providers' models (<see cref="ModelCatalogStore"/>).
/// </summary>
internal sealed record CatalogStamp(
    string SourceUrl,
    string? ETag,
    DateTimeOffset FetchedAt,
    DateTimeOffset? CheckedAt,
    int ProviderCount,
    int ModelCount)
{
    public static CatalogStamp Empty { get; } = new(string.Empty, null, DateTimeOffset.MinValue, null, 0, 0);

    public DateTimeOffset LastCheck => CheckedAt ?? FetchedAt;

    public DateOnly? LocalDate(TimeZoneInfo zone) =>
        LastCheck == DateTimeOffset.MinValue
            ? null
            : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(LastCheck, zone).DateTime);

    public bool IsFromDay(DateOnly today, TimeZoneInfo zone) => LocalDate(zone) == today;
}

/// <summary>One connected provider's model rows: what the applied cache materializes for it.</summary>
internal sealed record ModelCatalogProviderRow(
    string PresetId,
    string ProviderId,
    string ProviderName,
    IReadOnlyList<string> Models,
    string DefaultModel);

/// <summary>
/// The fetched model catalog as the app keeps it: one small file (<c>model-catalog.json</c>) under the data root holding the
/// last snapshot, and the resolved model rows of the connected providers' models in memory.
/// </summary>
/// <remarks>
/// <para>
/// The snapshot itself is not held in memory: the file is parsed at startup / on a provider or catalog change / once in the
/// background for a model outside the applied rows, the connected providers' rows are resolved against the full snapshot
/// with <see cref="ModelCatalogView"/>, and the snapshot is dropped again. The applied rows are re-derived whenever the
/// connected providers or the snapshot change.
/// </para>
/// <para>
/// It is a cache of somebody else's published list, not configuration: it can be deleted at any time without losing a
/// user's choice, and it is replaced whole by each successful refresh. Readers take lookups synchronously; a model no
/// applied row covers answers unknown on the first call and is warmed once on the pool, after which
/// <see cref="Changed"/> tells the readers (and drops the metadata memo) to ask again.
/// </para>
/// </remarks>
internal sealed class ModelCatalogStore
{
    public const string FileName = "model-catalog.json";
    public const string CheckedFileName = "model-catalog.checked";
    private const int OnDemandLimit = 256;

    private readonly string path;
    private readonly string checkedPath;
    private readonly TimeProvider time;
    private readonly Lock gate = new();

    private volatile CatalogStamp stamp = CatalogStamp.Empty;
    private Dictionary<string, ModelCatalogModel?> appliedRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ModelCatalogModel?> onDemandRows = new(StringComparer.Ordinal);
    private readonly Queue<string> onDemandOrder = new();

    private ModelCatalogProviderRow[] providerRows = [];
    private long providerRowsVersion;
    private bool rebuildRunning;
    private bool rebuildQueued;
    private Task? rebuildTask;

    private readonly Dictionary<string, WarmRequest> warmQueue = new(StringComparer.Ordinal);
    private Task? warmTask;

    private readonly Task loaded;
    private volatile string? loadProblem;
    private volatile bool loadFinished;

    public ModelCatalogStore(string dataDirectory, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        path = System.IO.Path.Combine(dataDirectory, FileName);
        checkedPath = System.IO.Path.Combine(dataDirectory, CheckedFileName);
        this.time = time ?? TimeProvider.System;
        loaded = Task.Run(LoadFromDisk);
    }

    /// <summary>
    /// Completes when the file's header has been read (or found missing/damaged). The startup catch-up waits on it: a
    /// decision taken while the read is still running would see "no catalog" and fetch a snapshot the disk already holds.
    /// </summary>
    public Task Loaded => loaded;

    public string Path => path;

    /// <summary>Why the file on disk could not be read, or <c>null</c> (also when there simply is no file yet).</summary>
    public string? LoadProblem => loadProblem;

    /// <summary>Raised on the thread that finished the load, the refresh or a background warm-up; readers marshal it.</summary>
    public event EventHandler? Changed;

    /// <summary>The clock the "is today's catalog already here?" decision uses, and the fetch timestamp.</summary>
    public DateTimeOffset Now => time.GetUtcNow();

    /// <summary>True once the constructor's background header read has finished (found, missing or damaged).</summary>
    public bool IsLoaded => loadFinished;

    /// <summary>The cache header kept in memory; replaced whole on each load / refresh.</summary>
    internal CatalogStamp Stamp => stamp;

    /// <summary>When the cached snapshot was fetched, or <c>null</c> when there is no readable snapshot.</summary>
    public DateTimeOffset? FetchedAt => stamp.FetchedAt == DateTimeOffset.MinValue ? null : stamp.FetchedAt;

    public int ProviderCount => stamp.ProviderCount;

    public int ModelCount => stamp.ModelCount;

    /// <summary>True when the cached snapshot was fetched (or last checked) on today's local date.</summary>
    public bool IsFromToday(TimeZoneInfo zone) =>
        stamp.FetchedAt != DateTimeOffset.MinValue
        && stamp.IsFromDay(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now, zone).DateTime), zone);

    /// <summary>The local date the cached snapshot was fetched on, or <c>null</c>.</summary>
    public DateOnly? FetchedOn(TimeZoneInfo zone) =>
        stamp.FetchedAt == DateTimeOffset.MinValue ? null : stamp.LocalDate(zone);

    /// <summary>The catalog entry for one model on one provider (the same rules as <see cref="ModelCatalogView.Find"/>).</summary>
    public ModelCatalogModel? Find(string? presetId, string? providerId, string? providerName, string? modelId)
    {
        var normalized = ModelCatalogView.NormalizeModelId(modelId);
        if (normalized.Length == 0)
        {
            return null;
        }

        var key = CacheKey(presetId, providerId, providerName, normalized);
        lock (gate)
        {
            if (appliedRows.TryGetValue(key, out var applied))
            {
                return applied;
            }

            if (onDemandRows.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        QueueWarm(key, new WarmRequest(presetId, providerId, providerName, modelId ?? string.Empty));
        return null;
    }

    /// <summary>The resolved metadata for one model: the entry as <see cref="ModelMetadata"/>, or unknown.</summary>
    public ModelMetadata Lookup(string? presetId, string? providerId, string? providerName, string? modelId) =>
        Find(presetId, providerId, providerName, modelId)?.ToMetadata() ?? ModelMetadata.Unknown;

    /// <summary>The reasoning steps the catalog knows for one model, or <c>null</c>; the caller falls back to its own table.</summary>
    public IReadOnlyList<ThinkingEffort>? ReasoningStepsFor(string? presetId, string? providerId, string? providerName, string? modelId) =>
        Find(presetId, providerId, providerName, modelId)?.ReasoningSteps;

    /// <summary>
    /// Reads the file on the calling thread. Construction reads on the pool; a caller that must have the catalog before it
    /// continues (or a future synchronous startup path) uses this.
    /// </summary>
    internal void LoadNow()
    {
        LoadFromDisk();
        loaded.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Replaces the connected provider rows the applied cache materializes and rebuilds it on the pool (latest request
    /// wins). Awaiting the returned task means the rows for this provider list are in the cache; the catalog file is read
    /// once per batch, so a provider change does not need the full snapshot to stay resident.
    /// </summary>
    internal Task UpdateProvidersAsync(IReadOnlyList<ModelCatalogProviderRow> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        lock (gate)
        {
            providerRows = [.. providers];
            providerRowsVersion++;
            rebuildQueued = true;
            if (!rebuildRunning)
            {
                rebuildRunning = true;
                rebuildTask = Task.Run(RunRebuildLoop);
            }

            return rebuildTask!;
        }
    }

    /// <summary>
    /// Stores a freshly fetched snapshot: the file first, then the live rows, so a failed write leaves the app resolving
    /// against what it already had instead of a catalog that is not on disk.
    /// </summary>
    public void Apply(ModelCatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        AtomicFile.Write(path, stream => ModelCatalogJson.Write(stream, snapshot));
        ClearChecked();
        ModelCatalogProviderRow[] rows;
        long version;
        lock (gate)
        {
            rows = providerRows;
            version = providerRowsVersion;
        }

        var built = BuildRows(snapshot, rows);
        lock (gate)
        {
            stamp = new CatalogStamp(
                snapshot.SourceUrl,
                snapshot.ETag,
                snapshot.FetchedAt,
                snapshot.CheckedAt,
                snapshot.Providers.Count,
                snapshot.ModelCount);
            if (version == providerRowsVersion)
            {
                appliedRows = built;
                onDemandRows.Clear();
                onDemandOrder.Clear();
            }
            else
            {
                rebuildQueued = true;
                if (!rebuildRunning)
                {
                    rebuildRunning = true;
                    rebuildTask = Task.Run(RunRebuildLoop);
                }
            }
        }

        loadProblem = null;
        loadFinished = true;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Records that the source answered "not modified" at <paramref name="now"/>: the model data is untouched and only the
    /// check stamp is written (a sidecar file, so the snapshot file is not rewritten for one field).
    /// </summary>
    internal void MarkChecked(DateTimeOffset now)
    {
        stamp = stamp with { CheckedAt = now };
        AtomicFile.Write(checkedPath, stream =>
        {
            var bytes = Encoding.UTF8.GetBytes(now.ToString("O", CultureInfo.InvariantCulture));
            stream.Write(bytes);
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void LoadFromDisk()
    {
        try
        {
            if (File.Exists(path))
            {
                var payload = File.ReadAllBytes(path);
                if (ModelCatalogJson.TryReadHeader(payload, out var header, out var error) && header is not null)
                {
                    stamp = new CatalogStamp(
                        header.SourceUrl,
                        header.ETag,
                        header.FetchedAt,
                        ReadCheckedAt() ?? header.CheckedAt,
                        header.ProviderCount,
                        header.ModelCount);
                    loadProblem = null;
                }
                else
                {
                    // A damaged cache is not worth a startup failure: the next refresh replaces it whole.
                    loadProblem = error;
                    AppLogs.ModelCatalog.ZLogWarning($"{error}");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            loadProblem = exception.Message;
            AppLogs.ModelCatalog.ZLogWarning($"read failed: {exception.Message}");
        }
        finally
        {
            loadFinished = true;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private DateTimeOffset? ReadCheckedAt()
    {
        try
        {
            if (!File.Exists(checkedPath))
            {
                return null;
            }

            return DateTimeOffset.TryParse(
                File.ReadAllText(checkedPath),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var value)
                ? value
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.ModelCatalog.ZLogWarning($"checkedAt read failed: {exception.Message}");
            return null;
        }
    }

    private void ClearChecked()
    {
        try
        {
            if (File.Exists(checkedPath))
            {
                File.Delete(checkedPath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.ModelCatalog.ZLogWarning($"checkedAt clear failed: {exception.Message}");
        }
    }

    private void RunRebuildLoop()
    {
        while (true)
        {
            ModelCatalogProviderRow[] rows;
            long version;
            lock (gate)
            {
                if (!rebuildQueued)
                {
                    rebuildRunning = false;
                    rebuildTask = null;
                    return;
                }

                rebuildQueued = false;
                rows = providerRows;
                version = providerRowsVersion;
            }

            var snapshot = ReadSnapshot();
            if (snapshot is null)
            {
                lock (gate)
                {
                    if (version == providerRowsVersion)
                    {
                        appliedRows = new Dictionary<string, ModelCatalogModel?>(StringComparer.Ordinal);
                        onDemandRows.Clear();
                        onDemandOrder.Clear();
                    }
                    else
                    {
                        rebuildQueued = true;
                    }
                }

                Changed?.Invoke(this, EventArgs.Empty);
                continue;
            }

            var built = BuildRows(snapshot, rows);
            lock (gate)
            {
                stamp = new CatalogStamp(
                    snapshot.SourceUrl,
                    snapshot.ETag,
                    snapshot.FetchedAt,
                    stamp.CheckedAt,
                    snapshot.Providers.Count,
                    snapshot.ModelCount);
                if (version == providerRowsVersion)
                {
                    appliedRows = built;
                    onDemandRows.Clear();
                    onDemandOrder.Clear();
                }
                else
                {
                    rebuildQueued = true;
                }
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private ModelCatalogSnapshot? ReadSnapshot()
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var payload = File.ReadAllBytes(path);
            if (ModelCatalogJson.TryRead(payload, out var snapshot, out var error) && snapshot is not null)
            {
                return snapshot;
            }

            AppLogs.ModelCatalog.ZLogWarning($"{error}");
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLogs.ModelCatalog.ZLogWarning($"catalog read failed: {exception.Message}");
            return null;
        }
    }

    private static Dictionary<string, ModelCatalogModel?> BuildRows(
        ModelCatalogSnapshot snapshot,
        ModelCatalogProviderRow[] providers)
    {
        var view = ModelCatalogView.Create(snapshot);
        var rows = new Dictionary<string, ModelCatalogModel?>(StringComparer.Ordinal);
        foreach (var provider in providers)
        {
            var ids = new HashSet<string>(provider.Models, StringComparer.Ordinal);
            if (provider.DefaultModel.Length > 0)
            {
                ids.Add(provider.DefaultModel);
            }

            foreach (var modelId in ids)
            {
                var normalized = ModelCatalogView.NormalizeModelId(modelId);
                if (normalized.Length == 0)
                {
                    continue;
                }

                rows[CacheKey(provider.PresetId, provider.ProviderId, provider.ProviderName, normalized)] =
                    view.Find(provider.PresetId, provider.ProviderId, provider.ProviderName, modelId);
                var globalKey = CacheKey(null, null, null, normalized);
                if (!rows.ContainsKey(globalKey))
                {
                    rows[globalKey] = view.Find(null, null, null, modelId);
                }
            }
        }

        return rows;
    }

    private static string CacheKey(string? presetId, string? providerId, string? providerName, string normalized)
    {
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            return "p\u001f" + providerId + "\u001f" + normalized;
        }

        if (presetId is null && providerName is null)
        {
            return "g\u001f" + normalized;
        }

        return "o\u001f" + (presetId ?? string.Empty) + "\u001f" + (providerName ?? string.Empty) + "\u001f" + normalized;
    }

    private void QueueWarm(string key, WarmRequest request)
    {
        lock (gate)
        {
            if (appliedRows.ContainsKey(key) || onDemandRows.ContainsKey(key) || warmQueue.ContainsKey(key))
            {
                return;
            }

            warmQueue[key] = request;
            if (warmTask is null || warmTask.IsCompleted)
            {
                warmTask = Task.Run(RunWarmLoopAsync);
            }
        }
    }

    private async Task RunWarmLoopAsync()
    {
        while (true)
        {
            KeyValuePair<string, WarmRequest>[] batch;
            lock (gate)
            {
                if (warmQueue.Count == 0)
                {
                    warmTask = null;
                    return;
                }

                batch = [.. warmQueue];
                warmQueue.Clear();
            }

            // Let the task hop off the caller's thread: the file read and the full snapshot parse belong on the pool.
            await Task.Yield();
            var snapshot = ReadSnapshot();
            if (snapshot is null)
            {
                lock (gate)
                {
                    foreach (var (key, _) in batch)
                    {
                        if (!appliedRows.ContainsKey(key))
                        {
                            AddOnDemandLocked(key, null);
                        }
                    }
                }

                Changed?.Invoke(this, EventArgs.Empty);
                continue;
            }

            var view = ModelCatalogView.Create(snapshot);
            foreach (var (key, request) in batch)
            {
                var found = view.Find(request.PresetId, request.ProviderId, request.ProviderName, request.ModelId);
                lock (gate)
                {
                    if (!appliedRows.ContainsKey(key))
                    {
                        AddOnDemandLocked(key, found);
                    }
                }
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void AddOnDemandLocked(string key, ModelCatalogModel? value)
    {
        if (!onDemandRows.ContainsKey(key))
        {
            if (onDemandRows.Count >= OnDemandLimit)
            {
                while (onDemandOrder.Count > 0)
                {
                    var oldest = onDemandOrder.Dequeue();
                    if (onDemandRows.Remove(oldest))
                    {
                        break;
                    }
                }
            }

            onDemandOrder.Enqueue(key);
        }

        onDemandRows[key] = value;
    }

    private readonly record struct WarmRequest(string? PresetId, string? ProviderId, string? ProviderName, string ModelId);
}
