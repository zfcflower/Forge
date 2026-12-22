using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Prompts;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.Settings;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The settings page's built-in agent defaults as the user sees them: one grouped card per agent, three to a row, each
/// mounting the composer's own model picker (ViewModels/ModelPickerViewModel, Views/ModelPickerView). The chip shows the
/// model, or the "not set, inherits from …" sentence when the agent has no entry; picking a model or a reasoning step writes
/// the <c>agents</c> entry of <c>settings.json</c>, and the card's clear button removes it again (the agent then inherits
/// from the Worker, or from the first connected model).
/// </summary>
[Collection("forge-app-ui")]
public sealed class AgentDefaultsCardsTests : IDisposable
{
    private const string Provider = "probe";
    private const string DefaultModel = "alpha";
    private const string ReasoningModel = "gpt-5";

    private readonly string directory = TempDirectories.Create("forge-agent-cards-");
    private readonly HttpClient http = new();
    private ModelDefaultsSettingsViewModel? defaults;
    private AgentsSettingsSectionViewModel? section;

    private string SettingsPath => Path.Combine(directory, "settings.json");

    public void Dispose()
    {
        section?.Dispose();
        defaults?.Dispose();
        http.Dispose();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task Each_agent_is_a_grouped_card_three_to_a_row_with_the_composer_picker() => SharedUi.RunAsync(async () =>
    {
        var (window, view, _, _) = Show();

        var cards = Cards(view);
        Assert.Equal(AgentIds.All.Count, cards.Length);
        foreach (var card in cards)
        {
            Assert.Single(card.GetVisualDescendants().OfType<Border>(), row => row.Classes.Contains("group-row"));
            var picker = Assert.Single(card.GetVisualDescendants().OfType<ModelPickerView>());
            Assert.IsType<ModelPickerViewModel>(picker.DataContext);
        }

        // Three cards per row: the first three share one top edge, the fourth starts the next row.
        double Top(Border card) => card.TranslatePoint(default, window)!.Value.Y;
        Assert.Equal(Top(cards[0]), Top(cards[1]), 1);
        Assert.Equal(Top(cards[0]), Top(cards[2]), 1);
        Assert.True(Top(cards[3]) > Top(cards[0]), "the fourth card starts a second row");
        Assert.Equal(Top(cards[3]), Top(cards[4]), 1);

        // An unset card shows the inherited source in the chip itself, and carries no clear button.
        var main = Chip(view, AgentIds.Main);
        Assert.Equal(ProviderStrings.ProvidersAgentsInheritFirst, AutomationProperties.GetName(main));
        Assert.Contains(main.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>(), block => block.Text == ProviderStrings.ProvidersAgentsInheritFirst);
        Assert.False(Clear(view, AgentIds.Main).IsVisible);

        // A user agent is a card too, like the built-in kinds.
        Assert.Equal(["main", "scout", "worker", "plan", "reviewer"], defaults!.AgentRows.Select(row => row.AgentId).ToArray());

        window.Close();
    });

    [Fact]
    public Task Picking_a_model_and_a_step_writes_the_entry_and_clear_removes_it() => SharedUi.RunAsync(async () =>
    {
        var (window, view, modelDefaults, store) = Show();
        var row = modelDefaults.AgentRows.Single(candidate => candidate.AgentId == AgentIds.Main);

        // The picker is the composer's: searching reveals the matching option, and selecting it raises the pick.
        var selected = WaitSaved(store, AgentIds.Main);
        row.Picker.ModelSearch = ReasoningModel;
        SharedUi.Settle(window);
        var option = row.Picker.Models.OfType<ComposerModelOption>().Single(candidate => candidate.Name == ReasoningModel);
        option.SelectCommand.Execute(option);
        Assert.Equal(new AgentDefault(Provider, ReasoningModel, ThinkingEffort.Off), await selected);

        // The same panel carries the reasoning capsule: the steps are the model's own, and a step rewrites the entry.
        Assert.Equal(ThinkingLevels.For(ReasoningModel), row.Picker.EffortSteps);
        var stepped = WaitSaved(store, AgentIds.Main);
        row.Picker.EffortIndex = row.Picker.EffortSteps.Count - 1;
        Assert.Equal(new AgentDefault(Provider, ReasoningModel, ThinkingEffort.High), await stepped);

        SharedUi.Settle(window);
        Assert.True(row.IsSet);
        Assert.Equal(ReasoningModel, row.Picker.ModelLabel);
        Assert.Equal(ReasoningModel, AutomationProperties.GetName(Chip(view, AgentIds.Main)));
        Assert.True(Clear(view, AgentIds.Main).IsVisible);
        var written = File.ReadAllText(SettingsPath);
        Assert.Contains("\"agents\"", written);
        Assert.Contains($"\"model\": \"{ReasoningModel}\"", written);
        Assert.Contains("\"thinking\": \"high\"", written);

        // Clear removes the entry: the card falls back to the inherited sentence and loses its clear button.
        var cleared = WaitSaved(store, AgentIds.Main);
        row.ClearCommand.Execute(null);
        Assert.Null(await cleared);
        SharedUi.Settle(window);
        Assert.False(row.IsSet);
        Assert.Equal(ProviderStrings.ProvidersAgentsInheritFirst, row.Picker.ModelLabel);
        Assert.Equal(ProviderStrings.ProvidersAgentsInheritFirst, AutomationProperties.GetName(Chip(view, AgentIds.Main)));
        Assert.False(Clear(view, AgentIds.Main).IsVisible);
        Assert.DoesNotContain("\"agents\"", File.ReadAllText(SettingsPath));

        window.Close();
    });

    [Fact]
    public Task Clearing_the_worker_rewrites_the_inherited_source_on_every_unset_card() => SharedUi.RunAsync(async () =>
    {
        // The Worker has an explicit entry when the page opens, so every other unset card inherits from it.
        new AgentDefaultsStore(SettingsPath).Save(AgentIds.Worker, new AgentDefault(Provider, DefaultModel, ThinkingEffort.Off));
        var (window, view, modelDefaults, store) = Show();
        var main = modelDefaults.AgentRows.Single(row => row.AgentId == AgentIds.Main);
        var worker = modelDefaults.AgentRows.Single(row => row.AgentId == AgentIds.Worker);
        var inheritedFromWorker = ProviderStrings.ProvidersAgentsInheritWorker(ProviderStrings.ProvidersAgentsWorker);
        Assert.Equal(inheritedFromWorker, main.Picker.ModelLabel);
        Assert.Equal(DefaultModel, worker.Picker.ModelLabel);
        Assert.Equal(inheritedFromWorker, AutomationProperties.GetName(Chip(view, AgentIds.Main)));

        var cleared = WaitSaved(store, AgentIds.Worker);
        worker.ClearCommand.Execute(null);
        Assert.Null(await cleared);
        SharedUi.Settle(window);

        // With the Worker unset too, every card names the first connected model again.
        Assert.Equal(ProviderStrings.ProvidersAgentsInheritFirst, main.Picker.ModelLabel);
        Assert.Equal(ProviderStrings.ProvidersAgentsInheritFirst, worker.Picker.ModelLabel);
        Assert.Equal(ProviderStrings.ProvidersAgentsInheritFirst, AutomationProperties.GetName(Chip(view, AgentIds.Main)));

        window.Close();
    });

    [Fact]
    public Task An_unset_reviewer_card_inherits_main_instead_of_the_worker() => SharedUi.RunAsync(async () =>
    {
        new AgentDefaultsStore(SettingsPath).Save(AgentIds.Main, new AgentDefault(Provider, DefaultModel, ThinkingEffort.Off));
        new AgentDefaultsStore(SettingsPath).Save(AgentIds.Worker, new AgentDefault(Provider, ReasoningModel, ThinkingEffort.Off));
        var (window, view, modelDefaults, _) = Show();
        var reviewer = modelDefaults.AgentRows.Single(row => row.AgentId == AgentIds.Reviewer);
        var expected = ProviderStrings.ProvidersAgentsInheritMain(ProviderStrings.ProvidersAgentsMain);
        Assert.Equal(expected, reviewer.Picker.ModelLabel);
        Assert.Equal(expected, AutomationProperties.GetName(Chip(view, AgentIds.Reviewer)));
        window.Close();
    });

    [Fact]
    public Task A_saved_model_no_provider_lists_anymore_still_shows_in_the_picker() => SharedUi.RunAsync(async () =>
    {
        // A saved entry naming a model the connected provider no longer lists: the chip shows what the agent runs on, and
        // the picker still offers that row (found by search, like any model) so the user can keep it or replace it instead of
        // falling back to "not set".
        new AgentDefaultsStore(SettingsPath).Save(AgentIds.Scout, new AgentDefault(Provider, "ghost-1", ThinkingEffort.Off));
        var (window, _, modelDefaults, _) = Show();
        var scout = modelDefaults.AgentRows.Single(row => row.AgentId == AgentIds.Scout);
        Assert.Equal("ghost-1", scout.Picker.ModelLabel);

        scout.Picker.ModelSearch = "ghost-1";
        SharedUi.Settle(window);
        var option = scout.Picker.Models.OfType<ComposerModelOption>().Single(candidate => candidate.Name == "ghost-1");
        Assert.True(option.IsSelected);

        window.Close();
    });

    private (Window Window, AgentsSettingsSectionView View, ModelDefaultsSettingsViewModel Defaults, AgentDefaultsStore Store) Show()
    {
        Directory.CreateDirectory(directory);
        var providers = new ProviderServices(SettingsPath, directory, http);
        providers.Store.Save(
            [
                new ProviderDefinition
                {
                    Id = Provider,
                    PresetId = "custom",
                    DisplayName = "Probe",
                    Protocol = ProviderProtocol.OpenAiCompatible,
                    BaseUrl = "https://example.invalid",
                    CredentialKind = ProviderCredentialKind.ApiKey,
                    Models = [DefaultModel, ReasoningModel],
                    DefaultModel = DefaultModel,
                    Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
                },
            ],
            Provider,
            ContextWindowDefault.Empty,
            providers.Catalog.ModelCatalogSourceUrl);
        providers.Reload();

        var store = new AgentDefaultsStore(SettingsPath);
        var preferences = new AppPreferences();
        defaults = new ModelDefaultsSettingsViewModel(
            providers,
            store,
            new PromptTemplateService(Path.Combine(directory, "user")),
            preferences: preferences,
            composerPreferences: new ComposerPreferences(Path.Combine(directory, "composer.json")));
        section = new AgentsSettingsSectionViewModel(preferences, defaults);
        section.Reload();

        var view = new AgentsSettingsSectionView { DataContext = section };
        var window = new Window { Width = 900, Height = 700, Content = view };
        window.Styles.Add(new StyleInclude(new Uri("avares://Forge.App/"))
        {
            Source = new Uri("avares://Forge.App/Resources/ChromeStyles.axaml"),
        });
        window.Show();
        SharedUi.Settle(window);
        return (window, view, defaults, store);
    }

    private static Border[] Cards(Visual view) =>
        [.. view.GetVisualDescendants().OfType<Border>().Where(card => card.Classes.Contains("group-card"))];

    private static Button Chip(Visual view, string agentId) =>
        view.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "agent-model-" + agentId);

    private static Button Clear(Visual view, string agentId) =>
        view.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "agent-clear-" + agentId);

    /// <summary>The next completed save of one agent, subscribed before the action that triggers it.</summary>
    private static Task<AgentDefault?> WaitSaved(AgentDefaultsStore store, string agentId)
    {
        var saved = new TaskCompletionSource<AgentDefault?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, EventArgs e) => saved.TrySetResult(store.Get(agentId));
        store.Changed += OnChanged;
        _ = saved.Task.ContinueWith(_ => store.Changed -= OnChanged, TaskScheduler.Default);
        return saved.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
