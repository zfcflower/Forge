using Avalonia.Controls;

namespace Forge.App.Views;

/// <summary>One duration bar card: the header, the drawn bar and the open segment's drawer.</summary>
public partial class TurnBarView : UserControl, IRecyclableRowView
{
    public TurnBarView() => InitializeComponent();

    void IRecyclableRowView.ResetForReuse()
    {
        if (DrawerHost.Presenter?.Child is TurnBarDrawer drawer)
        {
            drawer.ResetForReuse();
        }
    }
}
