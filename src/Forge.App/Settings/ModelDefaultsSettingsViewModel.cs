using System.Collections.ObjectModel;
using System.Globalization;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.App.Prompts;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Providers;

namespace Forge.App.Settings;

/// <summary>
/// The block of the <c>agents</c> page that sets a conversation up before it starts: the global default context window,
/// the compaction settings (plus their hidden summary-model default) and each built-in agent's model and thinking effort.
/// <para>
/// It lives here rather than on the provider page because neither describes a provider: the window is a default
/// for every model the catalogue resolves, and the agent rows name a
/// <c>提供商 · 模型</c> pair that may come from any connected provider. The provider page keeps what is about providers —
/// the model catalog, the connected list and the built-in vendors.
/// </para>
/// <para>
/// The provider catalogue is read live: the page re-reads the rows when the catalogue changes, so a provider added or removed
/// elsewhere reaches the model combos without a restart. Writes go through the same stores the session runtimes read, so a
/// saved default applies to the next session.
/// </para>
/// </summary>
internal sealed class ModelDefaultsSettingsViewModel : NotifyingObject, IDisposable
{
    private readonly ProviderServices services;
    private readonly AgentDefaultsStore agentDefaults;
    private readonly CompactionSettingsStore compactionSettings;
    private readonly PromptTemplateService promptTemplates;
    private readonly AppPreferences? preferences;
    private readonly ComposerPreferences composerPreferences;
    private readonly Action<Action> post;

    /// <summary>The thread the section was built on (the UI thread); a catalogue notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    private string defaultContextWindowText = string.Empty;
    private string? agentsProblem;
    private CompactionSettings compaction = CompactionSettings.Default;
    private string compactionKeepTokensText = CompactionSettings.DefaultKeepTokens.ToString(CultureInfo.InvariantCulture);
    private string compactionBufferText = string.Empty;
    private string? compactionProblem;
    private AgentDefaultsRowViewModel compactionModelRow;
    private bool disposed;

    public ModelDefaultsSettingsViewModel(
        ProviderServices services,
        AgentDefaultsStore? agentDefaults = null,
        PromptTemplateService? promptTemplates = null,
        Action<Action>? post = null,
        AppPreferences? preferences = null,
        ComposerPreferences? composerPreferences = null,
        CompactionSettingsStore? compactionSettings = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        this.agentDefaults = agentDefaults ?? new AgentDefaultsStore(services.Store.SettingsPath);
        this.compactionSettings = compactionSettings ?? new CompactionSettingsStore(services.Store.SettingsPath);
        this.promptTemplates = promptTemplates ?? new PromptTemplateService(AgentRuntimeServices.UserDirectory());
        this.preferences = preferences;
        // The same pinned-models list the composer's picker writes: a pin toggled on a card is the pin the toolbar sees.
        this.composerPreferences = composerPreferences ?? ComposerPreferences.Shared;
        this.post = post ?? (static action => action());

        ApplyCompactionSettings(this.compactionSettings.Current);
        compactionModelRow = CreateRow(AgentIds.Compaction, CompactionStrings.CompactionSettingsSummaryModel);

        services.Changed += OnProvidersChanged;
        this.promptTemplates.Changed += OnPromptTemplatesChanged;

        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    public string DefaultContextWindowLabel => ProviderStrings.ProvidersDefaultsContextWindow;

    public string DefaultContextWindowHint => ProviderStrings.ProvidersDefaultsContextWindowHint;

    /// <summary>
    /// The global context window, as text while it is being typed: a token count, or a share of each model's own window
    /// such as <c>50%</c>. Empty means "use each model's catalog value"; the commit parses it and re-saves the section, so
    /// an invalid entry is reported instead of clearing the setting.
    /// </summary>
    public string DefaultContextWindowText
    {
        get => defaultContextWindowText;
        set => Set(ref defaultContextWindowText, value ?? string.Empty);
    }

    /// <summary>Why the last window or agent-default write was refused; null when it succeeded or nothing was written yet.</summary>
    public string? Problem
    {
        get => agentsProblem;
        private set => SetAndNotify(ref agentsProblem, value, nameof(HasProblem));
    }

    public bool HasProblem => Problem is { Length: > 0 };

    /// <summary>The built-in agent defaults: main plus the four built-in kinds, then the user's agents.</summary>
    public ObservableCollection<AgentDefaultsRowViewModel> AgentRows { get; } = [];

    /// <summary>The hidden compaction agent's model picker; unset follows the session model.</summary>
    public AgentDefaultsRowViewModel CompactionModelRow => compactionModelRow;

    /// <summary>Why the last compaction-settings write or text commit was refused; null when it succeeded.</summary>
    public string? CompactionProblem
    {
        get => compactionProblem;
        private set => SetAndNotify(ref compactionProblem, value, nameof(HasCompactionProblem));
    }

    public bool HasCompactionProblem => CompactionProblem is { Length: > 0 };

    public bool CompactionAuto
    {
        get => compaction.Auto;
        set
        {
            if (compaction.Auto == value)
            {
                return;
            }

            SaveCompaction(compaction with { Auto = value });
        }
    }

    public bool CompactionBackground
    {
        get => compaction.Background;
        set
        {
            if (compaction.Background == value)
            {
                return;
            }

            SaveCompaction(compaction with { Background = value });
        }
    }

    public bool CompactionIdleCompaction
    {
        get => compaction.IdleCompaction;
        set
        {
            if (compaction.IdleCompaction == value)
            {
                return;
            }

            SaveCompaction(compaction with { IdleCompaction = value });
        }
    }

    public bool CompactionJobs
    {
        get => compaction.CompactionJobs;
        set
        {
            if (compaction.CompactionJobs == value)
            {
                return;
            }

            SaveCompaction(compaction with { CompactionJobs = value });
        }
    }

    /// <summary>The kept-token count as typed; committed with <see cref="CommitCompactionAsync"/> on focus loss or Enter.</summary>
    public string CompactionKeepTokensText
    {
        get => compactionKeepTokensText;
        set => Set(ref compactionKeepTokensText, value ?? string.Empty);
    }

    /// <summary>The buffer as typed (<c>"15%"</c>, a token count, or empty for the default); committed on focus loss or Enter.</summary>
    public string CompactionBufferText
    {
        get => compactionBufferText;
        set => Set(ref compactionBufferText, value ?? string.Empty);
    }

    public string AgentsTitle => ProviderStrings.ProvidersAgentsTitle;

    public string AgentsHint => ProviderStrings.ProvidersAgentsHint;

    /// <summary>
    /// Re-reads what the block shows: the stored window, the compaction section and the agent rows from the live catalogue.
    /// The settings page calls this when the section is shown; the catalogue notifications do the same after an edit.
    /// </summary>
    public void Reload()
    {
        DefaultContextWindowText = services.Catalog.DefaultContextWindow.ToString();
        agentDefaults.Reload();
        compactionSettings.Reload();
        ApplyCompactionSettings(compactionSettings.Current);
        CompactionProblem = null;
        RebuildAgentRows();
    }

    /// <summary>
    /// Commits the compaction keep-token count and buffer typed in the block. Invalid entries are reported and not saved;
    /// the write runs on the pool and only touches the compaction node of <c>settings.json</c>.
    /// </summary>
    public async Task<bool> CommitCompactionAsync(CancellationToken cancellationToken = default)
    {
        if (!TryParseNonNegativeInt(CompactionKeepTokensText, out var keepTokens))
        {
            CompactionProblem = CompactionStrings.CompactionSettingsKeepTokensInvalid;
            return false;
        }

        if (!TryParseCompactionBuffer(CompactionBufferText, out var buffer))
        {
            CompactionProblem = CompactionStrings.CompactionSettingsBufferInvalid;
            return false;
        }

        var next = compaction with { KeepTokens = keepTokens, Buffer = buffer };
        try
        {
            await Task.Run(() => compactionSettings.Save(next), cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (!disposed)
            {
                CompactionProblem = CompactionStrings.CompactionSettingsSaveFailed(exception.Message);
            }

            return false;
        }

        if (disposed)
        {
            return true;
        }

        var saved = compactionSettings.Current;
        compaction = saved;
        CompactionKeepTokensText = saved.KeepTokens.ToString(CultureInfo.InvariantCulture);
        CompactionBufferText = saved.Buffer?.Format() ?? string.Empty;
        CompactionProblem = null;
        NotifyCompactionChanged();
        return true;
    }

    /// <summary>Parses a buffer entry: empty = default, a <c>1%</c>–<c>99%</c> share, or a non-negative token count.</summary>
    internal static bool TryParseCompactionBuffer(string? text, out CompactionBuffer? buffer)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            buffer = null;
            return true;
        }

        if (trimmed.EndsWith('%'))
        {
            if (CompactionBuffer.TryParse(trimmed, out var percent))
            {
                buffer = percent;
                return true;
            }

            buffer = null;
            return false;
        }

        if (TryParseNonNegativeInt(trimmed, out var tokens))
        {
            buffer = new CompactionBuffer { Tokens = tokens };
            return true;
        }

        buffer = null;
        return false;
    }

    private static bool TryParseNonNegativeInt(string? text, out int value) =>
        int.TryParse((text ?? string.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 0;

    private void SaveCompaction(CompactionSettings next)
    {
        try
        {
            compactionSettings.Save(next);
            compaction = compactionSettings.Current;
            CompactionProblem = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (!disposed)
            {
                CompactionProblem = CompactionStrings.CompactionSettingsSaveFailed(exception.Message);
            }
        }

        if (!disposed)
        {
            NotifyCompactionChanged();
        }
    }

    private void ApplyCompactionSettings(CompactionSettings settings)
    {
        compaction = settings;
        compactionKeepTokensText = settings.KeepTokens.ToString(CultureInfo.InvariantCulture);
        compactionBufferText = settings.Buffer?.Format() ?? string.Empty;
        OnPropertyChanged(nameof(CompactionKeepTokensText));
        OnPropertyChanged(nameof(CompactionBufferText));
        NotifyCompactionChanged();
    }

    private void NotifyCompactionChanged()
    {
        OnPropertyChanged(nameof(CompactionAuto));
        OnPropertyChanged(nameof(CompactionBackground));
        OnPropertyChanged(nameof(CompactionIdleCompaction));
        OnPropertyChanged(nameof(CompactionJobs));
    }

    /// <summary>
    /// Commits the global context window typed in the block. An entry that is neither empty, a positive whole number nor a
    /// share such as <c>50%</c> is reported and not saved — clearing the setting has to be an explicit empty box, not a
    /// typo. The write reuses the provider save, which is what keeps <c>modelCatalog</c> and <c>providers</c> in one file.
    /// </summary>
    public async Task<bool> CommitDefaultContextWindowAsync(CancellationToken cancellationToken = default)
    {
        if (!ContextWindowDefault.TryParse(DefaultContextWindowText, out var window))
        {
            Problem = ProviderStrings.ProvidersDefaultsContextWindowInvalid;
            return false;
        }

        var catalog = services.Catalog;
        try
        {
            await services
                .SaveAsync(
                    [.. catalog.Providers.Select(static provider => provider.Definition)],
                    catalog.Default?.Id,
                    window,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(true);
            Problem = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Problem = exception.Message;
            return false;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        services.Changed -= OnProvidersChanged;
        promptTemplates.Changed -= OnPromptTemplatesChanged;

        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    /// <summary>Rebuilds the agent rows from the store and the live catalogue, keeping each stored choice selected.</summary>
    private void RebuildAgentRows()
    {
        if (disposed)
        {
            return;
        }

        AgentRows.Clear();
        foreach (var agentId in AgentIds.All)
        {
            AgentRows.Add(CreateRow(agentId, AgentLabel(agentId)));
        }

        // User agents follow the built-ins. Their label is the agent's own name: it is the user's content, not localized.
        foreach (var (agentId, name) in UserAgents())
        {
            AgentRows.Add(CreateRow(agentId, name));
        }

        compactionModelRow = CreateRow(AgentIds.Compaction, CompactionStrings.CompactionSettingsSummaryModel);
        OnPropertyChanged(nameof(CompactionModelRow));
    }

    private AgentDefaultsRowViewModel CreateRow(string agentId, string name) => new(
        agentId,
        name,
        agentDefaults.Get(agentId),
        services,
        composerPreferences,
        preferences,
        () => InheritedLabel(agentId),
        OnAgentChanged);

    /// <summary>
    /// What an unset card inherits from: Reviewer follows Main, other non-Worker agents follow the Worker when it has an
    /// entry, else the first model of the first connected provider; no connected provider at all leaves the card simply
    /// "not set".
    /// </summary>
    private string InheritedLabel(string agentId)
    {
        if (string.Equals(agentId, AgentIds.Compaction, StringComparison.Ordinal))
        {
            return CompactionStrings.CompactionSettingsSummaryModelInherit;
        }

        if (string.Equals(agentId, AgentIds.Reviewer, StringComparison.OrdinalIgnoreCase))
        {
            if (agentDefaults.Get(AgentIds.Main) is not null)
            {
                return ProviderStrings.ProvidersAgentsInheritMain(AgentLabel(AgentIds.Main));
            }

            return services.Catalog.Providers.Count > 0
                ? ProviderStrings.ProvidersAgentsInheritFirst
                : ProviderStrings.ProvidersAgentsNotSet;
        }

        if (!string.Equals(agentId, AgentIds.Worker, StringComparison.Ordinal) && agentDefaults.Get(AgentIds.Worker) is not null)
        {
            return ProviderStrings.ProvidersAgentsInheritWorker(AgentLabel(AgentIds.Worker));
        }

        return services.Catalog.Providers.Count > 0
            ? ProviderStrings.ProvidersAgentsInheritFirst
            : ProviderStrings.ProvidersAgentsNotSet;
    }

    /// <summary>The agents of the global template scope that are not one of the fixed rows, as id and name; empty when unreadable.</summary>
    private List<(string Id, string Name)> UserAgents()
    {
        var found = new List<(string, string)>();
        try
        {
            var seen = new HashSet<string>(AgentIds.All, StringComparer.Ordinal);
            foreach (var agent in promptTemplates.Resolve(workspace: null).ResolvedAgents)
            {
                if (seen.Add(agent.Id))
                {
                    found.Add((agent.Id, agent.Definition.Name));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An unreadable agents directory leaves the section with the fixed rows; the store's own problem line covers the rest.
        }

        return found;
    }

    private static string AgentLabel(string agentId) => Loc.Instance[agentId switch
    {
        AgentIds.Main => ProviderStrings.Keys.ProvidersAgentsMain,
        AgentIds.Scout => ProviderStrings.Keys.ProvidersAgentsScout,
        AgentIds.Worker => ProviderStrings.Keys.ProvidersAgentsWorker,
        AgentIds.Plan => ProviderStrings.Keys.ProvidersAgentsPlan,
        _ => ProviderStrings.Keys.ProvidersAgentsReviewer,
    }];

    private void OnAgentChanged(AgentDefaultsRowViewModel row) => _ = SaveAgentAsync(row);

    /// <summary>
    /// Writes one changed row through the store on the pool. The store takes the same settings mutex as the provider save
    /// and only replaces the <c>agents</c> node, so a failure here cannot lose the provider section, and the refusal is shown
    /// under the block instead of throwing through the binding.
    /// </summary>
    private async Task SaveAgentAsync(AgentDefaultsRowViewModel row)
    {
        var value = row.Current;
        try
        {
            await Task.Run(() => agentDefaults.Save(row.AgentId, value)).ConfigureAwait(true);
            if (!disposed)
            {
                Problem = null;
                RefreshInheritedLabels();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (!disposed)
            {
                Problem = ProviderStrings.ProvidersAgentsSaveFailed(exception.Message);
            }
        }
    }

    /// <summary>
    /// The Worker's entry is what every other unset card inherits from: after a save (or clear) lands in the store, the unset
    /// cards re-read the sentence their chips show.
    /// </summary>
    private void RefreshInheritedLabels()
    {
        foreach (var row in AgentRows)
        {
            row.RefreshInherited();
        }
    }

    private void OnProvidersChanged(object? sender, EventArgs e)
    {
        if (disposed)
        {
            return;
        }

        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        Reload();
    }

    private void OnPromptTemplatesChanged() => post(() =>
    {
        if (!disposed)
        {
            RebuildAgentRows();
        }
    });

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(DefaultContextWindowLabel));
        OnPropertyChanged(nameof(DefaultContextWindowHint));
        OnPropertyChanged(nameof(AgentsTitle));
        OnPropertyChanged(nameof(AgentsHint));
        RebuildAgentRows();
    }
}
