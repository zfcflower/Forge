using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Forge.App.Views;

/// <summary>The body of the <c>mcp</c> settings section; its data context is <c>McpSettingsSectionViewModel</c>.</summary>
public partial class McpSettingsView : UserControl
{
    public McpSettingsView() => InitializeComponent();

    private void OnPresetPicked(object? sender, RoutedEventArgs e)
    {
        PresetsButton.Flyout?.Hide();
        Dispatcher.UIThread.Post(() => EditorCard?.BringIntoView(), DispatcherPriority.Loaded);
    }
}
