using Avalonia.Controls;

namespace Forge.App.Appearance;

/// <summary>
/// Body of the <c>appearance</c> settings section. It carries no behaviour of its own: the theme capsule commands live on the
/// view model, and every font edit happens inside <see cref="Forge.App.Views.TagField"/>.
/// </summary>
public partial class AppearanceSettingsView : UserControl
{
    public AppearanceSettingsView() => InitializeComponent();
}
