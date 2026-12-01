using Avalonia;
using Avalonia.Controls;
using Forge.App.Git;

namespace Forge.App.Views;

/// <summary>
/// The <c>git</c> settings section's view (wave W17b): the rows of the app-level template plus the review mode and the
/// automatic review switch. Every row edits its preference through the section view model; the code-behind only loads the
/// XAML and, each time the section is shown, asks the model to check the hosting platform again, so the status line is
/// never older than the page. It is registered through <see cref="SectionViewTemplate"/> from the composition root, the
/// way the sections of the later waves are, so the shared <c>App.axaml</c> does not have to be edited for one more row.
/// </summary>
internal sealed partial class GitSettingsSectionView : UserControl
{
    public GitSettingsSectionView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is GitSettingsSectionViewModel section)
        {
            _ = section.CheckPlatformAsync();
        }
    }
}
