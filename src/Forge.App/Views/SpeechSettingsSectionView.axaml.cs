using Avalonia;
using Avalonia.Controls;
using Forge.App.Settings;

namespace Forge.App.Views;

/// <summary>
/// The <c>speech</c> settings section's view; every binding and command lives on the view model. The one thing the view
/// owns is the microphone test's lifetime: leaving the page detaches it, and a capture nobody can see any more has to stop
/// there instead of holding the microphone open.
/// </summary>
internal sealed partial class SpeechSettingsSectionView : UserControl
{
    public SpeechSettingsSectionView() => InitializeComponent();

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        (DataContext as SpeechSettingsSectionViewModel)?.StopTest();
        base.OnDetachedFromVisualTree(e);
    }
}
