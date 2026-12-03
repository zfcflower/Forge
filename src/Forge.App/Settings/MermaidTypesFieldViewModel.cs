using System.Collections.ObjectModel;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using MermaidKinds = Mermaider.Models.DiagramTypes;

namespace Forge.App.Settings;

/// <summary>
/// The chat page's Mermaid diagram-type field: one row per type Mermaider renders, the chosen ones as tags, and the stored
/// allowlist as the comma-separated preference. Picking a row toggles it - the field is the multi-select the old text box asked
/// the user to spell out in tokens - and an edit is persisted at once, so the next render and the next built host read it.
/// <para>What is not chosen stays an ordinary code block: the list is a display decision, and Mermaider answers "not in the
/// allowed set" for it. An empty field is therefore the honest "draw nothing", which the empty-state word says.</para>
/// </summary>
internal sealed class MermaidTypesFieldViewModel : ObservableObject, ITagField
{
    private readonly AppPreferences preferences;
    private readonly MermaidTypeItem[] rows;
    private readonly ObservableCollection<MermaidTypeItem> tags = [];
    private List<ITagItem> options;
    private string filter = string.Empty;

    internal MermaidTypesFieldViewModel(AppPreferences preferences)
    {
        this.preferences = preferences;
        rows = [.. MermaidDiagramTypes.All.Select(diagram => new MermaidTypeItem(diagram))];
        var chosen = MermaidDiagramTypes.Parse(preferences.ChatMermaidDiagramTypes);
        foreach (var row in rows)
        {
            if ((row.Kind & chosen) != 0)
            {
                tags.Add(row);
            }
        }

        Renumber();
        options = [.. rows];
    }

    public IReadOnlyList<ITagItem> Tags => tags;

    public IReadOnlyList<ITagItem> Options => options;

    public bool HasTags => tags.Count > 0;

    /// <summary>Always true: Mermaid types have no upper bound, every one of the 24 may be chosen at once.</summary>
    public bool CanAdd => true;

    public string Label => ChatStrings.ChatSettingsMermaidTypes;

    public string EmptyText => ChatStrings.ChatSettingsMermaidTypesEmpty;

    public string SearchHint => ChatStrings.ChatSettingsMermaidTypesSearch;

    public string PickerHint => ChatStrings.ChatSettingsMermaidTypesPicker;

    public bool ShowsLoading => false;

    public bool ShowsNoMatch => options.Count == 0;

    public string Filter
    {
        get => filter;
        set
        {
            if (Set(ref filter, value ?? string.Empty))
            {
                Refilter();
            }
        }
    }

    public void Pick(string name)
    {
        var row = rows.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.Ordinal));
        if (row is null)
        {
            return;
        }

        if (!tags.Contains(row))
        {
            tags.Add(row);
            Changed();
        }
    }

    public void Remove(ITagItem item)
    {
        if (item is MermaidTypeItem row && tags.Remove(row))
        {
            Changed();
        }
    }

    /// <summary>Republishes the tags, their order and the stored list after one edit.</summary>
    private void Changed()
    {
        Renumber();

        var kinds = (MermaidKinds)0;
        foreach (var row in tags)
        {
            kinds |= row.Kind;
        }

        preferences.ChatMermaidDiagramTypes = MermaidDiagramTypes.Format(kinds);
        OnPropertyChanged(nameof(HasTags));
    }

    private void Renumber()
    {
        var order = 0;
        foreach (var row in tags)
        {
            row.SetOrder(++order);
        }

        foreach (var row in rows)
        {
            if (!tags.Contains(row))
            {
                row.SetOrder(0);
            }
        }
    }

    private void Refilter()
    {
        options = [.. rows.Where(row => row.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))];
        OnPropertyChanged(nameof(Options));
        OnPropertyChanged(nameof(ShowsNoMatch));
    }
}

/// <summary>One Mermaid diagram type as both a tag and a picker row: its stored token and the flag it selects.</summary>
internal sealed class MermaidTypeItem : ObservableObject, ITagItem
{
    private int order;

    internal MermaidTypeItem(MermaidDiagramTypes.Diagram diagram)
    {
        Kind = diagram.Kind;
        Name = diagram.Token;
    }

    public MermaidKinds Kind { get; }

    public string Name { get; }

    /// <summary>Every type this build offers exists: nothing here can be missing from the machine.</summary>
    public bool IsMissing => false;

    public int Order => order;

    public bool IsSelected => order > 0;

    internal void SetOrder(int value)
    {
        if (order == value)
        {
            return;
        }

        order = value;
        OnPropertyChanged(nameof(Order));
        OnPropertyChanged(nameof(IsSelected));
    }
}
