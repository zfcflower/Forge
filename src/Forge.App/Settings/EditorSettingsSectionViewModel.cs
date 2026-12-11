using Forge.App.Preferences;

namespace Forge.App.Settings;

/// <summary>
/// The <c>editor</c> settings section: the editor's own options (<see cref="Editing.EditorSettings.Current"/>, a singleton the
/// open editors read) followed by what the file viewers parse — CSV rows, notebook output and the image size limit. The two
/// blocks were separate sections until the file-preview page became a block of this one: both answer "how does this app read and
/// draw a file", and the viewer limits only matter next to the switches they pair with.
/// </summary>
internal sealed class EditorSettingsSectionViewModel : ViewModels.ObservableObject, IDisposable
{
    public EditorSettingsSectionViewModel(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        Files = new FilesSettingsSectionViewModel(preferences);
    }

    /// <summary>The editor switches: a live object, so every option applies to the open editors as it is toggled.</summary>
    public Editing.EditorSettings Editor => Editing.EditorSettings.Current;

    /// <summary>The file-preview limits, appended after the switches.</summary>
    public FilesSettingsSectionViewModel Files { get; }

    public void Dispose() => Files.Dispose();
}
