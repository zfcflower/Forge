using Forge.Abstractions;
using Forge.App.Providers;
using Forge.Core.Providers;
using System.Net;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The model catalog cache keeps only the connected providers' applied rows in memory, not the whole snapshot
/// (forge-app-settings「模型元数据」/「目录源」): provider changes rebuild the rows, a model no row covers is warmed once in the
/// background against the stored snapshot, and a 304 check is recorded on the sidecar without touching the model data.
/// </summary>
public sealed class ModelCatalogStoreTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private readonly string directory = TempDirectories.Create("forge-catalog-store-");

    public void Dispose() => TempDirectories.Delete(directory);

    private static Task NextChanged(ModelCatalogStore store)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, EventArgs e)
        {
            store.Changed -= OnChanged;
            completion.TrySetResult();
        }

        store.Changed += OnChanged;
        return completion.Task;
    }

    private async Task<ModelCatalogStore> StoreWithAsync(ModelCatalogSnapshot snapshot, TimeProvider? time = null)
    {
        Directory.CreateDirectory(directory);
        var store = new ModelCatalogStore(directory, time);
        await store.Loaded;
        store.Apply(snapshot);
        return store;
    }

    [Fact]
    public async Task Applied_rows_follow_the_connected_providers_and_an_unlisted_model_warms_from_the_snapshot()
    {
        var store = await StoreWithAsync(ProviderCatalogFixture.Snapshot(
            ("openrouter", "z-ai/glm-5.3", 943_718),
            ("opencode", "glm-5.3", 131_072)));
        await store.UpdateProvidersAsync(
        [
            new ModelCatalogProviderRow("custom", "opencode", "OPENCODE", ["glm-5.3"], "glm-5.3"),
            new ModelCatalogProviderRow("custom", "my-proxy", "My Proxy", ["glm-5.3"], "glm-5.3"),
            new ModelCatalogProviderRow("openrouter", "ping", "Ping", ["glm-5.3"], "glm-5.3"),
        ]);

        // Applied rows answer synchronously with the view's rules: the provider's own name opens its drawer, a name no
        // catalog provider carries falls back to the global priority (opencode over openrouter), and a known preset wins.
        Assert.Equal(131_072, store.Lookup("custom", "opencode", "OPENCODE", "glm-5.3").MaxOutputTokens);
        Assert.Equal(131_072, store.Lookup("custom", "my-proxy", "My Proxy", "glm-5.3").MaxOutputTokens);
        Assert.Equal(943_718, store.Lookup("openrouter", "ping", "Ping", "glm-5.3").MaxOutputTokens);
        Assert.Equal(131_072, store.Lookup(null, null, null, "glm-5.3").MaxOutputTokens);

        // A provider whose configured models no longer include the id is not in the applied cache: the first lookup
        // answers unknown and queues a background warm against the stored snapshot; Changed reports the row arrived.
        await store.UpdateProvidersAsync(
            [new ModelCatalogProviderRow("custom", "opencode", "OPENCODE", ["other"], "other")]);
        var changed = NextChanged(store);
        Assert.Equal(ModelMetadata.Unknown, store.Lookup("custom", "opencode", "OPENCODE", "glm-5.3"));
        await changed.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(131_072, store.Lookup("custom", "opencode", "OPENCODE", "glm-5.3").MaxOutputTokens);
    }

    [Fact]
    public async Task Mark_checked_records_the_check_on_the_side_without_rewriting_the_model_data()
    {
        Directory.CreateDirectory(directory);
        var clock = new ManualTimeProvider(TimeSpan.FromHours(1), origin: At.AddDays(1));
        var store = await StoreWithAsync(ProviderCatalogFixture.Snapshot(("opencode", "glm-5.3", 131_072)) with { FetchedAt = At }, clock);
        var before = await File.ReadAllBytesAsync(store.Path, TestContext.Current.CancellationToken);
        Assert.False(store.IsFromToday(TimeZoneInfo.Utc));

        var changed = NextChanged(store);
        store.MarkChecked(clock.GetUtcNow());
        await changed;

        Assert.Equal(before, await File.ReadAllBytesAsync(store.Path, TestContext.Current.CancellationToken));
        Assert.Equal(clock.GetUtcNow(), store.Stamp.CheckedAt);
        Assert.True(store.IsFromToday(TimeZoneInfo.Utc));
        Assert.Equal(At, store.FetchedAt);
        Assert.True(File.Exists(Path.Combine(directory, ModelCatalogStore.CheckedFileName)));

        // A fresh store reads the checkedAt sidecar back and still calls the snapshot today's.
        var reloaded = new ModelCatalogStore(directory, clock);
        await reloaded.Loaded;
        Assert.Equal(store.Stamp.CheckedAt, reloaded.Stamp.CheckedAt);
        Assert.True(reloaded.IsFromToday(TimeZoneInfo.Utc));
        Assert.Equal(At, reloaded.FetchedAt);

        // A new snapshot drops the sidecar: the check belongs to the data it was taken on.
        reloaded.Apply(ProviderCatalogFixture.Snapshot(("opencode", "glm-5.3", 131_072)) with { FetchedAt = clock.GetUtcNow() });
        Assert.False(File.Exists(Path.Combine(directory, ModelCatalogStore.CheckedFileName)));
        Assert.Null(reloaded.Stamp.CheckedAt);
    }

    [Fact]
    public async Task A_304_refresh_records_checked_at_on_the_side_and_leaves_the_model_file_untouched()
    {
        Directory.CreateDirectory(directory);
        var snapshot = ProviderCatalogFixture.Snapshot(("opencode", "glm-5.3", 131_072)) with
        {
            SourceUrl = ModelCatalogFetcher.DefaultSourceUrl,
            ETag = "\"v1\"",
            FetchedAt = At,
        };
        var catalogPath = Path.Combine(directory, ModelCatalogStore.FileName);
        await File.WriteAllBytesAsync(catalogPath, ModelCatalogJson.Write(snapshot), TestContext.Current.CancellationToken);
        var before = await File.ReadAllBytesAsync(catalogPath, TestContext.Current.CancellationToken);
        var clock = new ManualTimeProvider(TimeSpan.FromHours(1), origin: At.AddDays(1));
        using var http = new HttpClient(new NotModifiedHandler());
        var services = new ProviderServices(Path.Combine(directory, "settings.json"), directory, http, clock);
        await services.ModelCatalog.Loaded;
        using var refresh = new ModelCatalogRefreshService(services, http, clock);

        var result = await refresh.RefreshAsync(ModelCatalogRefreshMode.Scheduled, TestContext.Current.CancellationToken);

        Assert.Equal(ModelCatalogRefreshOutcome.NotModified, result.Outcome);
        Assert.Equal((1, 1), (result.ProviderCount, result.ModelCount));
        Assert.Equal(before, await File.ReadAllBytesAsync(catalogPath, TestContext.Current.CancellationToken));
        Assert.True(File.Exists(Path.Combine(directory, ModelCatalogStore.CheckedFileName)));
        Assert.Equal(clock.GetUtcNow(), services.ModelCatalog.Stamp.CheckedAt);
        Assert.True(refresh.IsFromToday);
    }

    private sealed class NotModifiedHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var conditional = request.Headers.IfNoneMatch.Count > 0;
            var response = new HttpResponseMessage(conditional ? HttpStatusCode.NotModified : HttpStatusCode.OK)
            {
                Content = conditional ? null : new StringContent("{}"),
            };
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task A_damaged_cache_degrades_to_unknown_without_throwing_or_retrying()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, ModelCatalogStore.FileName), "{ not json", TestContext.Current.CancellationToken);
        var store = new ModelCatalogStore(directory);
        await store.Loaded;

        Assert.NotNull(store.LoadProblem);
        Assert.Null(store.FetchedAt);
        Assert.Equal(0, store.ProviderCount);

        var changed = NextChanged(store);
        Assert.Equal(ModelMetadata.Unknown, store.Lookup(null, null, null, "glm-5.3"));
        await changed.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(ModelMetadata.Unknown, store.Lookup(null, null, null, "glm-5.3"));
    }

    [Fact]
    public void The_header_read_matches_the_full_snapshot_counts_and_fields()
    {
        var snapshot = ProviderCatalogFixture.Snapshot(("a", "m1", 1), ("a", "m2", 2), ("b", "m3", 3)) with { CheckedAt = At };
        var bytes = ModelCatalogJson.Write(snapshot);

        Assert.True(ModelCatalogJson.TryReadHeader(bytes, out var header, out var error), error);

        Assert.Equal(
            (snapshot.SourceUrl, snapshot.ETag, snapshot.FetchedAt, snapshot.CheckedAt),
            (header!.SourceUrl, header.ETag, header.FetchedAt, header.CheckedAt));
        Assert.Equal((snapshot.Providers.Count, snapshot.ModelCount), (header.ProviderCount, header.ModelCount));
    }
}
