using System.Collections.ObjectModel;
using System.ComponentModel;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Notifications;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.App.Services;
using Forge.App.Skills;
using Forge.App.Prompts;
using Forge.Core.Prompts;
using Forge.Core.Prompts.Templates;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>One row of the model popup's orchestration list: Auto, Direct, or one workflow skill.</summary>
internal sealed class ComposerOrchestrationOption : ObservableObject
{
    private readonly string skillDescription;
    private bool isSelected;

    public ComposerOrchestrationOption(OrchestrationChoice choice, string skillDescription = "")
    {
        Choice = choice;
        this.skillDescription = skillDescription;
        SelectCommand = new RelayCommand(() => Selected?.Invoke(this));
    }

    public OrchestrationChoice Choice { get; }

    public string Name => Choice.Mode switch
    {
        OrchestrationMode.Direct => SessionStrings.SessionComposerOrchestrationDirect,
        OrchestrationMode.Workflow => Choice.Skill,
        _ => SessionStrings.SessionComposerOrchestrationAuto,
    };

    public string Description => Choice.Mode switch
    {
        OrchestrationMode.Direct => SessionStrings.SessionComposerOrchestrationDirectDescription,
        OrchestrationMode.Workflow => skillDescription,
        _ => SessionStrings.SessionComposerOrchestrationAutoDescription,
    };

    public bool IsSelected
    {
        get => isSelected;
        set => Set(ref isSelected, value);
    }

    public RelayCommand SelectCommand { get; }

    internal event Action<ComposerOrchestrationOption>? Selected;

    public void RefreshText()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Description));
    }
}

/// <summary>A message waiting above the input: queued for after the running turn, or interjected and not yet delivered.</summary>
internal sealed class QueuedMessageViewModel : ObservableObject
{
    public QueuedMessageViewModel(
        string text,
        bool isInterjection,
        Action<QueuedMessageViewModel> withdraw,
        IReadOnlyList<ContentBlock>? attachments = null,
        Interjection? interjection = null,
        string? workspace = null)
    {
        ArgumentNullException.ThrowIfNull(withdraw);
        Text = text;
        Attachments = attachments ?? [];
        IsInterjection = isInterjection;
        Interjection = interjection;
        WithdrawCommand = new RelayCommand(() => withdraw(this));
        (Images, Files) = MessageAttachmentTiles.Build(Attachments, workspace);
    }

    public QueuedMessageViewModel(
        ComposerPrompt prompt,
        bool isInterjection,
        Action<QueuedMessageViewModel> withdraw,
        Interjection? interjection = null,
        string? workspace = null)
        : this(prompt.Text, isInterjection, withdraw, prompt.Attachments, interjection, workspace)
    {
        MentionBlocks = prompt.MentionBlocks;
        Mentions = ComposerPrompt.SessionMentions(prompt.MentionBlocks);
        Orchestration = prompt.Orchestration;
        Receipt = prompt.Receipt;
        Skill = prompt.Skill;
        SyntheticSource = prompt.SyntheticSource;
        SyntheticDescription = prompt.SyntheticDescription;
    }

    public string Text { get; }

    /// <summary>The attachments of the message (images, files, inlined text files); they travel with it through the queue.</summary>
    public IReadOnlyList<ContentBlock> Attachments { get; }

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>The images the message carries, as clickable thumbnails on the chip.</summary>
    public IReadOnlyList<MessageImageViewModel> Images { get; }

    public bool HasImages => Images.Count > 0;

    /// <summary>The other attachments the message carries, as clickable chips.</summary>
    public IReadOnlyList<MessageFileViewModel> Files { get; }

    public bool HasFiles => Files.Count > 0;

    /// <summary>The structured mention blocks the message carries, in picking order.</summary>
    public IReadOnlyList<ContentBlock> MentionBlocks { get; } = [];

    /// <summary>The message as it will be sent, its mention blocks included.</summary>
    public ComposerPrompt Prompt => new(Text, Attachments, Orchestration)
    {
        MentionBlocks = MentionBlocks,
        Receipt = Receipt,
        Skill = Skill,
        SyntheticSource = SyntheticSource,
        SyntheticDescription = SyntheticDescription,
    };

    /// <summary>The skill activation this message carries, or null for an ordinary message.</summary>
    public SkillInvocation? Skill { get; init; }

    /// <summary>The synthetic message source (background/subagent/session) this queued message carries; null for user text.</summary>
    public string? SyntheticSource { get; init; }

    /// <summary>The synthetic message's short label, kept when the message runs as its own turn.</summary>
    public string? SyntheticDescription { get; init; }

    /// <summary>
    /// The message is a receipt another session left here: the turn it starts answers it and never delivers further (the
    /// flag travels with the message through the queue instead of being guessed from its text).
    /// </summary>
    public bool Receipt { get; init; }

    /// <summary>The session mentions the message carries, derived from its structured mention blocks.</summary>
    public IReadOnlyList<SessionMention> Mentions { get; } = [];

    /// <summary>The orchestration the message was composed with; it is applied when the message is finally sent.</summary>
    public OrchestrationChoice Orchestration { get; }

    /// <summary>
    /// Single-line preview for the chip: collapsed and capped. A receipt another session left here can run to
    /// thousands of characters; the chip is a pill, not the message's archive, and the tooltip keeps the whole text.
    /// </summary>
    public string Preview => ToolRowViewModel.Compact(Text, 120);

    /// <summary>Handed to the running agent already; it leaves for the model at the next tool-batch boundary.</summary>
    public bool IsInterjection { get; }

    /// <summary>The interjection this chip stands for, kept so it can be taken back by identity while it still waits; null for a queued message.</summary>
    public Interjection? Interjection { get; }

    /// <summary>
    /// Both shapes can be taken back and edited while they wait — a queued message leaves the queue, a pending interjection
    /// leaves the running turn's interjection list — and both put their text and attachments back into the composer.
    /// </summary>
    public bool CanWithdraw => !IsInterjection || Interjection is not null;

    public string Label => IsInterjection ? SessionStrings.SessionComposerInterjecting : SessionStrings.SessionComposerQueued;

    public RelayCommand WithdrawCommand { get; }

    public void RefreshText() => OnPropertyChanged(nameof(Label));
}

/// <summary>
/// A message the user composed: its text (possibly empty when something is attached) and its attachments - images,
/// <see cref="FileBlock"/>s and text files inlined as <see cref="TextBlock"/>s, in sending order. It is what the queue, an
/// interjection, a redirect and a refused turn carry, so attachments are never dropped on the way.
/// </summary>
internal sealed record ComposerPrompt(string Text, IReadOnlyList<ContentBlock> Attachments, OrchestrationChoice Orchestration = default)
{
    public static ComposerPrompt FromText(string text) => new(text, []);

    public bool IsEmpty => string.IsNullOrWhiteSpace(Text) && Attachments.Count == 0 && MentionBlocks.Count == 0;

    /// <summary>
    /// The structured mention blocks the user picked in the <c>@</c> picker and that are still in <see cref="Text"/>: file,
    /// skill, session and agent metadata. They travel with the message through the queue, an interjection and a redirect
    /// exactly like its attachments do, and the request projection expands them for the model.
    /// </summary>
    public IReadOnlyList<ContentBlock> MentionBlocks { get; init; } = [];

    /// <summary>The session mentions the message carries, derived from its <see cref="MentionBlocks"/>.</summary>
    public IReadOnlyList<SessionMention> Mentions => SessionMentions(MentionBlocks);

    public static IReadOnlyList<SessionMention> SessionMentions(IReadOnlyList<ContentBlock>? blocks)
    {
        if (blocks is not { Count: > 0 })
        {
            return [];
        }

        List<SessionMention>? mentions = null;
        foreach (var block in blocks)
        {
            if (block is not SessionMentionBlock session)
            {
                continue;
            }

            foreach (var reference in session.Mentions)
            {
                (mentions ??= []).Add(new SessionMention(reference.SessionId, reference.Name, reference.Token));
            }
        }

        return mentions ?? [];
    }

    /// <summary>Whether this message is a receipt another session left here (see <see cref="QueuedMessageViewModel.Receipt"/>).</summary>
    public bool Receipt { get; init; }

    /// <summary>The skill activation this message carries, or null for an ordinary message.</summary>
    public SkillInvocation? Skill { get; init; }

    /// <summary>The synthetic message source (background/subagent/session) this prompt carries; null for user text.</summary>
    public string? SyntheticSource { get; init; }

    /// <summary>The synthetic message's short label.</summary>
    public string? SyntheticDescription { get; init; }
}

/// <summary>
/// One session the composer's <c>@</c> picker offers (forge-app "session mentions"): the sessions an agent-session tab may reach
/// are its root, and a root session's are the agent sessions the user opened under it.
/// </summary>
internal sealed record SessionMentionTarget(string SessionId, string Name);

/// <summary>
/// A session mention the user picked: the token inserted into the draft, the session it names, and the name to show. Only a
/// mention that came from the picker exists as one of these - a typed <c>@name</c> is plain text and authorizes nothing.
/// </summary>
internal sealed record SessionMention(string SessionId, string Name, string Token);

/// <summary>
/// The unsent composer state a replacing view takes over ("continue"): the draft text, the queued messages and the
/// attachments of the draft.
/// </summary>
internal sealed record ComposerCarry(string Draft, IReadOnlyList<ComposerPrompt> Queued, IReadOnlyList<ContentBlock> DraftAttachments)
{
    /// <summary>Picked <c>@</c> mentions the draft carried, restored with its text.</summary>
    public IReadOnlyList<PickedMention> DraftMentions { get; init; } = [];

    /// <summary>Inbox row id of each queued prompt, position-aligned with <see cref="Queued"/>; null for a non-persisted item.</summary>
    public IReadOnlyList<string?>? InboxIds { get; init; }
}

/// <summary>One row of the <c>/</c> or <c>@</c> picker.</summary>
internal sealed class ComposerSuggestionItem : ObservableObject
{
    private readonly string unavailableKey;
    private bool isSelected;

    /// <param name="unavailableKey">The key of the sentence that says why this row cannot be picked; empty when it can.</param>
    public ComposerSuggestionItem(string value, string title, string detail, string badge, string unavailableKey = "")
    {
        Value = value;
        Title = title;
        Detail = detail;
        Badge = badge;
        this.unavailableKey = unavailableKey ?? string.Empty;
    }

    /// <summary>What is inserted after the trigger character.</summary>
    public string Value { get; }

    /// <summary>
    /// The session this row stands for, when the row is one of the <c>@</c> picker's session entries; null for a file or a
    /// slash command. Picking such a row is what turns into an authorization (see <see cref="SessionMention"/>).
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>True for an agent row of the <c>/</c> picker: picking it switches the session's agent.</summary>
    public bool IsAgent { get; init; }

    /// <summary>For an agent row: the agent kind's name; null for the default main agent.</summary>
    public string? AgentName { get; init; }

    /// <summary>True for a prompt-template command: picking it expands the template body instead of inserting <c>/name </c>.</summary>
    public bool IsTemplateCommand { get; init; }

    /// <summary>The command template's body, parsed into editable slots when the row is picked.</summary>
    public string? TemplateBody { get; init; }

    /// <summary>The command template's argument hint, used for the marker words of positional placeholders.</summary>
    public string? ArgumentHint { get; init; }

    /// <summary>The mention category the row picks; null for a slash command, slash skill or slash agent row.</summary>
    public PickedMentionKind? MentionKind { get; init; }

    /// <summary>For a file or directory mention row: the workspace-relative path.</summary>
    public string? FilePath { get; init; }

    /// <summary>The 1-based inclusive line range parsed from a file mention query; zero when none.</summary>
    public int LineStart { get; init; }

    public int LineEnd { get; init; }

    /// <summary>For a skill mention row: the catalog entry's id, display name and SKILL.md path.</summary>
    public string? SkillId { get; init; }

    public string? SkillName { get; init; }

    public string? SkillPath { get; init; }

    public string Title { get; }

    public string Detail { get; }

    public bool HasDetail => Detail.Length > 0;

    public string Badge { get; }

    public bool HasBadge => Badge.Length > 0;

    /// <summary>False for a row this tab cannot use (a skill an agent session may not run); it stays listed so it can be read.</summary>
    public bool IsAvailable => unavailableKey.Length == 0;

    /// <summary>Why the row cannot be picked, resolved on read so it follows the language; null when it can be.</summary>
    public string? UnavailableReason => unavailableKey.Length == 0 ? null : Loc.Instance[unavailableKey];

    public bool IsSelected
    {
        get => isSelected;
        set => Set(ref isSelected, value);
    }
}

/// <summary>The draft text and the selected range after accepting a suggestion or stepping a template slot.</summary>
internal readonly record struct ComposerAcceptResult(string Text, int SelectionStart, int SelectionEnd);

/// <summary>
/// The chat composer's chips and pickers: which agent kind and which model and effort the session's root agent runs
/// with, and the <c>/</c> (commands and skills) and <c>@</c> (workspace files) suggestion lists. A change of agent,
/// model or effort is handed to <paramref name="apply"/> as the root definition for the next turn; the default agent with
/// the configured model and effort hands over null, so a session nobody touched runs exactly as before.
/// <para>The model list skips every model <see cref="AppPreferences.ModelsHidden"/> hides; the model the session is on
/// stays listed (it is the state, not a choice), and a hidden flag raised by the settings page re-filters this list without
/// a restart. Without preferences (a standalone composer) nothing is filtered.</para>
/// </summary>
internal sealed partial class ComposerViewModel : NotifyingObject, IDisposable
{
    private readonly Action<AgentDefinition?, ModelSettings> apply;
    private readonly ComposerPreferences preferences;
    private readonly AppPreferences? appPreferences;
    private string workspace;
    private readonly ProviderServices services;

    /// <summary>The <c>settings.json</c> default of one agent kind, the store the session's hosts resolve their kinds with; null leaves the template's own model.</summary>
    private readonly Func<string, ModelSettings?>? agentDefaults;

    /// <summary>The live catalogue: replaced whole on every provider save, so readers never see a half-applied edit.</summary>
    private ProviderCatalog catalog => services.Catalog;
    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>> fileSource;
    private readonly Func<IReadOnlyList<SlashEntry>> skillSource;
    private readonly Func<PromptTemplateSet> templateSource;
    private PromptTemplateSet? templates;

    /// <summary>The numbered start of the built-in command entries</summary>
    /// <summary>The agent kind the root runs; null is the default main agent.</summary>
    private AgentDefinition? agentKind;

    private List<ComposerOrchestrationOption>? orchestrations;
    private ComposerOrchestrationOption? selectedOrchestration;

    private IReadOnlyList<SlashEntry>? skills;
    private List<SlashEntry>? cachedSlashEntries;
    private PromptTemplateSet? cachedSlashTemplates;
    private IReadOnlyList<SlashEntry>? cachedSlashSkills;
    private int cachedSlashAgentCount = -1;
    private IReadOnlyList<string>? files;
    private IReadOnlyList<string>? fileDirectories;
    private Task? filesLoading;
    private int workspaceGeneration;
    private ComposerToken token = ComposerToken.None;
    private TemplateSlotSession? slotSession;

    /// <summary>The sessions the <c>@</c> picker offers (the root's agent sessions, or the root of an agent-session tab).</summary>
    private IReadOnlyList<SessionMentionTarget> sessionMentions = [];

    /// <summary>
    /// The <c>@</c> mentions the user picked and has not sent yet, with the exact token range in the draft. A mention only
    /// counts while its token is still unchanged at that range, so editing or deleting the text forgets it.
    /// </summary>
    private readonly List<PickedMention> pickedMentions = [];
    private string lastText = string.Empty;
    private int lastCaret;

    /// <summary>
    /// The <c>/Name </c> token the <c>/</c> picker inserted for an agent pick, with its exact range in the draft. Sending
    /// removes that token (the switch happened when the row was picked); <c>/name args</c> typed by hand is never tracked
    /// and stays ordinary message text. Editing or deleting the token forgets it.
    /// </summary>
    private (int Start, int End, string Text)? pickedAgentToken;
    private int selectedSuggestion = -1;
    private bool isSuggestionOpen;

    /// <summary>The token Escape closed; it stays closed until the caret leaves it.</summary>
    private ComposerToken dismissed = ComposerToken.None;

    public ComposerViewModel(
        ProviderServices providers,
        Action<AgentDefinition?, ModelSettings> apply,
        ComposerPreferences preferences,
        string workspace,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? fileSource = null,
        Func<IReadOnlyList<SlashEntry>>? skillSource = null,
        Func<CancellationToken, Task>? modelRefresh = null,
        Func<string?, string?, IReadOnlyList<ThinkingEffort>>? thinkingLevels = null,
        Func<PromptTemplateSet>? templateSource = null,
        IImageCodec? imageCodec = null,
        Func<string?, string?, ModelInputs?>? imageInputs = null,
        Func<string?, string, bool>? wireCarries = null,
        INotifications? notifications = null,
        string? notificationScope = null,
        AppPreferences? appPreferences = null,
        Func<string, ModelSettings?>? agentDefaults = null,
        bool allowAcp = true)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(apply);
        ArgumentNullException.ThrowIfNull(preferences);
        services = providers;
        this.apply = apply;
        this.preferences = preferences;
        this.appPreferences = appPreferences;
        this.agentDefaults = agentDefaults;
        this.workspace = workspace ?? string.Empty;
        this.fileSource = fileSource ?? ListWorkspaceFilesAsync;
        this.skillSource = skillSource ?? DiscoverSkills;
        this.templateSource = templateSource ??
                              (() => new PromptTemplateService(AgentRuntimeServices.UserDirectory()).Resolve(this.workspace));
        this.imageCodec = imageCodec ?? AvaloniaImageCodec.Instance;
        this.imageInputs = imageInputs ??
                           ((modelId, provider) => services.Catalog.MetadataFor(modelId, provider).Capabilities?.Inputs);
        this.wireCarries = wireCarries ?? DefaultWireCarries;
        this.notifications = notifications;
        this.notificationScope = notificationScope ?? string.Empty;
        Attachments = [];
        Files = [];

        // The picker itself is the shared control (the settings page's agent cards mount the same one): it owns the model
        // list, the pins, the reasoning steps and the refresh, and re-reads the hidden set and the catalogue's prices live.
        Picker = new ModelPickerViewModel(
            providers,
            preferences,
            appPreferences,
            modelRefresh,
            thinkingLevels,
            automationId: "composer-model",
            allowAcp: allowAcp,
            refreshStarted: () =>
            {
                workspaceGeneration++;
                skills = null;
                files = null;
                fileDirectories = null;
                filesLoading = null;
                if (orchestrations is not null)
                {
                    // The skills may have changed on disk: rescan (off the UI thread) and keep the current pick where it still exists.
                    _ = LoadWorkflowsAsync();
                }
            });

        var defaultProvider = catalog.Default;
        if (!allowAcp && defaultProvider is not null && !catalog.SelectableOutsideRoot(defaultProvider.Id))
        {
            // A non-root composer never starts on an ACP provider: fall back to the first provider the
            // shared root-only predicate allows outside a root session.
            defaultProvider = catalog.Providers.FirstOrDefault(provider => catalog.SelectableOutsideRoot(provider.Id));
        }

        var initialProvider = defaultProvider?.Id ?? string.Empty;
        var initialModel = defaultProvider?.DefaultModel ?? string.Empty;
        var initialEffort = defaultProvider?.Definition.Thinking ?? ThinkingEffort.Off;
        if (defaultProvider is not null && agentDefaults?.Invoke(AgentIds.Main) is { } main && !string.IsNullOrWhiteSpace(main.Model))
        {
            var mainProvider = main.ProviderId is { Length: > 0 } pinned && catalog.Find(pinned) is not null
                ? pinned
                : Picker.ResolveProviderFor(main.Model) ?? initialProvider;
            if (allowAcp || catalog.SelectableOutsideRoot(mainProvider))
            {
                initialModel = main.Model;
                initialProvider = mainProvider;
                initialEffort = main.Thinking;
            }
        }

        Picker.Initialize(initialModel, initialProvider, initialEffort);
        Picker.SelectionChanged += OnPickerSelectionChanged;
        Picker.PropertyChanged += OnPickerPropertyChanged;
        Suggestions = [];
        Apply();
    }

    /// <summary>The picker behind the toolbar's model chip.</summary>
    internal ModelPickerViewModel Picker { get; }

    /// <summary>Ends the picker's subscriptions; the session that owns the composer calls this from its own dispose.</summary>
    public void Dispose()
    {
        Picker.SelectionChanged -= OnPickerSelectionChanged;
        Picker.PropertyChanged -= OnPickerPropertyChanged;
        Picker.Dispose();
    }

    /// <summary>The kind of agent the session's root runs: null for the default main agent.</summary>
    public string? ActiveAgentName => agentKind?.Name;

    /// <summary>Auto, Direct and the built-in workflow skills: how the next message is orchestrated.</summary>
    public IReadOnlyList<ComposerOrchestrationOption> Orchestrations
    {
        get
        {
            EnsureOrchestrations();
            return orchestrations!;
        }
    }

    /// <summary>The choice for the next message; it returns to Auto once a message has been sent (<see cref="TakeOrchestration"/>).</summary>
    public ComposerOrchestrationOption SelectedOrchestration
    {
        get
        {
            EnsureOrchestrations();
            return selectedOrchestration!;
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            EnsureOrchestrations();
            if (ReferenceEquals(selectedOrchestration, value))
            {
                return;
            }

            selectedOrchestration!.IsSelected = false;
            selectedOrchestration = value;
            value.IsSelected = true;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OrchestrationLabel));
            OnPropertyChanged(nameof(HasOrchestrationOverride));
        }
    }

    /// <summary>The chip text for a non-Auto choice.</summary>
    public string OrchestrationLabel => SelectedOrchestration.Name;

    public bool HasOrchestrationOverride => SelectedOrchestration.Choice.Mode != OrchestrationMode.Auto;

    /// <summary>The choice for the message being sent now; the selection goes back to Auto.</summary>
    public OrchestrationChoice TakeOrchestration()
    {
        if (selectedOrchestration is not { } current)
        {
            return OrchestrationChoice.Auto;
        }

        var choice = current.Choice;
        if (choice.Mode != OrchestrationMode.Auto)
        {
            SelectedOrchestration = orchestrations![0];
        }

        return choice;
    }

    private void EnsureOrchestrations()
    {
        if (orchestrations is not null)
        {
            return;
        }

        // Auto and Direct need nothing from disk, so the popup opens at once; the skills folder scan (disk) follows off the
        // UI thread and adds the workflow rows when it is done.
        InstallOrchestrations([]);
        _ = LoadWorkflowsAsync();
    }

    private async Task LoadWorkflowsAsync()
    {
        var generation = workspaceGeneration;
        var found = await Task.Run(LoadSkills).ConfigureAwait(true);
        if (generation != workspaceGeneration)
        {
            return;
        }

        var workflows = new List<ComposerOrchestrationOption>();
        // Every skill that declares `workflow: true` (FORGE's own and the user's or workspace's); the router and the
        // plan panel's todos rule do not, and a router a user copied over does not become a pick.
        foreach (var skill in found)
        {
            if (skill.IsSkill && skill.IsWorkflow &&
                !string.Equals(skill.Name, OrchestrationPrompt.RouterSkillName, StringComparison.OrdinalIgnoreCase))
            {
                workflows.Add(new ComposerOrchestrationOption(OrchestrationChoice.ForWorkflow(skill.Name), skill.Description));
            }
        }

        if (workflows.Count > 0)
        {
            InstallOrchestrations(workflows);
        }
    }

    /// <summary>Replaces the list with Auto, Direct and <paramref name="workflows"/>, keeping the current pick where it still exists.</summary>
    private void InstallOrchestrations(List<ComposerOrchestrationOption> workflows)
    {
        var list = new List<ComposerOrchestrationOption>(2 + workflows.Count)
        {
            new(OrchestrationChoice.Auto),
            new(OrchestrationChoice.Direct),
        };
        list.AddRange(workflows);
        var keep = selectedOrchestration?.Choice ?? OrchestrationChoice.Auto;
        foreach (var option in list)
        {
            option.Selected += OnOrchestrationSelected;
        }

        var first = orchestrations is null;
        orchestrations = list;
        selectedOrchestration = list.FirstOrDefault(option => option.Choice == keep) ?? list[0];
        selectedOrchestration.IsSelected = true;
        if (!first)
        {
            OnPropertyChanged(nameof(Orchestrations));
            OnPropertyChanged(nameof(SelectedOrchestration));
            OnPropertyChanged(nameof(OrchestrationLabel));
            OnPropertyChanged(nameof(HasOrchestrationOverride));
        }
    }

    private void OnOrchestrationSelected(ComposerOrchestrationOption option) => SelectedOrchestration = option;

    public bool HasModel => Picker.HasModel;

    /// <summary>The visible model rows: the search filter applied, pinned ones first.</summary>
    public RangeObservableCollection<IComposerModelRow> Models => Picker.Models;

    public bool HasNoModels => Picker.HasNoModels;

    public string Model
    {
        get => Picker.Model;
        set => Picker.Model = value;
    }

    /// <summary>The provider of the current model; the session readout prices tokens with it.</summary>
    public string ProviderId => Picker.ProviderId;

    public string ModelLabel => Picker.ModelLabel;

    public string ModelSearch
    {
        get => Picker.ModelSearch;
        set => Picker.ModelSearch = value;
    }

    public ThinkingEffort Effort
    {
        get => Picker.Effort;
        set => Picker.Effort = value;
    }

    /// <summary>The steps the current model accepts, ascending and always starting with off.</summary>
    public IReadOnlyList<ThinkingEffort> EffortSteps => Picker.EffortSteps;

    /// <summary>The step names, one per accepted step, in the picker's own short spelling (this is the capsule's labels).</summary>
    public IReadOnlyList<string> EffortLabels => Picker.EffortLabels;

    /// <summary>Which accepted step is chosen: the capsule's selected segment, two-way with <see cref="Effort"/>.</summary>
    public int EffortIndex
    {
        get => Picker.EffortIndex;
        set => Picker.EffortIndex = value;
    }

    public string EffortName => Picker.EffortName;

    /// <summary>The small bars on the model chip: one per accepted step, lit up to the chosen one.</summary>
    public ObservableCollection<ComposerEffortBarViewModel> EffortBars => Picker.EffortBars;

    /// <summary>The result of the last refresh, written under the model list; empty when there is none.</summary>
    public string? Status => Picker.Status;

    public bool HasStatus => Picker.HasStatus;

    public AsyncRelayCommand RefreshCommand => Picker.RefreshCommand;

    /// <summary>
    /// Drops the cached skill list so the next <c>/</c> reads the session's current set; called when the host's skill snapshot
    /// may have moved (a prompt reload, a source change). The commands and files are untouched.
    /// </summary>
    internal void InvalidateSkills() => skills = null;

    /// <summary>Follows a session whose working directory changed (<c>/cd</c>); cached picker data belongs to the old directory.</summary>
    internal void UpdateWorkspace(string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        if (string.Equals(workspace, workingDirectory, StringComparison.Ordinal))
        {
            return;
        }

        workspace = workingDirectory;
        workspaceGeneration++;
        templates = null;
        skills = null;
        files = null;
        fileDirectories = null;
        filesLoading = null;
        orchestrations = null;
        selectedOrchestration = null;
        ClearSlotSession();
        CloseSuggestions();
    }

    internal Task RefreshAsync(CancellationToken cancellationToken) => Picker.RefreshAsync(cancellationToken);

    /// <summary>
    /// The model chip's whole selection - model, effort, provider and the cap the user pinned for it - as a definition has to
    /// carry it. <see cref="CurrentDefinition"/> builds the root definition around it; an agent-session tab puts it on the kind
    /// its agent chip holds instead (the kind supplies prompt and tools, the model chip the model).
    /// </summary>
    public ModelSettings SelectedModel
    {
        get
        {
            var provider = catalog.Find(Picker.ProviderId);
            // Only a cap the user pinned (per-model modelMeta, else the provider-level figure) may reach the wire: the
            // catalogue's limit is the model's capability and feeds the compaction budget through its own chain, never the
            // request. An unpinned model sends no cap at all and gets the provider's default.
            return new ModelSettings(
                Picker.Model,
                Picker.Effort,
                provider?.WireMaxOutput(Picker.Model),
                Picker.ProviderId);
        }
    }

    /// <summary>
    /// The display name of the provider the picker points at (the id when the catalogue no longer has it): what the resource
    /// window names above the account windows, so the two read as one sentence.
    /// </summary>
    public string ProviderDisplayName => catalog.Find(Picker.ProviderId)?.Definition.DisplayName ?? Picker.ProviderId;

    /// <summary>The definition the root agent should run with, or null for the untouched default.</summary>
    public AgentDefinition? CurrentDefinition()
    {
        var provider = catalog.Find(Picker.ProviderId);
        if (provider is null)
        {
            return null;
        }

        if (agentKind is { } kind)
        {
            return kind with { Model = SelectedModel };
        }

        if (string.Equals(Picker.Model, provider.DefaultModel, StringComparison.Ordinal) &&
            Picker.Effort == provider.Definition.Thinking &&
            string.Equals(provider.Id, catalog.Default?.Id, StringComparison.Ordinal))
        {
            return null;
        }

        return new AgentDefinition("Root", "Main coding agent.", string.Empty, SelectedModel);
    }

    // ---------------------------------------------------------------- suggestions

    public RangeObservableCollection<ComposerSuggestionItem> Suggestions { get; }

    public bool IsSuggestionOpen
    {
        get => isSuggestionOpen;
        private set => Set(ref isSuggestionOpen, value);
    }

    public ComposerTokenKind SuggestionKind => token.Kind;

    public int SelectedSuggestionIndex => selectedSuggestion;

    /// <summary>True while a picked prompt template has editable placeholders.</summary>
    public bool HasSlotSession => slotSession is not null;

    public int SlotIndex => slotSession?.ActiveIndex ?? -1;

    public int SlotCount => slotSession?.Slots.Count ?? 0;

    /// <summary>The pill above the input naming the current placeholder and its keys.</summary>
    public string SlotHintText => slotSession is null
        ? string.Empty
        : SessionStrings.ComposerSlotHint(SlotIndex + 1, SlotCount);

    /// <summary>The draft split into plain, unfilled, filled and active runs for the highlight backdrop; empty without a session.</summary>
    public IReadOnlyList<TemplateSlotSegment> SlotSegments => slotSession is null
        ? []
        : TemplateSlots.Highlight(lastText, slotSession.Slots, slotSession.ActiveIndex);

    /// <summary>Ends the placeholder session, leaving the draft text exactly as it is.</summary>
    public void ClearSlotSession()
    {
        if (slotSession is null)
        {
            return;
        }

        slotSession = null;
        NotifySlotChanged();
    }

    /// <summary>
    /// Re-tracks a template's slots and picked mentions through a text edit. A wholesale replacement ends the slot
    /// session instead of tracking a meaningless set of ranges.
    /// </summary>
    private void TrackTextChange(string incoming, int caret)
    {
        if (string.Equals(lastText, incoming, StringComparison.Ordinal))
        {
            lastCaret = caret;
            return;
        }

        var hadSlotSession = slotSession is not null;
        if (slotSession is not null)
        {
            slotSession = TemplateSlots.ApplyEdit(lastText, incoming, caret, slotSession);
        }

        var before = pickedMentions.Count;
        ComposerMentions.Reconcile(pickedMentions, lastText, incoming);
        if (pickedMentions.Count != before)
        {
            NotifyPickedMentionsChanged();
        }

        ReconcilePickedAgentToken(lastText, incoming);
        lastText = incoming;
        lastCaret = caret;
        if (hadSlotSession)
        {
            NotifySlotChanged();
        }
    }

    /// <summary>
    /// Marks the active slot edited when text input replaces its selection with the same text (plain markers have no
    /// delimiters, so typing the keyword verbatim leaves the draft text unchanged while still filling the slot).
    /// </summary>
    internal void MarkSlotTyped(int selectionStart, int selectionEnd, string? inputText)
    {
        if (slotSession is null || string.IsNullOrEmpty(inputText)
            || slotSession.ActiveIndex < 0 || slotSession.ActiveIndex >= slotSession.Slots.Count)
        {
            return;
        }

        var start = Math.Min(selectionStart, selectionEnd);
        var end = Math.Max(selectionStart, selectionEnd);
        var slot = slotSession.Slots[slotSession.ActiveIndex];
        if (slot.Start != start || slot.End != end || end > lastText.Length
            || !string.Equals(lastText[slot.Start..slot.End], inputText, StringComparison.Ordinal))
        {
            return;
        }

        var slots = slotSession.Slots.ToArray();
        slots[slotSession.ActiveIndex] = slots[slotSession.ActiveIndex] with { Filled = true, Edited = true };
        slotSession = slotSession with { Slots = slots };
        NotifySlotChanged();
    }

    /// <summary>
    /// Moves the template placeholder selection to the next (or previous, with <paramref name="direction"/> -1) slot,
    /// mirroring an edited slot's text into its group. Returns the new text and selected range, or null when no session
    /// is active.
    /// </summary>
    public ComposerAcceptResult? StepSlot(string? text, int caret, int direction)
    {
        if (slotSession is null)
        {
            return null;
        }

        var incoming = text ?? string.Empty;
        TrackTextChange(incoming, caret);
        if (slotSession is null)
        {
            return null;
        }

        var transition = TemplateSlots.Step(incoming, slotSession, direction);
        slotSession = transition.Session;
        ReconcilePickedAgentToken(lastText, transition.Value);
        lastText = transition.Value;
        lastCaret = transition.SelectionEnd;
        NotifySlotChanged();
        return new ComposerAcceptResult(transition.Value, transition.SelectionStart, transition.SelectionEnd);
    }

    /// <summary>
    /// The draft as it will be sent while a template-slot session is active: repeated groups mirrored and untouched
    /// markers stripped. Unchanged when no session is active; does not end the session.
    /// </summary>
    internal string FinalizeSlotText(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return slotSession is null ? raw : TemplateSlots.Finalize(raw, slotSession);
    }

    /// <summary>Ends the template-slot session once its finalized text was accepted for sending.</summary>
    internal void EndSlotSession(string finalized)
    {
        ArgumentNullException.ThrowIfNull(finalized);
        if (slotSession is null)
        {
            return;
        }

        slotSession = null;
        ReconcilePickedAgentToken(lastText, finalized);
        lastText = finalized;
        lastCaret = finalized.Length;
        NotifySlotChanged();
    }

    /// <summary>
    /// Maps the picked agent token through a draft edit: an edit before it shifts its range, an edit after it leaves it
    /// alone, and an edit intersecting it or changing its text forgets it.
    /// </summary>
    private void ReconcilePickedAgentToken(string oldText, string newText)
    {
        if (pickedAgentToken is not { } token || string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return;
        }

        var prefix = 0;
        var limit = Math.Min(oldText.Length, newText.Length);
        while (prefix < limit && oldText[prefix] == newText[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < limit - prefix
               && oldText[oldText.Length - 1 - suffix] == newText[newText.Length - 1 - suffix])
        {
            suffix++;
        }

        var oldEditEnd = oldText.Length - suffix;
        var delta = newText.Length - oldText.Length;
        if (oldEditEnd > token.Start && prefix < token.End)
        {
            pickedAgentToken = null;
            return;
        }

        var start = oldEditEnd <= token.Start ? token.Start + delta : token.Start;
        var end = oldEditEnd <= token.Start ? token.End + delta : token.End;
        pickedAgentToken = start >= 0 && end <= newText.Length
                           && string.Equals(newText[start..end], token.Text, StringComparison.Ordinal)
            ? (start, end, token.Text)
            : null;
    }

    private void NotifySlotChanged()
    {
        OnPropertyChanged(nameof(HasSlotSession));
        OnPropertyChanged(nameof(SlotIndex));
        OnPropertyChanged(nameof(SlotCount));
        OnPropertyChanged(nameof(SlotHintText));
        OnPropertyChanged(nameof(SlotSegments));
    }

    /// <summary>Re-reads the token under the caret and refills the picker; called on every text or caret change.</summary>
    public void UpdateSuggestions(string? text, int caret)
    {
        var incoming = text ?? string.Empty;
        TrackTextChange(incoming, caret);
        var previous = token;
        token = ComposerSuggestions.FindToken(lastText, caret);
        if (token.Kind == ComposerTokenKind.Slash && (previous.Kind != ComposerTokenKind.Slash || previous.Start != token.Start))
        {
            // A new slash token: pick up commands edited since the popup last opened.
            templates = null;
        }

        if (token.Kind == ComposerTokenKind.None)
        {
            dismissed = ComposerToken.None;
            if (Suggestions.Count == 0 && !IsSuggestionOpen)
            {
                if (previous.Kind != ComposerTokenKind.None)
                {
                    OnPropertyChanged(nameof(SuggestionKind));
                }

                return;
            }
        }
        else if (token.Start != dismissed.Start || token.Kind != dismissed.Kind)
        {
            dismissed = ComposerToken.None;
        }
        else
        {
            CloseSuggestions();
            return;
        }

        if (previous.Kind != token.Kind)
        {
            OnPropertyChanged(nameof(SuggestionKind));
        }

        var items = new List<ComposerSuggestionItem>();
        switch (token.Kind)
        {
            case ComposerTokenKind.Slash:
                skills ??= LoadSkills();
                foreach (var entry in ComposerSuggestions.FilterSlash(SlashEntries(), token.Query))
                {
                    if (entry.IsAgent)
                    {
                        items.Add(new ComposerSuggestionItem(
                            entry.Name,
                            "/" + entry.Name,
                            entry.Description,
                            SessionStrings.SessionComposerAgent)
                        {
                            IsAgent = true,
                            AgentName = entry.AgentName,
                        });
                        continue;
                    }

                    items.Add(new ComposerSuggestionItem(
                        entry.Name,
                        "/" + entry.Name,
                        entry.Description,
                        entry.IsSkill ? SessionStrings.SessionComposerSkill : SessionStrings.SessionComposerCommand)
                    {
                        IsTemplateCommand = !entry.IsSkill && entry.TemplateBody is not null,
                        TemplateBody = entry.TemplateBody,
                        ArgumentHint = entry.ArgumentHint,
                    });
                }

                break;
            case ComposerTokenKind.Mention:
                // The "sessions" group: what may be addressed at all (forge-core "session messaging" - only a mention picked here
                // authorizes; typed text does not). Sessions come first so a session and an agent sharing a name keep the
                // session row preselected, like the old session-only picker did.
                foreach (var target in ComposerSuggestions.FilterSessions(sessionMentions, token.Query))
                {
                    items.Add(new ComposerSuggestionItem(
                        target.Name,
                        target.Name,
                        string.Empty,
                        AgentSessionStrings.AgentSessionMentionBadge)
                    {
                        SessionId = target.SessionId,
                        MentionKind = PickedMentionKind.Session,
                    });
                }

                var (fileQuery, lineStart, lineEnd) = ComposerMentions.ParseFileQuery(token.Query);
                if (files is null)
                {
                    filesLoading ??= LoadFilesAsync();
                    if (files is not null)
                    {
                        // The list was already at hand and the load has refilled the picker.
                        return;
                    }
                }
                else
                {
                    fileDirectories ??= ComposerSuggestions.DirectoriesOf(files);
                    foreach (var entry in ComposerSuggestions.FilterMentionPaths(files, fileDirectories, fileQuery))
                    {
                        var slash = entry.Path.LastIndexOf('/');
                        items.Add(new ComposerSuggestionItem(
                            entry.IsDirectory
                                ? entry.Path
                                : ComposerMentions.FormatFileValue(entry.Path, lineStart, lineEnd),
                            slash < 0 ? entry.Path : entry.Path[(slash + 1)..],
                            slash < 0 ? string.Empty : entry.Path[..slash],
                            string.Empty)
                        {
                            MentionKind = PickedMentionKind.File,
                            FilePath = entry.Path,
                            LineStart = entry.IsDirectory ? 0 : lineStart,
                            LineEnd = entry.IsDirectory ? 0 : lineEnd,
                        });
                    }
                }

                skills ??= LoadSkills();
                foreach (var entry in ComposerSuggestions.FilterSkills(skills, token.Query))
                {
                    items.Add(new ComposerSuggestionItem(
                        entry.Id,
                        entry.Name,
                        entry.Description,
                        SessionStrings.SessionComposerSkill)
                    {
                        MentionKind = PickedMentionKind.Skill,
                        SkillId = entry.Id,
                        SkillName = entry.Name,
                        SkillPath = entry.Path,
                    });
                }

                foreach (var agent in ComposerSuggestions.FilterAgents(SubagentKinds(), token.Query))
                {
                    items.Add(new ComposerSuggestionItem(
                        agent.Name,
                        agent.Name,
                        agent.Description,
                        SessionStrings.SessionComposerAgent)
                    {
                        MentionKind = PickedMentionKind.Agent,
                        AgentName = agent.Name,
                    });
                }

                break;
        }

        if (items.Count == 0 && Suggestions.Count == 0)
        {
            Select(-1);
            IsSuggestionOpen = false;
            return;
        }

        Suggestions.ReplaceAll(items);
        Select(FirstAvailable(items));
        IsSuggestionOpen = items.Count > 0;
    }

    /// <summary>The row the picker highlights when it opens, or -1: a greyed row is listed but never preselected.</summary>
    private static int FirstAvailable(List<ComposerSuggestionItem> items)
    {
        for (var index = 0; index < items.Count; index++)
        {
            if (items[index].IsAvailable)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>Moves the highlighted row by <paramref name="delta"/>, wrapping around and skipping greyed rows.</summary>
    public void MoveSelection(int delta)
    {
        if (Suggestions.Count == 0)
        {
            return;
        }

        var count = Suggestions.Count;
        var index = selectedSuggestion < 0 ? (delta < 0 ? 0 : -1) : selectedSuggestion;
        for (var step = 0; step < count; step++)
        {
            index = ((index + delta) % count + count) % count;
            if (Suggestions[index].IsAvailable)
            {
                Select(index);
                return;
            }
        }
    }

    /// <summary>
    /// The draft with the highlighted (or the given) entry inserted in place of the token, plus the new caret; null when
    /// the picker is closed. Closes the picker.
    /// </summary>
    public ComposerAcceptResult? Accept(ComposerSuggestionItem? item = null)
    {
        item ??= selectedSuggestion >= 0 && selectedSuggestion < Suggestions.Count ? Suggestions[selectedSuggestion] : null;
        if (!IsSuggestionOpen || item is null || !item.IsAvailable || token.Kind == ComposerTokenKind.None)
        {
            return null;
        }

        if (token.Kind == ComposerTokenKind.Slash && item.IsTemplateCommand && item.TemplateBody is { } templateBody)
        {
            var parsed = TemplateSlots.Parse(templateBody, item.ArgumentHint);
            var transition = TemplateSlots.Begin(parsed);
            var previousText = lastText;
            slotSession = transition.Session;
            pickedAgentToken = null;
            lastText = transition.Value;
            lastCaret = transition.SelectionEnd;
            var before = pickedMentions.Count;
            ComposerMentions.Reconcile(pickedMentions, previousText, transition.Value);
            if (pickedMentions.Count != before)
            {
                NotifyPickedMentionsChanged();
            }

            CloseSuggestions();
            NotifySlotChanged();
            return new ComposerAcceptResult(transition.Value, transition.SelectionStart, transition.SelectionEnd);
        }

        ClearSlotSession();
        var oldText = lastText;
        if (item.IsAgent)
        {
            // Picking an agent switches the root agent; the token stays in the draft as `/Name ` so the choice remains
            // visible, and the send strips that picked token again so only the message after it goes out.
            SwitchAgent(item.AgentName);
        }

        var result = ComposerSuggestions.Apply(oldText, token, item.Value);
        ReconcilePickedAgentToken(oldText, result.Text);
        if (item.IsAgent)
        {
            pickedAgentToken = (token.Start, result.Caret, result.Text[token.Start..result.Caret]);
        }

        lastText = result.Text;
        lastCaret = result.Caret;
        var mentionsBefore = pickedMentions.Count;
        ComposerMentions.Reconcile(pickedMentions, oldText, result.Text);
        if (pickedMentions.Count != mentionsBefore)
        {
            NotifyPickedMentionsChanged();
        }

        if (item.MentionKind is { } kind)
        {
            // Only a row picked here becomes a structured mention: the token it inserts is plain text in the draft, and
            // the exact range is what keeps it tied to this pick when the draft is edited.
            var tokenText = "@" + item.Value;
            var start = token.Start;
            var end = start + tokenText.Length;
            pickedMentions.RemoveAll(mention => mention.Start < end && mention.End > start);
            pickedMentions.Add(CreatePickedMention(kind, item, start, end, tokenText));
            pickedMentions.Sort(static (left, right) => left.Start.CompareTo(right.Start));
            NotifyPickedMentionsChanged();
        }

        CloseSuggestions();
        return new ComposerAcceptResult(result.Text, result.Caret, result.Caret);
    }

    private static PickedMention CreatePickedMention(
        PickedMentionKind kind,
        ComposerSuggestionItem item,
        int start,
        int end,
        string tokenText)
    {
        switch (kind)
        {
            case PickedMentionKind.Session:
                return new PickedMention(kind, start, end, tokenText, item.SessionId ?? item.Value, item.Title);
            case PickedMentionKind.File:
            {
                var path = item.FilePath ?? item.Value;
                return new PickedMention(kind, start, end, tokenText, path, path, item.LineStart, item.LineEnd, path);
            }
            case PickedMentionKind.Skill:
                return new PickedMention(
                    kind,
                    start,
                    end,
                    tokenText,
                    item.SkillId ?? item.Value,
                    item.SkillName ?? item.Title,
                    Path: item.SkillPath);
            case PickedMentionKind.Agent:
                return new PickedMention(kind, start, end, tokenText, item.AgentName ?? item.Value, item.AgentName ?? item.Title);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    /// <summary>
    /// Switches the root agent kind to <paramref name="name"/> (null or empty restores the default main agent). An agent's
    /// configured model moves the model chip with it; the choice reaches the session through <see cref="Apply"/>.
    /// </summary>
    internal void SwitchAgent(string? name)
    {
        var agents = AvailableAgents();
        AgentDefinition? next = string.IsNullOrWhiteSpace(name)
            ? null
            : AgentCatalogue.Find(agents, name);
        if (next is null && !string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        agentKind = next;
        if (next is not null)
        {
            FollowKindModel(next);
        }
        else if (agentDefaults?.Invoke(AgentIds.Main) is { } main && !string.IsNullOrWhiteSpace(main.Model))
        {
            FollowKindModel(new AgentDefinition("Main", string.Empty, string.Empty, main));
        }

        OnPropertyChanged(nameof(ActiveAgentName));
        Apply();
    }

    /// <summary>Restores the kind a stored main session was left on without requiring the slash picker's template read.</summary>
    internal void RestoreAgentKind(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            agentKind = null;
            OnPropertyChanged(nameof(ActiveAgentName));
            return;
        }

        var found = AgentCatalogue.Find(AvailableAgents(), name);
        if (found is null)
        {
            return;
        }

        SwitchAgent(found.Name);
    }

    /// <summary>The agent kinds offered by the <c>/</c> picker (built-ins and user agents), with their configured models.</summary>
    internal IReadOnlyList<AgentDefinition> AvailableAgents() =>
        AgentCatalogue.Resolve(ResolveTemplates(), agentDefaults);

    /// <summary>The sub-agent kinds the <c>@</c> picker offers: every kind except the primary main agent.</summary>
    private IReadOnlyList<AgentDefinition> SubagentKinds()
    {
        var agents = AvailableAgents();
        List<AgentDefinition>? kinds = null;
        foreach (var agent in agents)
        {
            if (string.Equals(agent.Name, AgentIds.Main, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            (kinds ??= []).Add(agent);
        }

        return kinds ?? [];
    }

    /// <summary>How many picked <c>@</c> mentions the draft carries (the input area hints at them until they are sent).</summary>
    public int PickedMentionCount => pickedMentions.Count;

    public bool HasPickedMentions => pickedMentions.Count > 0;

    /// <summary>The hint under the input naming how many structured <c>@</c> mentions the draft carries.</summary>
    public string PickedMentionHint =>
        pickedMentions.Count == 0 ? string.Empty : SessionStrings.ComposerPickedMentions(pickedMentions.Count);

    /// <summary>
    /// Replaces the sessions the <c>@</c> picker offers; the popup refills at once when it is open on a mention token, so a
    /// session that appeared or vanished shows without the user retyping the <c>@</c>.
    /// </summary>
    public void SetSessionMentions(IReadOnlyList<SessionMentionTarget> targets)
    {
        sessionMentions = targets ?? [];
        if (token.Kind == ComposerTokenKind.Mention)
        {
            UpdateSuggestions(lastText, lastCaret);
        }
    }

    /// <summary>
    /// The session mentions the outgoing message still carries: the picked state is reconciled against <paramref name="text"/>
    /// using exact ranges (a token the user deleted or edited away is dropped), the session mentions are returned for the
    /// delivery obligation, and the pending picks are cleared because this message is what carries them.
    /// </summary>
    public IReadOnlyList<SessionMention> TakeMentions(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ReconcileMentions(text);
        if (pickedMentions.Count == 0)
        {
            return [];
        }

        List<SessionMention> taken = [];
        foreach (var mention in pickedMentions)
        {
            if (mention.Kind == PickedMentionKind.Session)
            {
                taken.Add(new SessionMention(mention.Id, mention.Name, mention.Token));
            }
        }

        pickedMentions.Clear();
        NotifyPickedMentionsChanged();
        return taken;
    }

    /// <summary>Closes the picker; <paramref name="dismissed"/> (Escape) keeps it closed while the caret stays in the token.</summary>
    public void CloseSuggestions(bool dismissed = false)
    {
        if (dismissed)
        {
            this.dismissed = token;
        }

        token = ComposerToken.None;
        Suggestions.Clear();
        selectedSuggestion = -1;
        IsSuggestionOpen = false;
    }

    public void RefreshText()
    {
        if (orchestrations is not null)
        {
            foreach (var option in orchestrations)
            {
                option.RefreshText();
            }

            OnPropertyChanged(nameof(OrchestrationLabel));
        }

        RefreshImageText();
        Picker.RefreshText();
        if (slotSession is not null)
        {
            OnPropertyChanged(nameof(SlotHintText));
        }
    }

    private void Select(int index)
    {
        selectedSuggestion = index;
        for (var i = 0; i < Suggestions.Count; i++)
        {
            Suggestions[i].IsSelected = i == index;
        }

        OnPropertyChanged(nameof(SelectedSuggestionIndex));
    }

    /// <summary>
    /// The text to send for <paramref name="text"/>: the command body with arguments filled in when it is
    /// <c>/name args</c> for a known command, otherwise the text unchanged.
    /// </summary>
    public string ExpandCommand(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        return ResolveTemplates().TryExpandCommand(text, out var expanded) ? expanded : text;
    }

    /// <summary>
    /// Resolves <c>/skill-name args</c> to the skill's full <c>SKILL.md</c> text; null when the slash name is a command,
    /// an agent, an unknown name or ordinary text. The lookup is the picker's own list, so a skill shadowed by a same-named
    /// command or agent cannot be invoked this way.
    /// </summary>
    internal SkillInvocation? MatchSkillInvocation(string text)
    {
        if (!ComposerSuggestions.TryReadCommand(text, out var name, out var arguments))
        {
            return null;
        }

        skills ??= LoadSkills();
        foreach (var entry in SlashEntries())
        {
            if (!entry.IsSkill || !string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry.Path.Length == 0)
            {
                AppLogs.Session.ZLogWarning($"skill '{entry.Name}' has no file to read; sending the draft as ordinary text");
                return null;
            }

            string body;
            try
            {
                body = File.ReadAllText(entry.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                AppLogs.Session.ZLogWarning($"skill '{entry.Name}' could not be read; sending the draft as ordinary text: {exception.Message}");
                return null;
            }

            return new SkillInvocation(entry.Name, body, arguments, text.Trim());
        }

        return null;
    }

    /// <summary>
    /// Removes the <c>/Name </c> token the <c>/</c> picker inserted for an agent pick from <paramref name="text"/> and
    /// returns the message the user wrote around it, or null when no picked agent token still stands unchanged at its
    /// tracked range. Only a picked token is removed: <c>/name args</c> typed by hand is ordinary message text.
    /// </summary>
    internal string? StripPickedAgentToken(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (pickedAgentToken is not { } token
            || token.End > text.Length
            || !string.Equals(text[token.Start..token.End], token.Text, StringComparison.Ordinal))
        {
            pickedAgentToken = null;
            return null;
        }

        pickedAgentToken = null;
        return text[..token.Start] + text[token.End..];
    }

    /// <summary>Commands first, then skills; a skill sharing a command's name is hidden. Agent kinds are listed among them.</summary>
    private List<SlashEntry> SlashEntries()
    {
        var resolved = ResolveTemplates();
        var agents = AvailableAgents();
        if (cachedSlashEntries is not null
            && ReferenceEquals(cachedSlashTemplates, resolved)
            && ReferenceEquals(cachedSlashSkills, skills)
            && cachedSlashAgentCount == agents.Count)
        {
            return cachedSlashEntries;
        }

        var commands = resolved.Commands;
        var entries = new List<SlashEntry>(commands.Count + agents.Count + (skills?.Count ?? 0) + 4);
        var names = new HashSet<string>(StringComparer.Ordinal);

        // Built-ins: /compact, /cd and /shell are handled by the session, never sent; they shadow same-named templates.
        const string compact = "compact";
        const string cd = "cd";
        const string shell = "shell";
        names.Add(compact);
        names.Add(cd);
        names.Add(shell);
        entries.Add(new SlashEntry(compact, CompactionStrings.CompactionCommandDescription, IsSkill: false));
        entries.Add(new SlashEntry(cd, SessionStrings.SessionComposerCommandCd, IsSkill: false));
        entries.Add(new SlashEntry(shell, SessionStrings.SessionComposerCommandShell, IsSkill: false));
        foreach (var command in commands)
        {
            if (!names.Add(command.Name))
            {
                continue;
            }

            var description = string.IsNullOrWhiteSpace(command.ArgumentHint)
                ? command.Description
                : command.ArgumentHint + "  " + command.Description;
            entries.Add(new SlashEntry(command.Name, description, IsSkill: false)
            {
                TemplateBody = command.Body,
                ArgumentHint = command.ArgumentHint,
            });
        }

        // Agents switch the current main session's root agent; a default entry returns it to the main agent.
        if (names.Add("main"))
        {
            entries.Add(new SlashEntry("main", SessionStrings.SessionComposerAgentMainDescription, IsSkill: false, IsAgent: true, AgentName: null));
        }

        foreach (var agent in agents)
        {
            if (names.Add(agent.Name))
            {
                entries.Add(new SlashEntry(agent.Name, agent.Description, IsSkill: false, IsAgent: true, AgentName: agent.Name));
            }
        }

        foreach (var skill in skills ?? [])
        {
            if (!names.Contains(skill.Name))
            {
                entries.Add(skill);
            }
        }

        cachedSlashEntries = entries;
        cachedSlashTemplates = resolved;
        cachedSlashSkills = skills;
        cachedSlashAgentCount = agents.Count;
        return entries;
    }

    // Same approach as skill discovery: a small synchronous read of a few files, kept off the per-keystroke path by the cache.
    private PromptTemplateSet ResolveTemplates()
    {
        if (templates is { } cached)
        {
            return cached;
        }

        try
        {
            templates = templateSource();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            templates = PromptTemplateSet.BuiltIn();
        }

        return templates;
    }

    private IReadOnlyList<SlashEntry> DiscoverSkills() =>
        SkillCatalog.Discover(SkillSources.Resolve(
            workspace,
            AgentRuntimeServices.UserDirectory(),
            AgentRuntimeServices.ProductSkillsDirectory,
            appPreferences?.SkillImports)).Skills;

    private IReadOnlyList<SlashEntry> LoadSkills()
    {
        try
        {
            return skillSource();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    private async Task LoadFilesAsync()
    {
        var generation = workspaceGeneration;
        IReadOnlyList<string> loaded;
        try
        {
            loaded = await fileSource(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or
                                              ArgumentException or GitException)
        {
            loaded = [];
        }

        if (generation != workspaceGeneration)
        {
            return;
        }

        files = loaded;
        fileDirectories = ComposerSuggestions.DirectoriesOf(loaded);
        filesLoading = null;
        if (token.Kind == ComposerTokenKind.Mention)
        {
            UpdateSuggestions(lastText, lastCaret);
        }
    }

    private async Task<IReadOnlyList<string>> ListWorkspaceFilesAsync(CancellationToken ct)
    {
        if (workspace.Length == 0)
        {
            return [];
        }

        var index = await Task.Run(() => FileIndex.BuildAsync(workspace, new GitCli(), ct), ct).ConfigureAwait(false);
        return index.Files;
    }

    // ---------------------------------------------------------------- agent, model and effort

    /// <summary>
    /// Moves the model chip onto the model the kind is configured with: an agent-session tab runs a fixed kind, so it starts
    /// on that kind's model (forge-app "Agent 会话"). Run once per tab, by the view that created it; a model the user picks
    /// afterwards stays. A kind left on the <c>default</c> placeholder (nothing resolved it) keeps the session's model.
    /// </summary>
    internal void FollowKindModel(AgentDefinition kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (!catalog.IsConfigured)
        {
            return;
        }

        var configured = kind.Model;
        if (!string.IsNullOrWhiteSpace(configured.Model) &&
            !string.Equals(configured.Model, AgentCatalogue.ConfiguredModelPlaceholder, StringComparison.OrdinalIgnoreCase))
        {
            // The resolved default names the provider its settings entry pins, and the host routes the request by it, so the chip
            // follows that provider instead of whichever connected provider happens to list the model first.
            var provider = configured.ProviderId is { Length: > 0 } pinned && catalog.Find(pinned) is not null
                ? pinned
                : Picker.ResolveProviderFor(configured.Model) ?? Picker.ProviderId;
            Picker.SwitchModel(configured.Model, provider);
        }

        // The kind's configured reasoning step moves with its model, clamped to what the model accepts.
        Effort = configured.Thinking;
    }

    /// <summary>
    /// Puts a reopened session's chip back where it was left: the model, its provider and the reasoning step. The provider that
    /// served the model wins when it still lists it; otherwise the first configured provider that does serves it. Nothing moves
    /// when no configured provider offers the model any more (the provider was removed or renamed since) - a chip naming a model
    /// nobody serves would fail the next turn - and the caller then falls back to the session's own last recorded turn. The
    /// reasoning step is applied after the model, because the steps a model accepts are only known once it is selected.
    /// </summary>
    /// <param name="model">The model the session was left on.</param>
    /// <param name="provider">The provider that served it.</param>
    /// <param name="effort">The reasoning step, when one was recorded; the current one stays otherwise.</param>
    /// <returns>False when no configured provider could serve the model, so the caller can try its fallback.</returns>
    internal bool RestoreSessionModel(string model, string? provider, ThinkingEffort? effort = null)
    {
        if (!catalog.IsConfigured || model.Length == 0)
        {
            return false;
        }

        var resolved = provider is { Length: > 0 } recorded
            && catalog.Find(recorded) is { } serving
            && serving.Models.Contains(model, StringComparer.Ordinal)
                ? recorded
                : Picker.ResolveProviderFor(model);
        if (resolved is null)
        {
            return false;
        }

        // The same path a pick takes, so the next turn runs on the restored model and the strip prices with it.
        if (Picker.SwitchModel(model, resolved))
        {
            Apply();
        }

        // The step goes on after the model: the setter clamps it to the steps the restored model accepts, which are only
        // known once the switch re-read them.
        if (effort is { } step)
        {
            Effort = step;
        }

        return true;
    }

    /// <summary>The user moved the model or the reasoning step in the picker: the next turn runs on it.</summary>
    private void OnPickerSelectionChanged(object? sender, EventArgs e) => Apply();

    /// <summary>
    /// Re-raises the picker's property changes for this view model's own bindings, and re-reads the image gate whenever the
    /// accepted step set was rebuilt (a model switch, a catalogue change or a refresh).
    /// </summary>
    private void OnPickerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModelPickerViewModel.EffortSteps))
        {
            RefreshImageGate();
        }

        if (e.PropertyName is not null)
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    private void Apply() => apply(CurrentDefinition(), SelectedModel);
}
