using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Forge.App.Services;
using Forge.App.ViewModels.Preview;

namespace Forge.App.Views.Preview;

/// <summary>
/// The image preview: the decoded bitmap in a zoom/pan view (centred, wheel zoom, drag, double click toggles fit/100 %) with the
/// zoom tools on the toolbar's right. The view only draws while attached: the view model owns the bitmap and disposes it when
/// the tab closes, so the view lets go of it as soon as it leaves the tree or the view model changes.
/// </summary>
public partial class ImagePreviewView : UserControl
{
    public ImagePreviewView()
    {
        InitializeComponent();
        Zoom.ZoomChanged += () => ZoomText.Text = (Zoom.Zoom * 100).ToString("0", CultureInfo.CurrentCulture) + "%";
        // The region layer only exists while its mode is on, so the picture keeps drag-to-pan, wheel zoom and double-click
        // fit for every other moment.
        RegionMode.IsCheckedChanged += (_, _) => RegionLayer.IsVisible = RegionMode.IsChecked == true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Show();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Zoom.Show(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Show();
    }

    private void Show()
    {
        var model = TopLevel.GetTopLevel(this) is null ? null : DataContext as ImageFilePreviewViewModel;
        Zoom.Show(model?.Image, model?.Vector);
        // Previous/next only for a picture of the reply that was last opened large.
        PreviousButton.IsVisible = NextButton.IsVisible = model is not null && PictureSet.Contains(model.Path);
        // The toggle follows the surface's own answer (the binding owns its visibility); leaving it on would keep the layer
        // over the next picture, which cannot be commented.
        if (model?.CanCommentOnRegion != true)
        {
            RegionMode.IsChecked = false;
        }
    }

    private void OnPrevious(object? sender, RoutedEventArgs e) => Step(-1);

    private void OnNext(object? sender, RoutedEventArgs e) => Step(1);

    private void Step(int step)
    {
        if (DataContext is ImageFilePreviewViewModel model && PictureSet.Step(model.Path, step) is { } path)
        {
            EditorFileOpener.Handler?.Invoke(path);
        }
    }

    private void OnZoomOut(object? sender, RoutedEventArgs e) => Zoom.ZoomBy(1 / 1.25);

    private void OnZoomIn(object? sender, RoutedEventArgs e) => Zoom.ZoomBy(1.25);

    private void OnActual(object? sender, RoutedEventArgs e) => Zoom.Actual();

    private void OnFit(object? sender, RoutedEventArgs e) => Zoom.Fit();

    // ---------------------------------------------------------------- region comments

    /// <summary>Where the drag started, in the layer's coordinates; null when no drag is in progress.</summary>
    private Point? dragStart;

    private void OnRegionPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(RegionLayer).Properties.IsLeftButtonPressed)
        {
            return;
        }

        dragStart = e.GetPosition(RegionLayer);
        ShowBox(dragStart.Value, dragStart.Value);
        e.Pointer.Capture(RegionLayer);
        e.Handled = true;
    }

    private void OnRegionMoved(object? sender, PointerEventArgs e)
    {
        if (dragStart is { } start)
        {
            ShowBox(start, e.GetPosition(RegionLayer));
        }
    }

    private void OnRegionReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (dragStart is not { } start || DataContext is not ImageFilePreviewViewModel model)
        {
            EndDrag();
            return;
        }

        var end = e.GetPosition(RegionLayer);
        EndDrag();
        var bounds = RegionLayer.Bounds;
        var selection = Normalize(start, end, bounds.Size);
        if (selection is not { } region)
        {
            // A click rather than a drag: no region was meant, so nothing is selected and no composer opens.
            return;
        }

        model.RegionReview.SelectImageRegion(region.X, region.Y, region.Width, region.Height);
        OpenComposer(model);
    }

    private void OnRegionCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndDrag();

    /// <summary>Shows the composer for the selection just made, bound to the preview's own region surface.</summary>
    private void OpenComposer(ImageFilePreviewViewModel model)
    {
        RegionComposer.DataContext = model.RegionReview;
    }

    private void EndDrag()
    {
        dragStart = null;
        RegionBox.IsVisible = false;
    }

    /// <summary>
    /// The rectangle a drag describes, in fractions of the layer, or null when it is too small to be a selection (a click). The
    /// same normalization the store needs: the view only ever hands over fractions, never pixels.
    /// </summary>
    private static (double X, double Y, double Width, double Height)? Normalize(Point start, Point end, Size bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return null;
        }

        var left = Math.Clamp(Math.Min(start.X, end.X) / bounds.Width, 0, 1);
        var top = Math.Clamp(Math.Min(start.Y, end.Y) / bounds.Height, 0, 1);
        var right = Math.Clamp(Math.Max(start.X, end.X) / bounds.Width, 0, 1);
        var bottom = Math.Clamp(Math.Max(start.Y, end.Y) / bounds.Height, 0, 1);
        // Below a couple of percent the drag was a click: a comment about "here" that covers nothing is worse than none.
        return right - left < 0.02 || bottom - top < 0.02 ? null : (left, top, right - left, bottom - top);
    }

    private void ShowBox(Point start, Point end)
    {
        var left = Math.Min(start.X, end.X);
        var top = Math.Min(start.Y, end.Y);
        Canvas.SetLeft(RegionBox, left);
        Canvas.SetTop(RegionBox, top);
        RegionBox.Width = Math.Abs(start.X - end.X);
        RegionBox.Height = Math.Abs(start.Y - end.Y);
        RegionBox.IsVisible = true;
    }
}
