using Forge.App.Agents;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;

namespace Forge.App.Settings;

/// <summary>
/// One card of the settings page's built-in agent defaults: the agent's name, the model chip and the clear action. The chip is
/// the composer's own model picker (<see cref="ModelPickerViewModel"/>): searching, refreshing, pinning, prices and the
/// reasoning capsule are that control's, not a second copy. The row owns the agent's stored entry: a pick or a reasoning step
/// becomes an <see cref="AgentDefault"/>, the clear button removes it again (Reviewer follows Main; other agents inherit the
/// Worker, or the first connected model) - every change goes to the page, which writes settings.json.
/// </summary>
internal sealed class AgentDefaultsRowViewModel : ObservableObject
{
    private readonly Func<string> inheritedLabel;
    private readonly Action<AgentDefaultsRowViewModel> changed;
    private AgentDefault? stored;

    public AgentDefaultsRowViewModel(
        string agentId,
        string name,
        AgentDefault? stored,
        ProviderServices services,
        ComposerPreferences composerPreferences,
        AppPreferences? preferences,
        Func<string> inheritedLabel,
        Action<AgentDefaultsRowViewModel> changed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(composerPreferences);
        ArgumentNullException.ThrowIfNull(inheritedLabel);
        ArgumentNullException.ThrowIfNull(changed);
        AgentId = agentId;
        Name = name;
        this.inheritedLabel = inheritedLabel;
        this.changed = changed;
        this.stored = stored;
        Picker = new ModelPickerViewModel(
            services,
            composerPreferences,
            preferences,
            keepUnlistedSelection: true,
            automationId: "agent-model-" + agentId,
            allowAcp: !string.Equals(agentId, AgentIds.Compaction, StringComparison.Ordinal));
        Picker.SelectionChanged += OnPickerSelectionChanged;
        Picker.UnsetLabel = inheritedLabel();
        if (this.stored is { } entry)
        {
            // A saved entry with no provider id belongs to the first provider that lists the model, the same way the old
            // model combo matched it; an entry that names a provider keeps it (the picker still lists the stored model when
            // that provider no longer serves it).
            Picker.Initialize(entry.Model, entry.ProviderId ?? Picker.ResolveProviderFor(entry.Model), entry.Thinking);
        }

        ClearCommand = new RelayCommand(Clear);
    }

    public string AgentId { get; }

    /// <summary>The localized card label (Main, Scout, Worker, Plan, Reviewer), or a user agent's own name.</summary>
    public string Name { get; }

    /// <summary>The composer's model picker, bound to this card's chip and panel.</summary>
    public ModelPickerViewModel Picker { get; }

    /// <summary>Whether the agent has an explicit entry; only then is the clear button shown.</summary>
    public bool IsSet => stored is not null;

    /// <summary>The entry to persist: <c>null</c> when the agent inherits (no entry in <c>settings.json</c>).</summary>
    public AgentDefault? Current => stored;

    /// <summary>The card's clear action: drops the entry so the agent inherits again.</summary>
    public RelayCommand ClearCommand { get; }

    /// <summary>
    /// Re-reads the text an unset card shows ("Not set, inherits from …" / "Not set, inherits from the first connected
    /// model"): Reviewer follows Main, other unset agents follow the Worker, so saving or clearing either changes the chips.
    /// </summary>
    public void RefreshInherited()
    {
        Picker.UnsetLabel = inheritedLabel();
    }

    private void OnPickerSelectionChanged(object? sender, EventArgs e)
    {
        if (Picker.Model.Length == 0)
        {
            return;
        }

        stored = new AgentDefault(
            Picker.ProviderId.Length == 0 ? null : Picker.ProviderId,
            Picker.Model,
            Picker.Effort);
        OnPropertyChanged(nameof(IsSet));
        OnPropertyChanged(nameof(Current));
        changed(this);
    }

    private void Clear()
    {
        if (stored is null)
        {
            return;
        }

        stored = null;
        Picker.ClearSelection();
        Picker.UnsetLabel = inheritedLabel();
        OnPropertyChanged(nameof(IsSet));
        OnPropertyChanged(nameof(Current));
        changed(this);
    }
}
