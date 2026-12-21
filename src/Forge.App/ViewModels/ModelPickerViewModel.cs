using System.Collections.ObjectModel;
using System.ComponentModel;
using Forge.Abstractions;
using ICommand = System.Windows.Input.ICommand;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.Core.Providers;

namespace Forge.App.ViewModels;

/// <summary>One row of the model picker's flat row list: a provider group's header, the pinned section's header, or a model.</summary>
internal interface IComposerModelRow;

/// <summary>One row of the model picker.</summary>
internal sealed class ComposerModelOption : ObservableObject, IComposerModelRow
{
    private readonly ProviderCatalog? catalog;
    private readonly string qualifiedName;
    private string? priceText;
    private bool isPinned;
    private bool isSelected;

    public ComposerModelOption(
        string name,
        string providerId,
        string providerName,
        bool pinned,
        ProviderCatalog? catalog,
        ICommand selectCommand,
        ICommand togglePinCommand)
    {
        Name = name;
        ProviderId = providerId;
        ProviderName = providerName;
        this.catalog = catalog;
        qualifiedName = providerName.Length > 0 ? $"{providerName}/{name}" : name;
        isPinned = pinned;
        SelectCommand = selectCommand;
        TogglePinCommand = togglePinCommand;
    }

    public string Name { get; }

    /// <summary>The provider that serves this model, so picking a row also picks where it runs.</summary>
    public string ProviderId { get; }

    public string ProviderName { get; }

    /// <summary>
    /// The price line on the right of the row: "每百万 $0.15 / $0.6 · 1M" (input / output per million tokens, then the context
    /// window). Read from the catalogue on each request rather than captured once: the models.dev snapshot lands on the pool
    /// after the rows exist, so a value taken at build time would stay blank until the picker was rebuilt.
    /// </summary>
    public string PriceText => priceText ??= catalog is null || ProviderName.Length == 0
        ? string.Empty
        : SessionStrings.ComposerModelMeta(catalog.MetadataFor(Name, ProviderId));

    public bool HasPriceText => PriceText.Length > 0;

    /// <summary>Re-reads the price line after the catalogue's metadata changed underneath it.</summary>
    public void RefreshPrice()
    {
        priceText = null;
        OnPropertyChanged(nameof(PriceText));
        OnPropertyChanged(nameof(HasPriceText));
    }

    public bool IsPinned
    {
        get => isPinned;
        set
        {
            if (Set(ref isPinned, value))
                OnPropertyChanged(nameof(Label));
        }
    }

    /// <summary>
    /// The model as it is named outside the picker: <c>provider/model</c>, the shape the session readouts use too. A model no
    /// provider lists any more has no name to qualify it and stays bare.
    /// </summary>
    public string QualifiedName => qualifiedName;

    /// <summary>
    /// What the copy action writes: one line with the two facts a reader (or an agent asked to use this model) hands to the tools
    /// separately - the provider <em>id</em> and the model id exactly as the provider spells it - each behind the name of the
    /// argument that takes it. The provider is the id and not the display name because that is what the provider matcher compares
    /// first and what the models tool prints as its block header; the arrow is not a character any id uses, so neither half has to
    /// be guessed out of a joined string. A model no provider lists any more has no provider to name and carries the model alone.
    /// </summary>
    public string ClipboardText => ProviderName.Length > 0 ? $"provider: {ProviderId} → model: {Name}" : $"model: {Name}";

    /// <summary>
    /// What the row shows as its title. The pinned section flattens the provider groups away, so its rows carry the provider
    /// in the name ("Pi/claude-sonnet-4-5"); the group's own rows already sit under their provider's band and stay bare.
    /// </summary>
    public string Label => IsPinned ? QualifiedName : Name;

    public bool IsSelected
    {
        get => isSelected;
        set => Set(ref isSelected, value);
    }

    /// <summary>
    /// The copy action's automation id, scoped by the picker that built the row: the composer's toolbar and each settings card
    /// carry their own.
    /// </summary>
    public string CopyAutomationId { get; set; } = "composer-model-copy";

    /// <summary>The picker's shared commands (the row comes in as the parameter), so a list of rows costs no command per row.</summary>
    public ICommand SelectCommand { get; }

    public ICommand TogglePinCommand { get; }
}

/// <summary>
/// A header row of the model picker: one provider's collapsed/expanded group, or the pinned section's caption (which has no
/// chevron, no count and no toggle).
/// </summary>
internal sealed class ComposerModelGroupOption : ObservableObject, IComposerModelRow
{
    private bool isExpanded;
    private int count;

    public ComposerModelGroupOption(string name, bool isSection)
    {
        Name = name;
        IsSection = isSection;
        ToggleCommand = new RelayCommand(
            () => Toggled?.Invoke(this),
            () => !isSection);
    }

    public string Name { get; }

    /// <summary>How many models the group lists right now (after hiding, before the search filter); zero on the pinned caption.</summary>
    public int Count
    {
        get => count;
        set => Set(ref count, value);
    }

    /// <summary>The pinned section's caption, not a provider group.</summary>
    public bool IsSection { get; }

    public bool IsExpanded
    {
        get => isExpanded;
        set => Set(ref isExpanded, value);
    }

    public RelayCommand ToggleCommand { get; }

    internal event Action<ComposerModelGroupOption>? Toggled;
}

/// <summary>One bar of the composer's effort readout: the accepted steps of the current model, filled up to the chosen one.</summary>
internal sealed class ComposerEffortBarViewModel : NotifyingObject
{
    private bool isActive;

    public ComposerEffortBarViewModel(double height, bool isActive)
    {
        Height = height;
        this.isActive = isActive;
    }

    /// <summary>The bar's height: a ramp from the lowest accepted step to the highest.</summary>
    public double Height { get; }

    public bool IsActive
    {
        get => isActive;
        set => SetAndNotify(ref isActive, value, nameof(Opacity));
    }

    public double Opacity => isActive ? 1 : 0.3;
}

/// <summary>
/// The model-and-reasoning picker the composer toolbar and the settings page's agent cards share: the searchable list of every
/// connected provider's models (pinned ones first, provider groups collapsible), the reasoning steps the selected model accepts
/// and the refresh of the provider lists. It owns the selection and raises <see cref="SelectionChanged"/> when the user moves
/// it; the owner decides what a selection means - the composer hands it to the next turn, the settings page writes
/// <c>settings.json</c>.
/// <para>The model list skips every model <see cref="AppPreferences.ModelsHidden"/> hides; the selected model stays listed (it
/// is the state, not a choice), and a hidden flag raised elsewhere re-filters this list without rebuilding the rows.</para>
/// </summary>
internal sealed class ModelPickerViewModel : NotifyingObject, IDisposable
{
    private readonly ProviderServices services;
    private readonly ComposerPreferences preferences;
    private readonly AppPreferences? appPreferences;
    private readonly Func<CancellationToken, Task> modelRefresh;
    private readonly Func<string?, string?, IReadOnlyList<ThinkingEffort>> thinkingLevels;

    /// <summary>
    /// Whether a selected model no connected provider lists is appended to the list. The settings page's saved defaults do
    /// this (a model that disappeared or was hidden still shows what the agent runs on, so the user can keep or replace it);
    /// the composer never did.
    /// </summary>
    private readonly bool keepUnlistedSelection;

    /// <summary>Work the owner piggybacks on the refresh click (the composer drops its cached skill and file lists there).</summary>
    private readonly Action? refreshStarted;

    /// <summary>
    /// Whether ACP providers are offered as choices. Only the root session's composer (and the root agent's default card) may
    /// pick one: a sub-agent's default card and every other non-root choice mount the same picker with this off, which is the
    /// shared root-only rule.
    /// </summary>
    private readonly bool allowAcp;

    private readonly List<ComposerModelOption> allModels = [];
    private readonly ICommand selectModelCommand;
    private readonly ICommand togglePinCommand;

    /// <summary>One provider's header plus the models it lists, in catalogue order; the pinned caption lives apart from these.</summary>
    private readonly List<ComposerModelProviderGroup> providerGroups = [];
    private readonly ComposerModelGroupOption pinnedSection = new(SessionStrings.SessionComposerPinnedSection, isSection: true);

    /// <summary>Reused by <see cref="FilterModels"/>: a keystroke must not allocate a list of the whole catalogue.</summary>
    private readonly List<ComposerModelOption> visiblePinned = [];
    private readonly List<ComposerModelOption> visibleGroupModels = [];
    private readonly List<IComposerModelRow> visibleRows = [];
    private IReadOnlyList<ThinkingEffort> effortSteps = [ThinkingEffort.Off];
    private string providerId = string.Empty;
    private string model = string.Empty;
    private ThinkingEffort effort;
    // The capsule's labels, built once per accepted-step set: one name per step, in the picker's short spelling.
    private IReadOnlyList<string>? effortLabels;
    private string modelSearch = string.Empty;
    private string? status;
    private string? unsetLabel;
    private bool disposed;

    public ModelPickerViewModel(
        ProviderServices services,
        ComposerPreferences preferences,
        AppPreferences? appPreferences = null,
        Func<CancellationToken, Task>? modelRefresh = null,
        Func<string?, string?, IReadOnlyList<ThinkingEffort>>? thinkingLevels = null,
        bool keepUnlistedSelection = false,
        string automationId = "composer-model",
        Action? refreshStarted = null,
        bool allowAcp = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(preferences);
        this.services = services;
        this.preferences = preferences;
        this.appPreferences = appPreferences;
        this.allowAcp = allowAcp;
        this.modelRefresh = modelRefresh ?? RefreshAllProvidersAsync;
        this.thinkingLevels = thinkingLevels ?? ((modelId, provider) => services.Catalog.ThinkingStepsFor(modelId, provider));
        this.keepUnlistedSelection = keepUnlistedSelection;
        this.refreshStarted = refreshStarted;
        AutomationId = automationId;
        PanelAutomationId = automationId + "-panel";
        SearchAutomationId = automationId + "-search";
        ListAutomationId = automationId + "-list";
        CopyAutomationId = automationId + "-copy";
        RefreshAutomationId = automationId + "-refresh";
        EffortAutomationId = automationId + "-effort";
        // The hidden set lives in the preferences, which are edited on the settings page while a picker stays open: the
        // picker only re-filters, it never rebuilds the rows, so a hidden flag costs one property notification.
        if (appPreferences is not null)
        {
            appPreferences.PropertyChanged += OnAppPreferencesChanged;
        }

        // The models.dev snapshot and the provider model lists land on the pool after the rows exist: their prices show up when
        // the catalogue says so, without rebuilding the list (which would drop the group the user just opened).
        services.ModelCatalog.Changed += OnModelCatalogChanged;
        services.Changed += OnProvidersChanged;

        selectModelCommand = new ItemCommand<ComposerModelOption>(option =>
        {
            if (option is not null)
            {
                OnModelSelected(option);
            }
        });
        togglePinCommand = new ItemCommand<ComposerModelOption>(option =>
        {
            if (option is not null)
            {
                OnPinToggled(option);
            }
        });
        Models = [];
        RefreshEffortSteps();
        RebuildModels();
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, onError: OnRefreshFailed);
    }

    /// <summary>
    /// The chip's automation id; the picker's own elements are named off it (<c>-panel</c>, <c>-search</c>, <c>-list</c>,
    /// <c>-copy</c>, <c>-refresh</c>, <c>-effort</c>), so the composer's toolbar and each settings card stay distinguishable.
    /// </summary>
    public string AutomationId { get; }

    public string PanelAutomationId { get; }

    public string SearchAutomationId { get; }

    public string ListAutomationId { get; }

    public string CopyAutomationId { get; }

    public string RefreshAutomationId { get; }

    public string EffortAutomationId { get; }

    public bool HasModel => services.Catalog.IsConfigured;

    /// <summary>The visible model rows: the search filter applied, pinned ones first.</summary>
    public RangeObservableCollection<IComposerModelRow> Models { get; }

    public bool HasNoModels { get; private set; } = true;

    public string Model
    {
        get => model;
        set
        {
            value = (value ?? string.Empty).Trim();
            if (!services.Catalog.IsConfigured || value.Length == 0 || !Set(ref model, value))
            {
                return;
            }

            MarkSelectedOption();
            OnPropertyChanged(nameof(ModelLabel));
            OnPropertyChanged(nameof(IsUnset));
            RefreshEffortSteps();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The provider of the current model; the session readout prices tokens with it.</summary>
    public string ProviderId => providerId;

    /// <summary>
    /// The text on the chip: the model, or the owner's label for "nothing chosen yet" (the settings page's
    /// "未设置，继承自 …"). Without one an empty selection reads as a dash, like the composer before any provider is connected.
    /// </summary>
    public string ModelLabel => model.Length == 0 ? (unsetLabel ?? "—") : model;

    /// <summary>The chip label while the selection is empty; <c>null</c> for the composer, which has no unset state.</summary>
    public string? UnsetLabel
    {
        get => unsetLabel;
        set
        {
            if (Set(ref unsetLabel, value))
            {
                OnPropertyChanged(nameof(ModelLabel));
                OnPropertyChanged(nameof(IsUnset));
            }
        }
    }

    /// <summary>
    /// True while nothing is chosen and the owner gave an <see cref="UnsetLabel"/>: the settings card shows the "not set"
    /// sentence, no effort bars and a disabled reasoning capsule, because there is no model to hang steps on.
    /// </summary>
    public bool IsUnset => model.Length == 0 && unsetLabel is not null;

    public string ModelSearch
    {
        get => modelSearch;
        set
        {
            if (Set(ref modelSearch, value ?? string.Empty))
            {
                FilterModels();
            }
        }
    }

    public ThinkingEffort Effort
    {
        get => effort;
        set
        {
            // The picker never offers a step the model does not accept, and a value set from code is clamped the same way.
            var accepted = ThinkingEfforts.Clamp(value, effortSteps);
            if (!Set(ref effort, accepted))
            {
                return;
            }

            UpdateEffortBars();
            OnPropertyChanged(nameof(EffortIndex));
            OnPropertyChanged(nameof(EffortName));
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The steps the current model accepts, ascending and always starting with off.</summary>
    public IReadOnlyList<ThinkingEffort> EffortSteps => effortSteps;

    /// <summary>The step names, one per accepted step, in the picker's own short spelling (this is the capsule's labels).</summary>
    public IReadOnlyList<string> EffortLabels =>
        effortLabels ??= [.. effortSteps.Select(SessionStrings.ComposerEffortTickName)];

    /// <summary>Which accepted step is chosen: the capsule's selected segment, two-way with <see cref="Effort"/>.</summary>
    public int EffortIndex
    {
        get => ThinkingEfforts.IndexOf(effort, effortSteps);
        set
        {
            if (effortSteps.Count == 0)
            {
                return;
            }

            Effort = effortSteps[Math.Clamp(value, 0, effortSteps.Count - 1)];
        }
    }

    public string EffortName => SessionStrings.ComposerEffortName(effort);

    /// <summary>The small bars on the model chip: one per accepted step, lit up to the chosen one.</summary>
    public ObservableCollection<ComposerEffortBarViewModel> EffortBars { get; } = [];

    /// <summary>The result of the last refresh, written under the model list; empty when there is none.</summary>
    public string? Status
    {
        get => status;
        private set => SetAndNotify(ref status, value, nameof(HasStatus));
    }

    public bool HasStatus => !string.IsNullOrEmpty(status);

    public AsyncRelayCommand RefreshCommand { get; }

    /// <summary>The user picked another model or another reasoning step.</summary>
    internal event EventHandler? SelectionChanged;

    /// <summary>
    /// Puts the picker on one stored selection without raising <see cref="SelectionChanged"/>: the owner is initialising the
    /// chip, not reacting to a pick. An empty <paramref name="modelName"/> leaves the picker unset.
    /// </summary>
    internal void Initialize(string? modelName, string? provider, ThinkingEffort step)
    {
        model = (modelName ?? string.Empty).Trim();
        providerId = provider ?? string.Empty;
        effort = step;
        if (!allowAcp && providerId.Length > 0 && !services.Catalog.SelectableOutsideRoot(providerId))
        {
            // A picker that is not the root session's never shows or keeps an ACP selection: a
            // stored pick from before the provider became ACP-only starts unset instead.
            model = string.Empty;
            providerId = string.Empty;
        }

        RefreshEffortSteps();
        RebuildModels();
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(ProviderId));
        OnPropertyChanged(nameof(ModelLabel));
        OnPropertyChanged(nameof(IsUnset));
    }

    /// <summary>Drops the selection back to empty (the settings card's clear action); raises no <see cref="SelectionChanged"/>.</summary>
    internal void ClearSelection()
    {
        if (model.Length == 0 && providerId.Length == 0 && effort == ThinkingEffort.Off)
        {
            return;
        }

        model = string.Empty;
        providerId = string.Empty;
        effort = ThinkingEffort.Off;
        MarkSelectedOption();
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(ProviderId));
        OnPropertyChanged(nameof(ModelLabel));
        OnPropertyChanged(nameof(IsUnset));
        FilterModels();
        RefreshEffortSteps();
    }

    /// <summary>
    /// Points the picker at another model of (possibly) another provider; false when neither moved. Two providers can serve a
    /// model with the same id: the name alone would not change, but the selection did, so the rows follow it anyway. Raises no
    /// <see cref="SelectionChanged"/>: callers that act on a pick say so themselves.
    /// </summary>
    internal bool SwitchModel(string name, string provider)
    {
        var providerChanged = !string.Equals(providerId, provider, StringComparison.Ordinal);
        providerId = provider;
        if (providerChanged)
        {
            // Two providers can serve one model id: the name does not move, what runs the next request does, and the sessions
            // that persist or price by provider have to hear about it.
            OnPropertyChanged(nameof(ProviderId));
        }

        // The name is raised as <c>Model</c> explicitly: a pick goes through here, and who saves or prices the choice listens
        // for that property - a notification carrying this method's own name would leave every pick unsaved.
        if (!Set(ref model, name, nameof(Model)) && !providerChanged)
        {
            return false;
        }

        MarkSelectedOption();
        // The current model is exempt from hiding, so a hidden model the session just left has to drop out of the list now.
        FilterModels();
        OnPropertyChanged(nameof(ModelLabel));
        OnPropertyChanged(nameof(IsUnset));
        RefreshEffortSteps();
        return true;
    }

    /// <summary>The first connected provider that offers this model, for a selection chosen before the picker was built.</summary>
    internal string? ResolveProviderFor(string modelName)
    {
        foreach (var provider in services.Catalog.Providers)
        {
            if (provider.Models.Contains(modelName, StringComparer.Ordinal))
            {
                return provider.Id;
            }
        }

        return null;
    }

    /// <summary>Re-reads the localised step names, row labels and price lines after a language switch, and clears the status.</summary>
    public void RefreshText()
    {
        OnPropertyChanged(nameof(EffortName));
        effortLabels = null;
        OnPropertyChanged(nameof(EffortLabels));
        // The row labels, the price line and the pinned caption are localised, so the picker's rows are rebuilt for the new language.
        RebuildModels();
        Status = null;
    }

    public void Dispose()
    {
        disposed = true;
        if (appPreferences is not null)
        {
            appPreferences.PropertyChanged -= OnAppPreferencesChanged;
        }

        services.ModelCatalog.Changed -= OnModelCatalogChanged;
        services.Changed -= OnProvidersChanged;
    }

    internal async Task RefreshAsync(CancellationToken cancellationToken)
    {
        Status = null;
        refreshStarted?.Invoke();
        await modelRefresh(cancellationToken).ConfigureAwait(true);
        RebuildModels();
        RefreshEffortSteps();
        Status = SessionStrings.ComposerModelsFetched(allModels.Count);
    }

    private void OnModelSelected(ComposerModelOption option)
    {
        if (SwitchModel(option.Name, option.ProviderId))
        {
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Re-reads the current model's accepted steps and clamps the chosen effort to them. Called whenever the model or the
    /// catalogue changes: the capsule must never keep a step the new model rejects.
    /// </summary>
    private void RefreshEffortSteps()
    {
        var accepted = thinkingLevels(model, providerId);
        effortSteps = accepted is { Count: > 0 } ? accepted : [ThinkingEffort.Off];
        effort = ThinkingEfforts.Clamp(effort, effortSteps);
        effortLabels = null;
        RebuildEffortBars();
        UpdateEffortBars();
        OnPropertyChanged(nameof(EffortSteps));
        OnPropertyChanged(nameof(EffortLabels));
        OnPropertyChanged(nameof(EffortIndex));
        OnPropertyChanged(nameof(EffortName));
    }

    private void RebuildEffortBars()
    {
        var count = effortSteps.Count;
        while (EffortBars.Count > count)
        {
            EffortBars.RemoveAt(EffortBars.Count - 1);
        }

        for (var index = 0; index < count; index++)
        {
            var height = count == 1 ? 10 : 4 + (6.0 * index / (count - 1));
            if (index < EffortBars.Count && EffortBars[index].Height == height)
            {
                EffortBars[index].IsActive = false;
            }
            else if (index < EffortBars.Count)
            {
                EffortBars[index] = new ComposerEffortBarViewModel(height, isActive: false);
            }
            else
            {
                EffortBars.Add(new ComposerEffortBarViewModel(height, isActive: false));
            }
        }
    }

    private void UpdateEffortBars()
    {
        var selected = ThinkingEfforts.IndexOf(effort, effortSteps);
        for (var index = 0; index < EffortBars.Count; index++)
        {
            EffortBars[index].IsActive = index <= selected;
        }
    }

    /// <summary>Puts the check mark on the one row that matches both the model and its provider.</summary>
    private void MarkSelectedOption()
    {
        foreach (var option in allModels)
        {
            option.IsSelected = string.Equals(option.Name, model, StringComparison.Ordinal) &&
                                (providerId.Length == 0 || string.Equals(option.ProviderId, providerId, StringComparison.Ordinal));
        }
    }

    private void OnPinToggled(ComposerModelOption option)
    {
        option.IsPinned = !option.IsPinned;
        preferences.SetPinned(option.Name, option.IsPinned);
        FilterModels();
    }

    private void RebuildModels()
    {
        foreach (var group in providerGroups)
        {
            group.Header.Toggled -= OnGroupToggled;
        }

        allModels.Clear();
        providerGroups.Clear();
        var catalog = services.Catalog;
        if (catalog.IsConfigured)
        {
            foreach (var provider in catalog.Providers)
            {
                // An ACP provider only serves the root session: a picker that is not the root's never
                // offers it, so no sub-agent default or automation can land on an external agent's conversation.
                if (!allowAcp && !catalog.SelectableOutsideRoot(provider.Id))
                {
                    continue;
                }

                var group = new ComposerModelProviderGroup(provider.Id, provider.DisplayName);
                group.Header.Toggled += OnGroupToggled;
                foreach (var name in provider.Models)
                {
                    var option = new ComposerModelOption(
                        name,
                        provider.Id,
                        provider.DisplayName,
                        preferences.IsPinned(name),
                        catalog,
                        selectModelCommand,
                        togglePinCommand)
                    {
                        IsSelected = string.Equals(name, model, StringComparison.Ordinal) &&
                                     string.Equals(provider.Id, providerId, StringComparison.Ordinal),
                    };
                    option.CopyAutomationId = CopyAutomationId;
                    allModels.Add(option);
                    group.Models.Add(option);
                }

                providerGroups.Add(group);
            }

            // A pinned model that no connected provider lists any more still shows, so a pin is not silently lost.
            foreach (var pinned in preferences.PinnedModels)
            {
                if (!allModels.Exists(option => string.Equals(option.Name, pinned, StringComparison.Ordinal)))
                {
                    var option = new ComposerModelOption(
                        pinned,
                        providerId,
                        string.Empty,
                        true,
                        null,
                        selectModelCommand,
                        togglePinCommand)
                    {
                        IsSelected = string.Equals(pinned, model, StringComparison.Ordinal),
                    };
                    option.CopyAutomationId = CopyAutomationId;
                    allModels.Add(option);
                }
            }

            // A saved default may name a model no connected provider lists any more: it is added under the provider the entry
            // resolves through, so the card still shows what the agent really runs on and the user can keep or replace it.
            if (keepUnlistedSelection && model.Length > 0)
            {
                var owner = catalog.Find(providerId) ?? catalog.Default;
                if (!allowAcp && owner is not null && !catalog.SelectableOutsideRoot(owner.Id))
                {
                    // A stored pick on an ACP provider has no place on a picker outside the root session.
                    owner = null;
                }

                var group = owner is null
                    ? null
                    : providerGroups.Find(candidate => string.Equals(candidate.Id, owner.Id, StringComparison.Ordinal));
                if (group is not null && !group.Models.Exists(option => string.Equals(option.Name, model, StringComparison.Ordinal)))
                {
                    var option = new ComposerModelOption(
                        model,
                        providerId,
                        catalog.Find(providerId)?.DisplayName ?? providerId,
                        preferences.IsPinned(model),
                        catalog,
                        selectModelCommand,
                        togglePinCommand)
                    {
                        IsSelected = true,
                    };
                    option.CopyAutomationId = CopyAutomationId;
                    allModels.Add(option);
                    group.Models.Add(option);
                }
            }
        }

        // The group holding the session's own model opens; the rest start collapsed, which is the picker's default shape.
        foreach (var group in providerGroups)
        {
            group.Header.IsExpanded = group.Models.Exists(IsCurrentModel);
        }

        FilterModels();
    }

    private void OnGroupToggled(ComposerModelGroupOption header)
    {
        header.IsExpanded = !header.IsExpanded;
        FilterModels();
    }

    /// <summary>
    /// Builds the picker's flat row list: the pinned section first (its rows stay at the top, out of the provider groups), then
    /// one header per provider with that provider's surviving models under it. A search overrides the collapsed state — typing
    /// is a request to see matches, not to click a group open afterwards — and drops the groups that matched nothing.
    /// </summary>
    private void FilterModels()
    {
        var querySpan = modelSearch.AsSpan().Trim();
        var query = querySpan.Length == modelSearch.Length ? modelSearch : querySpan.ToString();
        var searching = query.Length > 0;

        visiblePinned.Clear();
        foreach (var option in allModels)
        {
            if (option.IsPinned && Shows(option, query))
            {
                visiblePinned.Add(option);
            }
        }

        visibleRows.Clear();
        if (visiblePinned.Count > 0)
        {
            pinnedSection.Count = visiblePinned.Count;
            visibleRows.Add(pinnedSection);
            foreach (var option in visiblePinned)
            {
                visibleRows.Add(option);
            }
        }

        var modelsShowing = 0;
        foreach (var group in providerGroups)
        {
            visibleGroupModels.Clear();
            foreach (var option in group.Models)
            {
                // A pinned model is listed once, in the pinned section, so the group is what is left of it.
                if (!option.IsPinned && Shows(option, query))
                {
                    visibleGroupModels.Add(option);
                }
            }

            group.Header.Count = visibleGroupModels.Count;
            if (visibleGroupModels.Count == 0)
            {
                continue;
            }

            modelsShowing += visibleGroupModels.Count;
            visibleRows.Add(group.Header);
            if (searching || group.Header.IsExpanded)
            {
                foreach (var option in visibleGroupModels)
                {
                    visibleRows.Add(option);
                }
            }
        }

        modelsShowing += visiblePinned.Count;
        if (SameAsVisible())
        {
            return;
        }

        // One Reset instead of ~180 Add notifications: the picker rebuilds its rows once.
        Models.ReplaceAll(visibleRows);

        if (HasNoModels != (modelsShowing == 0))
        {
            HasNoModels = modelsShowing == 0;
            OnPropertyChanged(nameof(HasNoModels));
        }
    }

    /// <summary>One provider's header and the models it lists; <see cref="FilterModels"/> folds them into the row list.</summary>
    private sealed class ComposerModelProviderGroup(string id, string name)
    {
        public string Id { get; } = id;

        public ComposerModelGroupOption Header { get; } = new(name, isSection: false);

        public List<ComposerModelOption> Models { get; } = [];
    }

    /// <summary>
    /// Whether one row survives the search box and the hidden set. The current model and a pinned one are never filtered
    /// out: hiding is for the long tail of the catalogue, and a pin is the user saying "keep this one in reach".
    /// </summary>
    private bool Shows(ComposerModelOption option, string query)
    {
        if (appPreferences?.IsModelHidden(option.Name) == true && !IsCurrentModel(option) && !option.IsPinned)
        {
            return false;
        }

        return query.Length == 0 ||
               option.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               option.ProviderName.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The row the session runs on: hiding a model never takes the current state out of the picker.</summary>
    private bool IsCurrentModel(ComposerModelOption option) =>
        string.Equals(option.Name, model, StringComparison.Ordinal) &&
        (providerId.Length == 0 || string.Equals(option.ProviderId, providerId, StringComparison.Ordinal));

    private bool SameAsVisible()
    {
        if (Models.Count != visibleRows.Count)
        {
            return false;
        }

        for (var index = 0; index < visibleRows.Count; index++)
        {
            if (!ReferenceEquals(Models[index], visibleRows[index]))
            {
                return false;
            }
        }

        return true;
    }

    private void OnModelCatalogChanged(object? sender, EventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () =>
            {
                if (disposed)
                {
                    return;
                }

                foreach (var option in allModels)
                {
                    option.RefreshPrice();
                }
            },
            Avalonia.Threading.DispatcherPriority.Background);

    private void OnProvidersChanged(object? sender, EventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () =>
            {
                if (disposed)
                {
                    return;
                }

                RebuildModels();
                RefreshEffortSteps();
            },
            Avalonia.Threading.DispatcherPriority.Background);

    /// <summary>A hidden flag moved on the settings page: re-filter in place, the rows themselves are unchanged.</summary>
    private void OnAppPreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(AppPreferences.ModelsHidden), StringComparison.Ordinal))
        {
            FilterModels();
        }
    }

    /// <summary>
    /// The picker's refresh: asks every connected provider that can list models for its current list. One provider failing
    /// does not stop the others; the first failure is reported (and announced, like any other model-fetch failure), and the
    /// lists that did come back are already in the cache.
    /// </summary>
    private async Task RefreshAllProvidersAsync(CancellationToken cancellationToken)
    {
        Exception? failure = null;
        foreach (var provider in services.Catalog.Providers)
        {
            if (!provider.Definition.Preset.SupportsModelListing)
            {
                continue;
            }

            try
            {
                await services.RefreshModelsAsync(provider, cancellationToken).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is ProviderException or HttpRequestException or TimeoutException)
            {
                failure ??= exception;
            }
        }

        if (failure is not null)
        {
            OnRefreshFailed(failure);
        }
    }

    private void OnRefreshFailed(Exception exception)
    {
        var failure = SessionStrings.SessionComposerModelFetchFailed(exception.Message);
        Status = failure;
        NotificationCenter.Current?.Notify(
            NotificationLevel.Warning,
            NotificationsStrings.NotificationsTitleProviderMissingText(),
            LocText.Literal(failure),
            "model-fetch");
    }
}
