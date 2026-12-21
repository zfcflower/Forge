using Forge.App.Preferences;

namespace Forge.App.Settings;

/// <summary>
/// The <c>editor</c> settings section: the editor's own options (<see cref="Editing.EditorSettings.Current"/>),
/// file viewer limits (<see cref="Files"/>), Mermaid diagram rendering (<see cref="MermaidTypes"/>), and
/// command palette result limits (<see cref="PaletteResultLimit"/>).
/// </summary>
internal sealed class EditorSettingsSectionViewModel : ViewModels.ObservableObject, IDisposable
{
    private readonly AppPreferences preferences;

    public EditorSettingsSectionViewModel(AppPreferences preferences)
    {
        this.preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        Files = new FilesSettingsSectionViewModel(preferences);
        MermaidTypes = new MermaidTypesFieldViewModel(preferences);
    }

    /// <summary>The editor switches: a live object, so every option applies to the open editors as it is toggled.</summary>
    public Editing.EditorSettings Editor => Editing.EditorSettings.Current;

    /// <summary>The file-preview limits, appended after the switches.</summary>
    public FilesSettingsSectionViewModel Files { get; }

    /// <summary>The Mermaid allowlist as a multi-select field, migrated here with preview settings.</summary>
    public MermaidTypesFieldViewModel MermaidTypes { get; }

    /// <summary>Rows one command palette source may list (merged from the former standalone palette section).</summary>
    public int PaletteResultLimit
    {
        get => preferences.PalettePerSourceLimit;
        set
        {
            if (preferences.PalettePerSourceLimit == value)
            {
                return;
            }

            preferences.PalettePerSourceLimit = value;
            OnPropertyChanged();
        }
    }

    public double MinPaletteResultLimit => AppPreferences.MinPalettePerSourceLimit;

    public double MaxPaletteResultLimit => AppPreferences.MaxPalettePerSourceLimit;

    public void Dispose() => Files.Dispose();
}
