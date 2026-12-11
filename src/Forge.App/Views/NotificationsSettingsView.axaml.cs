using Avalonia.Controls;

namespace Forge.App.Views;

/// <summary>
/// The <c>notifications</c> page: the switch that writes the live preference and the permission block, which is its own
/// control so the first-run wizard and this page render the same sentence and actions.
/// </summary>
internal sealed partial class NotificationsSettingsView : UserControl
{
    public NotificationsSettingsView() => InitializeComponent();
}
