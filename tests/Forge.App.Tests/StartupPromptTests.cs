using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Prerequisites;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The setup prompt replaced the step wizard: the provider card appears while no provider is configured and follows the
/// catalogue live; the required-environment card lists only missing blocking items and follows the environment report; and
/// a session send without a provider asks the shell for the provider prompt instead of starting a turn.
/// </summary>
public sealed class StartupPromptTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-startup-prompt-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        TempDirectories.Delete(root);
    }

    [Fact]
    public void Provider_prompt_opens_settings_then_dismisses_once_a_provider_is_connected()
    {
        var providers = Providers();
        using var prompt = new SetupPromptViewModel(providers, new FakeEnvironmentStatus(ReadyReport()), SetupPromptKind.Provider);
        var opened = 0;
        var dismissed = 0;
        prompt.OpenSettingsRequested += (_, _) => opened++;
        prompt.DismissRequested += (_, _) => dismissed++;

        Assert.False(prompt.IsReady);
        Assert.True(prompt.ShowDismiss);
        Assert.Equal(ProviderStrings.ProviderPromptTitle, prompt.Title);
        Assert.Equal(ProviderStrings.ProviderPromptOpen, prompt.PrimaryText);
        Assert.Equal(providers.StatusText.Resolve(), prompt.StatusText);

        prompt.PrimaryCommand.Execute(null);
        Assert.Equal((1, 0), (opened, dismissed));
        prompt.DismissCommand.Execute(null);
        Assert.Equal((1, 1), (opened, dismissed));

        providers.Store.Save([ProbeProvider()], "probe", ContextWindowDefault.Empty, providers.Catalog.ModelCatalogSourceUrl);
        providers.Reload();

        Assert.True(prompt.IsReady);
        Assert.False(prompt.ShowDismiss);
        Assert.Equal(SetupStrings.SetupPromptContinue, prompt.PrimaryText);
        Assert.Equal(ProviderStrings.ProviderPromptReadyTitle, prompt.Title);
        Assert.Equal(ProviderStrings.ProviderPromptReadyDetail, prompt.Detail);

        prompt.PrimaryCommand.Execute(null);
        Assert.Equal((1, 2), (opened, dismissed));
    }

    [Fact]
    public void Environment_prompt_lists_only_missing_required_items_and_follows_the_report()
    {
        var environment = new FakeEnvironmentStatus(Report(
            Item(PrerequisiteKind.Git, PrerequisiteLevel.Blocking, PrerequisiteState.NotInstalled),
            Item(PrerequisiteKind.PowerShell, PrerequisiteLevel.Recommended, PrerequisiteState.NotInstalled),
            Item(PrerequisiteKind.GitHubCli, PrerequisiteLevel.Optional, PrerequisiteState.NotInstalled)));
        using var prompt = new SetupPromptViewModel(Providers(), environment, SetupPromptKind.RequiredEnvironment);
        var opened = 0;
        var dismissed = 0;
        prompt.OpenSettingsRequested += (_, _) => opened++;
        prompt.DismissRequested += (_, _) => dismissed++;

        Assert.False(prompt.IsReady);
        Assert.True(prompt.ShowDismiss);
        Assert.Equal(
            EnvironmentStrings.EnvironmentPromptMissing(EnvironmentStrings.EnvironmentItemGit),
            prompt.StatusText);
        Assert.DoesNotContain(EnvironmentStrings.EnvironmentItemPwsh, prompt.StatusText);
        Assert.Equal(EnvironmentStrings.EnvironmentPromptOpen, prompt.PrimaryText);

        prompt.PrimaryCommand.Execute(null);
        Assert.Equal((1, 0), (opened, dismissed));

        environment.Publish(ReadyReport());

        Assert.True(prompt.IsReady);
        Assert.False(prompt.ShowDismiss);
        Assert.Equal(EnvironmentStrings.EnvironmentPromptReady, prompt.StatusText);
        Assert.Equal(EnvironmentStrings.EnvironmentPromptReadyTitle, prompt.Title);
        Assert.Equal(EnvironmentStrings.EnvironmentPromptReadyDetail, prompt.Detail);
        Assert.Equal(SetupStrings.SetupPromptContinue, prompt.PrimaryText);

        prompt.PrimaryCommand.Execute(null);
        Assert.Equal((1, 1), (opened, dismissed));
    }

    [Fact]
    public void Missing_required_items_include_only_missing_blocking_entries()
    {
        var report = Report(
            Item(PrerequisiteKind.Git, PrerequisiteLevel.Blocking, PrerequisiteState.NotInstalled),
            Item(PrerequisiteKind.PowerShell, PrerequisiteLevel.Recommended, PrerequisiteState.NotInstalled),
            Item(PrerequisiteKind.GitHubCli, PrerequisiteLevel.Optional, PrerequisiteState.NotInstalled),
            Item(PrerequisiteKind.CjkFonts, PrerequisiteLevel.Recommended, PrerequisiteState.Ready));

        var missing = Assert.Single(report.MissingRequired);
        Assert.Equal(PrerequisiteKind.Git, missing.Kind);
        Assert.Empty(ReadyReport().MissingRequired);
    }

    [Fact]
    public async Task Sending_without_a_provider_asks_for_the_provider_prompt_and_keeps_the_draft()
    {
        Directory.CreateDirectory(root);
        await using var store = new SqliteSessionStore(root);
        var info = await store.CreateAsync(new SessionCreate(root, "root"), CancellationToken.None);
        var providers = Providers();
        using var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: static _ => throw new InvalidOperationException("no turn may start without a provider"),
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(root),
                Model: new ModelSettings("test-model")),
            info);
        using var tab = new SessionWorkspaceViewModel(info, runtime, checkpoints: null, store, providers);
        var prompted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.ProviderConfigurationRequested += () => prompted.TrySetResult();

        tab.Draft = "hello";
        tab.SendCommand.Execute(null);

        await prompted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("hello", tab.Draft);
        Assert.False(tab.IsRunning);
    }

    private ProviderServices Providers() =>
        new(Path.Combine(root, "settings.json"), root, http);

    private static ProviderDefinition ProbeProvider() => new()
    {
        Id = "probe",
        PresetId = "custom",
        DisplayName = "Probe",
        Protocol = ProviderProtocol.OpenAiCompatible,
        BaseUrl = "https://example.invalid",
        CredentialKind = ProviderCredentialKind.ApiKey,
        Models = ["test-model"],
        DefaultModel = "test-model",
        Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
    };

    private static EnvironmentReport ReadyReport() => Report(
        Item(PrerequisiteKind.Git, PrerequisiteLevel.Blocking, PrerequisiteState.Ready));

    private static EnvironmentReport Report(params PrerequisiteItem[] items) => new(items, null);

    private static PrerequisiteItem Item(PrerequisiteKind kind, PrerequisiteLevel level, PrerequisiteState state) =>
        new(kind, level, state, state == PrerequisiteState.Ready ? "1.0" : null, null, []);

    private sealed class FakeEnvironmentStatus(EnvironmentReport current) : IEnvironmentStatus
    {
        public EnvironmentReport Current { get; private set; } = current;

        public event Action<EnvironmentReport>? Changed;

        public void Publish(EnvironmentReport next)
        {
            Current = next;
            Changed?.Invoke(next);
        }
    }
}
