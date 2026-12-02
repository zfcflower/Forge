using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Forge.App.Views;

/// <summary>The body of one open tool call; the template is in the axaml.</summary>
public partial class ToolRowExpandedView : UserControl
{
    public ToolRowExpandedView()
    {
        InitializeComponent();
        // The file links of a script's calls and of the changed files sit inside item templates, which cannot name a handler of
        // this class: their clicks are recognised here as they bubble up, and open the file the way every path link does.
        AddHandler(Button.ClickEvent, OnFileClick);
    }

    private void OnFileClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { Tag: string path } button
            && AutomationProperties.GetAutomationId(button) == "script-open-file")
        {
            e.Handled = true;
            _ = LinkLauncher.OpenAsync(this, path);
        }
    }
}
