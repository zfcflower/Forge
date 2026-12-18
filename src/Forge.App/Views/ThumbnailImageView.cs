using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// An <see cref="Image"/> whose source is the bound <see cref="ImageThumbnailViewModel"/>: it drives decode and release from
/// the visual tree, so a thumbnail scrolled out of a virtualized transcript, a closed drawer, or an inactive tab gives its
/// decoded bitmap back when the control detaches and decodes again (off the UI thread) when it attaches.
/// </summary>
internal sealed class ThumbnailImageView : Image
{
    private ImageThumbnailViewModel? bound;
    private bool attached;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        Bind(DataContext as ImageThumbnailViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        Bind(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (attached)
        {
            Bind(DataContext as ImageThumbnailViewModel);
        }
    }

    private void Bind(ImageThumbnailViewModel? next)
    {
        if (ReferenceEquals(bound, next))
        {
            return;
        }

        var previous = bound;
        if (previous is not null)
        {
            previous.PropertyChanged -= OnThumbnailChanged;
            bound = null;
            Source = null;
            previous.DetachView();
        }

        bound = next;
        if (next is null)
        {
            Source = null;
            return;
        }

        next.PropertyChanged += OnThumbnailChanged;
        next.AttachView();
        UpdateSource();
    }

    private void OnThumbnailChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImageThumbnailViewModel.Thumbnail))
        {
            UpdateSource();
        }
    }

    private void UpdateSource() => Source = bound?.Thumbnail;
}
