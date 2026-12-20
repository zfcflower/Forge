using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Prompts;
using Forge.App.Providers;
using Forge.App.Settings;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The agents settings page's compaction block and the manual compaction controls: the settings view model writes the
/// compaction section and the hidden compaction agent's model entry through their stores, validates typed values, and the
/// tab's Stop button cancels a manual compaction while the next queued turn still runs.
/// </summary>
[Collection("forge-app-ui")]
public sealed class CompactionSettingsUiTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-compaction-ui-");
    private readonly HttpClient http = new();

    private string SettingsPath => Path.Combine(directory, "settings.json");

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task Compaction_settings_vm_commits_text_saves_flags_and_reports_invalid_input() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            SettingsPath,
            """
            {
              "compaction": {
                "auto": false,
                "background": true,
                "keep": { "tokens": 8192 },
                "buffer": "12.5%",
                "idle_compaction": true,
                "compaction_jobs": false
              },
              "custom": { "keep": 1 }
            }
            """);
        var providers = CreateProviders();
        var agentDefaults = new AgentDefaultsStore(SettingsPath);
        var compactionStore = new CompactionSettingsStore(SettingsPath);
        using var defaults = CreateDefaults(providers, agentDefaults, compactionStore);
        defaults.Reload();

        Assert.False(defaults.CompactionAuto);
        Assert.True(defaults.CompactionBackground);
        Assert.True(defaults.CompactionIdleCompaction);
        Assert.False(defaults.CompactionJobs);
        Assert.Equal("8192", defaults.CompactionKeepTokensText);
        Assert.Equal("12.5%", defaults.CompactionBufferText);

        defaults.CompactionAuto = true;
        defaults.CompactionBackground = false;
        defaults.CompactionIdleCompaction = false;
        defaults.CompactionJobs = true;
        Assert.Null(defaults.CompactionProblem);
        Assert.Equal(
            new CompactionSettings(true, false, 8192, new CompactionBuffer { Percent = 12.5 }, false, true),
            new CompactionSettingsStore(SettingsPath).Current);

        defaults.CompactionKeepTokensText = "-1";
        Assert.False(await defaults.CommitCompactionAsync());
        Assert.Equal(CompactionStrings.CompactionSettingsKeepTokensInvalid, defaults.CompactionProblem);
        Assert.Equal(8192, new CompactionSettingsStore(SettingsPath).Current.KeepTokens);

        defaults.CompactionKeepTokensText = "2048";
        defaults.CompactionBufferText = "100%";
        Assert.False(await defaults.CommitCompactionAsync());
        Assert.Equal(CompactionStrings.CompactionSettingsBufferInvalid, defaults.CompactionProblem);
        Assert.Equal(12.5, new CompactionSettingsStore(SettingsPath).Current.Buffer?.Percent);

        defaults.CompactionBufferText = "24000";
        Assert.True(await defaults.CommitCompactionAsync());
        Assert.Null(defaults.CompactionProblem);
        var committed = new CompactionSettingsStore(SettingsPath).Current;
        Assert.Equal(2048, committed.KeepTokens);
        Assert.Equal(new CompactionBuffer { Tokens = 24000 }, committed.Buffer);
        Assert.Equal("24000", defaults.CompactionBufferText);
        using (var document = JsonDocument.Parse(File.ReadAllText(SettingsPath)))
        {
            Assert.Equal(1, document.RootElement.GetProperty("custom").GetProperty("keep").GetInt32());
            Assert.True(document.RootElement.TryGetProperty("providers", out _));
            var compaction = document.RootElement.GetProperty("compaction");
            Assert.False(compaction.GetProperty("idle_compaction").GetBoolean());
            Assert.True(compaction.GetProperty("compaction_jobs").GetBoolean());
        }

        defaults.CompactionBufferText = string.Empty;
        Assert.True(await defaults.CommitCompactionAsync());
        Assert.Null(new CompactionSettingsStore(SettingsPath).Current.Buffer);
    });

    [Fact]
    public Task Compaction_summary_model_picker_writes_the_hidden_agent_entry_and_clear_removes_it() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var providers = CreateProviders();
        var agentDefaults = new AgentDefaultsStore(SettingsPath);
        using var defaults = CreateDefaults(providers, agentDefaults, new CompactionSettingsStore(SettingsPath));
        defaults.Reload();
        var row = defaults.CompactionModelRow;

        Assert.Equal(AgentIds.Compaction, row.AgentId);
        Assert.False(row.IsSet);
        Assert.Equal(CompactionStrings.CompactionSettingsSummaryModelInherit, row.Picker.ModelLabel);
        Assert.Null(agentDefaults.ResolveCompaction(providers.Catalog));

        var saved = WaitSaved(agentDefaults, AgentIds.Compaction);
        row.Picker.ModelSearch = "gpt-5";
        var option = row.Picker.Models.OfType<ComposerModelOption>().Single(candidate => candidate.Name == "gpt-5");
        option.SelectCommand.Execute(option);
        Assert.Equal(new AgentDefault("probe", "gpt-5", ThinkingEffort.Off), await saved);
        Assert.True(row.IsSet);
        Assert.Equal("gpt-5", row.Picker.ModelLabel);
        Assert.Equal("gpt-5", agentDefaults.ResolveCompaction(providers.Catalog)?.Model);

        var cleared = WaitSaved(agentDefaults, AgentIds.Compaction);
        row.ClearCommand.Execute(null);
        Assert.Null(await cleared);
        Assert.False(row.IsSet);
        Assert.Equal(CompactionStrings.CompactionSettingsSummaryModelInherit, row.Picker.ModelLabel);
        Assert.Null(agentDefaults.ResolveCompaction(providers.Catalog));
        using var document = JsonDocument.Parse(File.ReadAllText(SettingsPath));
        Assert.False(document.RootElement.TryGetProperty("agents", out _));
    });

    [Fact]
    public Task Stop_cancels_manual_compaction_and_the_queued_next_turn_still_runs() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var store = TempDirectories.Sessions(directory);
        var root = await store.CreateSessionAsync(directory, "cancel compaction", ct);
        await store.AppendAsync(root.Id, ChatMessage.User("question"), null, ct);
        await store.AppendAsync(root.Id, ChatMessage.Assistant("answer"), null, ct);
        var provider = new BlockingCompactionProvider();
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        using var tab = new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store,
            new ProviderServices(SettingsPath, directory, http))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
        var turnCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.TurnCompleted += _ => turnCompleted.TrySetResult();
        try
        {
            var compacting = tab.CompactNowAsync();
            await provider.CompactionEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(tab.IsCompacting);
            Assert.True(tab.CanStop);
            Assert.True(tab.CancelCommand.CanExecute(null));
            Assert.False(tab.IsAutomationIdle);
            Assert.True(tab.TryQueueMessage("after cancel"));
            Assert.Single(tab.Queued);
            Assert.False(tab.IsRunning);

            tab.CancelCommand.Execute(null);
            await provider.CompactionCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await compacting.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await turnCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            for (var pass = 0; pass < 3; pass++)
            {
                Dispatcher.UIThread.RunJobs();
            }

            Assert.False(tab.IsCompacting);
            Assert.False(tab.CanStop);
            Assert.Empty(tab.Queued);
            Assert.False(tab.IsRunning);
            Assert.Equal(1, provider.MainCalls);
            var failed = Assert.Single(tab.Transcript.FlatRows().OfType<CompactionItemViewModel>());
            Assert.True(failed.Content.IsError);
            Assert.Equal(CompactionStrings.InterruptedMessage(), failed.Content.Summary);
            var record = Assert.Single(await store.GetCompactionsAsync(root.Id, ct));
            Assert.Equal(CompactionStatus.Failed, record.Status);
            Assert.Equal("compaction.interrupted", record.ErrorType);
            Assert.Equal("Compaction was interrupted", record.Error);
        }
        finally
        {
            provider.ReleaseCompaction();
            tab.Dispose();
            runtime.Dispose();
        }
    });

    private ProviderServices CreateProviders()
    {
        var providers = new ProviderServices(SettingsPath, directory, http);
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
                    Models = ["alpha", "gpt-5"],
                    DefaultModel = "alpha",
                    Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
                },
            ],
            "probe",
            ContextWindowDefault.Empty,
            providers.Catalog.ModelCatalogSourceUrl);
        providers.Reload();
        return providers;
    }

    private ModelDefaultsSettingsViewModel CreateDefaults(
        ProviderServices providers,
        AgentDefaultsStore agentDefaults,
        CompactionSettingsStore compactionSettings) => new(
        providers,
        agentDefaults,
        new PromptTemplateService(Path.Combine(directory, "user")),
        preferences: new AppPreferences(),
        composerPreferences: new ComposerPreferences(Path.Combine(directory, "composer.json")),
        compactionSettings: compactionSettings);

    private static Task<AgentDefault?> WaitSaved(AgentDefaultsStore store, string agentId)
    {
        var saved = new TaskCompletionSource<AgentDefault?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, EventArgs e) => saved.TrySetResult(store.Get(agentId));
        store.Changed += OnChanged;
        _ = saved.Task.ContinueWith(_ => store.Changed -= OnChanged, TaskScheduler.Default);
        return saved.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class BlockingCompactionProvider : IChatProvider
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int mainCalls;

        public string Id => "blocking-compaction";

        public TaskCompletionSource CompactionEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CompactionCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MainCalls => Volatile.Read(ref mainCalls);

        public void ReleaseCompaction() => release.TrySetResult();

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (IsCompactionRequest(request))
            {
                CompactionEntered.TrySetResult();
                try
                {
                    await release.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    CompactionCancelled.TrySetResult();
                    throw;
                }

                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("## Objective\n- blocked summary")]),
                    new TokenUsage(20, 5),
                    StopReason.EndTurn);
                yield break;
            }

            Interlocked.Increment(ref mainCalls);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("after cancel answer")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private static bool IsCompactionRequest(ChatRequest request) =>
        request.Messages.Any(static message => message.Role == MessageRole.User
            && message.Content.OfType<TextBlock>().Any(static block =>
                block.Text.Contains("Summarize only what the user and the assistant said", StringComparison.Ordinal)));
}
