using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// Renders a <see cref="TurnTextViewModel"/> as either muted process narration or the final answer card, sharing a
/// single <see cref="ChatMarkdownView"/> instance across both states and supporting zero-allocation recycling.
/// </summary>
public partial class TurnTextView : UserControl, IRecyclableRowView
{
    private readonly ChatMarkdownView markdown = new();
    private TurnTextViewModel? bound;

    public TurnTextView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (bound is not null)
        {
            bound.PropertyChanged -= OnModelPropertyChanged;
            bound.PropertyChanged += OnModelPropertyChanged;
            PlaceMarkdown();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (bound is not null)
        {
            bound.PropertyChanged -= OnModelPropertyChanged;
        }

        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        var next = DataContext as TurnTextViewModel;
        if (ReferenceEquals(bound, next))
        {
            return;
        }

        if (bound is not null)
        {
            bound.PropertyChanged -= OnModelPropertyChanged;
        }

        bound = next;
        if (bound is not null)
        {
            bound.PropertyChanged += OnModelPropertyChanged;
        }

        PlaceMarkdown();
    }

    void IRecyclableRowView.ResetForReuse()
    {
        if (bound is not null)
        {
            bound.PropertyChanged -= OnModelPropertyChanged;
            bound = null;
        }

        IntermediateHost.Child = null;
        FinalHost.Child = null;
        markdown.ClearValue(DataContextProperty);
        markdown.ResetForReuse();
        FinalCard.ResetForReuse();
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TurnTextViewModel.IsIntermediate) or nameof(TurnTextViewModel.IsFinal))
        {
            PlaceMarkdown();
        }
    }

    private void PlaceMarkdown()
    {
        if (bound is null)
        {
            IntermediateHost.Child = null;
            FinalHost.Child = null;
            markdown.ClearValue(DataContextProperty);
            markdown.ResetForReuse();
            InvalidateMeasure();
            return;
        }

        markdown.DataContext = bound;
        var target = bound.IsIntermediate ? IntermediateHost : FinalHost;
        var other = bound.IsIntermediate ? FinalHost : IntermediateHost;
        if (!ReferenceEquals(target.Child, markdown))
        {
            other.Child = null;
            target.Child = markdown;
        }

        InvalidateMeasure();
    }
}
