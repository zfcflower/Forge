using Avalonia.Controls;

namespace Forge.App.Views;

/// <summary>
/// The review panel's body: the three sections (drafts, unresolved, closed) are drawn by the view's own templates, and every
/// gesture is a command on a row or on its section's head - the body holds no selection of its own, so there is no code here
/// beyond the markup.
/// </summary>
public partial class ReviewToolView : UserControl
{
    public ReviewToolView()
    {
        InitializeComponent();
    }
}
