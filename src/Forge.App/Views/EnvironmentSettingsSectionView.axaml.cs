using Avalonia.Controls;

namespace Forge.App.Views;

/// <summary>
/// The <c>environment</c> section's view. The rows, the state text and the buttons all come from the view model; the view
/// only builds the tree, because every action is a shell open the view model performs itself.
/// </summary>
internal sealed partial class EnvironmentSettingsSectionView : UserControl
{
    public EnvironmentSettingsSectionView() => InitializeComponent();
}
