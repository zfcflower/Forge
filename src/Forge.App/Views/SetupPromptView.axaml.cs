using Avalonia.Controls;

namespace Forge.App.Views;

/// <summary>
/// The view of <see cref="ViewModels.SetupPromptViewModel"/>: the setup prompt overlay. Pure XAML — the hit layer, the card
/// and the two footer buttons are declared in the markup, and the template in <c>App.axaml</c> finds it by its type.
/// </summary>
public partial class SetupPromptView : UserControl
{
    public SetupPromptView() => InitializeComponent();
}
