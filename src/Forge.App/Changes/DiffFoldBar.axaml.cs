using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Forge.App.Localization;

namespace Forge.App.Changes;

internal sealed partial class DiffFoldBar : UserControl
{
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    public DiffFoldBar()
    {
        InitializeComponent();
    }

    /// <summary>Raised when an expandable bar is clicked.</summary>
    public event EventHandler? ExpandRequested;

    public int FileIndex { get; private set; }

    public int Key { get; private set; }

    public bool CanExpand { get; private set; }

    public void Bind(in DiffRow row)
    {
        FileIndex = row.File;
        Key = row.Key;
        CanExpand = row.Expandable;
        var text = DiffStrings.ChangesDiffUnmodified(TextFormat.Number(row.Count));
        Label.Text = text;
        Chevron.IsVisible = row.Expandable;
        Bar.IsEnabled = row.Expandable;
        Bar.Cursor = row.Expandable ? HandCursor : null;
        AutomationProperties.SetName(Bar, text);
        ToolTip.SetTip(Bar, row.Expandable ? DiffStrings.ChangesDiffUnmodifiedTip : null);
    }

    private void OnClick(object? sender, RoutedEventArgs e)
    {
        if (CanExpand)
        {
            ExpandRequested?.Invoke(this, EventArgs.Empty);
        }
    }
}
