using System.Collections.ObjectModel;
using System.ComponentModel;

namespace Forge.App.Preferences;

/// <summary>
/// One section of the settings page. Each feature contributes its own section (view model rendered by an app-level
/// DataTemplate keyed on its type) through <see cref="SettingsSections.Add"/> from the composition root, so features do
/// not edit the settings page itself. Sections are shown in ascending <see cref="Order"/> inside their
/// <see cref="Group"/>; the title is a <see cref="Localization.Loc"/> key and the icon is a key of
/// <c>Resources/Icons.axaml</c>.
/// </summary>
internal sealed record SettingsSection(
    string Id,
    string TitleKey,
    int Order,
    object ViewModel,
    string Group = SettingsGroups.Agent,
    string? IconKey = null) : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs TitleChanged = new(nameof(Title));

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The heading in the current UI language; <see cref="RaiseTitle"/> re-reads it after a language switch.</summary>
    public string Title => Localization.Loc.Instance[TitleKey];

    /// <summary>Called by the settings view model when <see cref="Localization.Loc.LanguageChanged"/> fires.</summary>
    internal void RaiseTitle() => PropertyChanged?.Invoke(this, TitleChanged);
}

/// <summary>Registry of settings sections, owned by the settings view model; UI thread only.</summary>
internal sealed class SettingsSections
{
    private readonly ObservableCollection<SettingsSection> items = [];
    private readonly ReadOnlyObservableCollection<SettingsSection> itemsView;

    public SettingsSections() => itemsView = new ReadOnlyObservableCollection<SettingsSection>(items);

    public ReadOnlyObservableCollection<SettingsSection> Items => itemsView;

    /// <summary>Adds a section, keeping <see cref="Items"/> sorted by order; a duplicate id throws.</summary>
    public void Add(SettingsSection section)
    {
        ArgumentNullException.ThrowIfNull(section);

        foreach (var existing in items)
        {
            if (string.Equals(existing.Id, section.Id, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Duplicate settings section id: " + section.Id);
            }
        }

        // Equal orders keep insertion order: the new section goes after every section that does not sort after it.
        var index = 0;
        while (index < items.Count && items[index].Order <= section.Order)
        {
            index++;
        }

        items.Insert(index, section);
    }
}

/// <summary>
/// A section whose body reads something when it is shown (a database, a directory, the live provider catalogue). The page
/// calls <see cref="Reload"/> when the section is selected, never on a timer, so the read happens exactly when it is seen.
/// </summary>
internal interface IReloadableSettingsSection
{
    void Reload();
}

/// <summary>Well-known section ids and orders, so features agree on placement without coordinating.</summary>
internal static class SettingsGroups
{
    /// <summary>How the workbench looks and behaves: appearance, editor, terminal and keymap.</summary>
    public const string Interface = "interface";

    /// <summary>Models, agent defaults, context compaction, prompt templates and review/verification gates.</summary>
    public const string Agent = "agent";

    /// <summary>Capabilities and governance: tools, skills, MCP servers and extensions.</summary>
    public const string ToolsExtensions = "tools-extensions";

    /// <summary>Automations, Git and project/workspace lifecycle.</summary>
    public const string Repository = "repository";

    /// <summary>Host-level behaviour: network, notifications, updates and environment diagnostics.</summary>
    public const string System = "system";

    /// <summary>The five group headings in page order.</summary>
    public static IReadOnlyList<string> All { get; } = [Interface, Agent, ToolsExtensions, Repository, System];

    public static string TitleKey(string group) => group switch
    {
        Interface => Forge.App.Localization.CoreStrings.Keys.SettingsGroupInterface,
        ToolsExtensions => Forge.App.Localization.CoreStrings.Keys.SettingsGroupToolsExtensions,
        Repository => Forge.App.Localization.CoreStrings.Keys.SettingsGroupRepository,
        System => Forge.App.Localization.CoreStrings.Keys.SettingsGroupSystem,
        _ => Forge.App.Localization.CoreStrings.Keys.SettingsGroupAgent,
    };
}

/// <summary>Well-known section ids and orders, so features agree on placement without coordinating.</summary>
internal static class SettingsSectionIds
{
    // 1. General & Workbench (interface)
    public const string Appearance = "appearance";
    public const string Editor = "editor";
    public const string Terminal = "terminal";
    public const string Keymap = "keymap";
    public const string Speech = "speech";

    // 2. Models & Agents (agent)
    public const string Provider = "provider";
    public const string Agents = "agents";
    public const string Prompts = "prompts";
    public const string Verification = "verification";

    // 3. Tools & Extensions (tools-extensions)
    public const string Tools = "tools";
    public const string Skills = "skills";
    public const string Mcp = "mcp";
    public const string Extensions = "extensions";

    // 4. Automations & Repositories (repository)
    public const string Automations = "automations";
    public const string Git = "git";
    public const string Projects = "projects";

    // 5. System & Diagnostics (system)
    public const string Network = "network";
    public const string Notifications = "notifications";
    public const string Updates = "updates";
    public const string Environment = "environment";

    // Orders inside each group
    public const int AppearanceOrder = 100;
    public const int EditorOrder = 110;
    public const int TerminalOrder = 120;
    public const int KeymapOrder = 130;
    public const int SpeechOrder = 140;

    public const int ProviderOrder = 200;
    public const int AgentsOrder = 210;
    public const int PromptsOrder = 220;
    public const int VerificationOrder = 230;

    public const int ToolsOrder = 300;
    public const int SkillsOrder = 310;
    public const int McpOrder = 320;
    public const int ExtensionsOrder = 330;

    public const int AutomationsOrder = 400;
    public const int GitOrder = 410;
    public const int ProjectsOrder = 420;

    public const int NetworkOrder = 500;
    public const int NotificationsOrder = 510;
    public const int UpdatesOrder = 520;
    public const int EnvironmentOrder = 530;
}
