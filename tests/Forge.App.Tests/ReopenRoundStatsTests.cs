using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Reopening a session must show the same per-turn numbers the live session showed and leave the composer where the user left
/// it. The turn's clock, stream time, model and reasoning step live in <c>turn_metrics</c>, and the chip's persisted
/// selection lives on the session row (v27): a model switched and closed without sending anything has no turn to recover it
/// from, so the selection is written as it changes and the reopen reads it back before falling back to the last turn.
/// </summary>
public sealed class ReopenRoundStatsTests : IDisposable
{
    private static readonly DateTimeOffset At0 = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private readonly string directory = TempDirectories.Create("forge-reopen-stats-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_reopened_round_shows_the_elapsed_time_the_stream_time_and_the_model_it_recorded()
    {
        await using var store = await OpenStoreAsync();
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        await store.AppendAsync(root.Id, ChatMessage.User("first question"), null, CancellationToken.None);
        var lastSeq = await store.AppendAsync(
            root.Id,
            ChatMessage.Assistant("first answer"),
            new TokenUsage(1_000, 1_200),
            CancellationToken.None);

        await using var metrics = new SqliteTurnMetricsStore(directory);
        await metrics.WriteAsync(
            new TurnMetric(
                root.Id,
                1,
                At0,
                At0.AddSeconds(96.2),
                TurnMetricStatus.Completed,
                Provider: "probe",
                Model: "glm-5.3",
                ToolCalls: 3,
                StreamElapsed: TimeSpan.FromSeconds(12),
                Effort: ThinkingEffort.High,
                LastSeq: lastSeq),
            CancellationToken.None);

        var session = Reopen(root, store, metrics);
        await session.LoadHistoryAsync(CancellationToken.None);

        var divider = Assert.Single(session.Transcript.FlatRows().OfType<TurnDividerViewModel>());
        Assert.Equal(TimeSpan.FromSeconds(96.2), divider.Card.Elapsed);
        Assert.Equal(ThinkingEffort.High, divider.Card.Effort);
        Assert.Equal("probe/glm-5.3:high", divider.Card.DividerModelText);
        Assert.Contains(TurnDividerText.FormatRate(100d), divider.Line, StringComparison.Ordinal);
        Assert.DoesNotContain("probe/glm-5.3:high", divider.Line, StringComparison.Ordinal);
        Assert.DoesNotContain("probe/glm-5.3:high", divider.Tooltip, StringComparison.Ordinal);
        var meta = Assert.IsType<TurnMetaViewModel>(session.Transcript.Rounds[0].Rows[1]);
        Assert.Contains(TextFormat.Duration(TimeSpan.FromSeconds(96.2)), meta.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reopened_session_without_a_persisted_model_falls_back_to_the_last_turn()
    {
        await using var store = await OpenStoreAsync();
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        await store.AppendAsync(root.Id, ChatMessage.User("first question"), null, CancellationToken.None);
        await store.AppendAsync(root.Id, ChatMessage.Assistant("first answer"), null, CancellationToken.None);

        await using var metrics = new SqliteTurnMetricsStore(directory);
        await metrics.WriteAsync(
            new TurnMetric(root.Id, 1, At0, At0.AddSeconds(10), TurnMetricStatus.Completed, "probe", "model-a"),
            CancellationToken.None);
        await metrics.WriteAsync(
            new TurnMetric(
                root.Id,
                2,
                At0.AddMinutes(1),
                At0.AddMinutes(1).AddSeconds(10),
                TurnMetricStatus.Completed,
                "probe",
                "glm-5.3",
                Effort: ThinkingEffort.High),
            CancellationToken.None);

        var session = Reopen(root, store, metrics);
        Assert.Equal("model-a", session.Composer.Model);

        await session.LoadHistoryAsync(CancellationToken.None);

        Assert.Equal("glm-5.3", session.Composer.Model);
        Assert.Equal("probe", session.Composer.ProviderId);
        Assert.Equal(ThinkingEffort.High, session.Composer.Effort);
    }

    [Fact]
    public async Task A_model_and_step_picked_after_the_last_turn_survive_the_reopen_on_the_session_row()
    {
        await using var store = await OpenStoreAsync();
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        await store.AppendAsync(root.Id, ChatMessage.User("first question"), null, CancellationToken.None);
        await store.AppendAsync(root.Id, ChatMessage.Assistant("first answer"), null, CancellationToken.None);

        await using var metrics = new SqliteTurnMetricsStore(directory);
        await metrics.WriteAsync(
            new TurnMetric(root.Id, 1, At0, At0.AddSeconds(10), TurnMetricStatus.Completed, "probe", "model-a"),
            CancellationToken.None);

        var first = Reopen(root, store, metrics, store);
        await first.LoadHistoryAsync(CancellationToken.None);
        Assert.Equal("model-a", first.Composer.Model);

        first.Composer.Model = "glm-5.3";
        first.Composer.Effort = ThinkingEffort.High;
        await first.ComposerSelectionSaved;
        first.Dispose();

        var persisted = await store.GetSessionAsync(root.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal("glm-5.3", persisted!.Model?.Model);
        Assert.Equal("probe", persisted.Model?.ProviderId);
        Assert.Equal(ThinkingEffort.High, persisted.Model?.Thinking);

        var reopened = Reopen(persisted, store, metrics, store);
        await reopened.LoadHistoryAsync(CancellationToken.None);

        Assert.Equal("glm-5.3", reopened.Composer.Model);
        Assert.Equal("probe", reopened.Composer.ProviderId);
        Assert.Equal(ThinkingEffort.High, reopened.Composer.Effort);
    }

    [Fact]
    public async Task A_model_picked_in_the_picker_is_written_to_the_session_row()
    {
        await using var store = await OpenStoreAsync();
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        await store.AppendAsync(root.Id, ChatMessage.User("question"), null, CancellationToken.None);
        await store.AppendAsync(root.Id, ChatMessage.Assistant("answer"), null, CancellationToken.None);

        await using var metrics = new SqliteTurnMetricsStore(directory);
        await metrics.WriteAsync(
            new TurnMetric(root.Id, 1, At0, At0.AddSeconds(10), TurnMetricStatus.Completed, "probe", "model-a"),
            CancellationToken.None);

        var session = Reopen(root, store, metrics, store);
        await session.LoadHistoryAsync(CancellationToken.None);

        var row = Assert.Single(session.Composer.Models.OfType<ComposerModelOption>(), option => option.Name == "glm-5.3");
        row.SelectCommand.Execute(row);
        await session.ComposerSelectionSaved;

        var stored = await store.GetSessionAsync(root.Id, CancellationToken.None);
        Assert.Equal("glm-5.3", stored?.Model?.Model);
        Assert.Equal("probe", stored?.Model?.ProviderId);
    }

    [Fact]
    public async Task An_older_page_of_history_is_seeded_from_the_same_metrics_table()
    {
        await using var store = await OpenStoreAsync();
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        long? turnOneLastSeq = null;
        for (var turn = 1; turn <= 51; turn++)
        {
            await store.AppendAsync(root.Id, ChatMessage.User($"question {turn}"), null, CancellationToken.None);
            var seq = await store.AppendAsync(root.Id, ChatMessage.Assistant($"answer {turn}"), null, CancellationToken.None);
            if (turn == 1)
            {
                turnOneLastSeq = seq;
            }
        }

        await using var metrics = new SqliteTurnMetricsStore(directory);
        await metrics.WriteAsync(
            new TurnMetric(root.Id, 1, At0, At0.AddSeconds(30), TurnMetricStatus.Completed, "probe", "model-b", LastSeq: turnOneLastSeq),
            CancellationToken.None);

        var session = Reopen(root, store, metrics);
        await session.LoadHistoryAsync(CancellationToken.None);
        Assert.True(session.HasOlderHistory);
        Assert.DoesNotContain(session.Transcript.FlatRows().OfType<TurnDividerViewModel>(), divider => divider.Card.Round == 1);

        await session.LoadOlderHistoryAsync(CancellationToken.None);

        var first = Assert.Single(
            session.Transcript.FlatRows().OfType<TurnDividerViewModel>(),
            divider => divider.Card.Round == 1);
        Assert.Equal(TimeSpan.FromSeconds(30), first.Card.Elapsed);
        Assert.Equal("probe/model-b", first.Card.DividerModelText);
    }

    private Task<SqliteSessionStore> OpenStoreAsync()
    {
        Directory.CreateDirectory(directory);
        return Task.FromResult(TempDirectories.Sessions(directory));
    }

    private ProviderServices Providers()
    {
        var providers = new ProviderServices(Path.Combine(directory, "settings.json"), directory, http);
        providers.Store.Save(
            [
                new ProviderDefinition
                {
                    Id = "probe",
                    PresetId = "custom",
                    DisplayName = "Probe",
                    Protocol = ProviderProtocol.OpenAiCompatible,
                    BaseUrl = "https://example.invalid",
                    CredentialKind = ProviderCredentialKind.ApiKey,
                    Models = ["model-a", "glm-5.3"],
                    DefaultModel = "model-a",
                    Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
                },
            ],
            "probe",
            ContextWindowDefault.Empty,
            providers.Catalog.ModelCatalogSourceUrl);
        providers.Reload();
        Assert.True(providers.Catalog.IsConfigured);
        return providers;
    }

    private SessionWorkspaceViewModel Reopen(
        SessionInfo info,
        SqliteSessionStore store,
        ITurnMetricsStore metrics,
        ISessionCatalog? catalog = null) =>
        new(
            info,
            runtime: null,
            checkpoints: null,
            store,
            Providers(),
            composerPreferences: new ComposerPreferences(),
            instrumentSources: new MetricsSources(metrics),
            catalog: catalog);

    private sealed class MetricsSources(ITurnMetricsStore metrics) : ISessionInstrumentSources
    {
        private readonly EmptySessionInstrumentSources empty = EmptySessionInstrumentSources.Instance;

        public bool McpFailed() => empty.McpFailed();

        public event Action? McpStateChanged
        {
            add { }
            remove { }
        }

        public ModelMetadata ModelMetadata(string modelId, string? providerId = null) => empty.ModelMetadata(modelId, providerId);

        public string? PromptCacheTtl(string? providerId) => empty.PromptCacheTtl(providerId);

        public Task<SessionTurnHistory> TurnHistoryAsync(string sessionId, CancellationToken ct, int? maxTurnExclusive = null) =>
            empty.TurnHistoryAsync(sessionId, ct, maxTurnExclusive);

        public TurnMetricsRecorder? TurnMetricsRecorder => null;

        public ITurnMetricsStore? TurnMetrics => metrics;
    }
}
