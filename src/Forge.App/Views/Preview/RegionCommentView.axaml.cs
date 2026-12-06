using Avalonia.Controls;
using Avalonia.Interactivity;
using Forge.App.ViewModels.Preview;

namespace Forge.App.Views.Preview;

/// <summary>
/// The composer a rich preview shows once somebody selected a region: where the comment is (in the reviewer's own words), the
/// text, and the two writes. The selection itself belongs to the view model, so the three previews share this card and no
/// write can happen twice from two surfaces.
/// </summary>
public partial class RegionCommentView : UserControl
{
    public RegionCommentView()
    {
        InitializeComponent();
    }

    private void OnSave(object? sender, RoutedEventArgs e) => _ = Write(send: false);

    private void OnSend(object? sender, RoutedEventArgs e) => _ = Write(send: true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Region?.Discard();

    private async Task Write(bool send)
    {
        if (Region is { } region)
        {
            await region.WriteAsync(send, CancellationToken.None);
        }
    }

    private PreviewRegionReview? Region => DataContext as PreviewRegionReview;
}
