using Avalonia.Controls;

namespace Forge.App.Views;

/// <summary>
/// The window the code-built prompts are shown in (see <see cref="DialogFrame"/>): it exists so the dialog sheet is declared
/// in XAML — a <c>StyleInclude</c> built in code is not Native AOT safe — and gives every prompt one frame: fixed width,
/// content-sized height, no taskbar entry, centred on its owner, on the workbench's window surface.
/// </summary>
internal partial class DialogWindow : Window
{
    public DialogWindow()
    {
        InitializeComponent();
    }
}
