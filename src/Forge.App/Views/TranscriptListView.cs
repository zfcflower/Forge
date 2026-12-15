using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Forge.App.Resources;

namespace Forge.App.Views;

/// <summary>
/// Lightweight host for <see cref="TranscriptPanel"/> wrapped in a <see cref="ScrollViewer"/> (no <c>ListBox</c> /
/// <c>ListBoxItem</c> selection shell). Forwards <see cref="ItemsSource"/>, <see cref="ItemTemplate"/>, and
/// <see cref="Padding"/>, and freezes scrollbar thumb scale while dragging the host's vertical scrollbar.
/// </summary>
internal sealed class TranscriptListView : Decorator
{
    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<TranscriptListView, IEnumerable?>(nameof(ItemsSource));

    public static readonly StyledProperty<IDataTemplate?> ItemTemplateProperty =
        AvaloniaProperty.Register<TranscriptListView, IDataTemplate?>(nameof(ItemTemplate));

    private readonly ScrollViewer scroller;
    private readonly TranscriptPanel panel;

    public TranscriptListView()
    {
        Styles.Add(new TranscriptStyles());
        panel = new TranscriptPanel();
        scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = panel,
        };
        Child = scroller;

        scroller.AddHandler(Thumb.DragStartedEvent, OnThumbDragStarted, RoutingStrategies.Bubble, handledEventsToo: true);
        scroller.AddHandler(Thumb.DragCompletedEvent, OnThumbDragCompleted, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public IDataTemplate? ItemTemplate
    {
        get => GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    internal ScrollViewer Scroller => scroller;

    internal TranscriptPanel Panel => panel;

    internal int ItemCount => panel.ItemCount;

    internal void ScrollIntoView(int index) => panel.ScrollIntoView(index);

    internal void ScrollIntoView(object? item) => panel.ScrollIntoView(item);

    internal void ScrollToEnd() => panel.ScrollToEnd();

    internal Control? ContainerFromIndex(int index) => panel.ContainerFromIndex(index);

    internal Control? ContainerFromItem(object? item) => panel.ContainerFromItem(item);

    internal int IndexFromContainer(Control? container) => panel.IndexFromContainer(container);

    internal object? ItemFromContainer(Control? container) => panel.ItemFromContainer(container);

    internal IReadOnlyList<Control> GetRealizedContainers() => panel.GetRealizedContainers();

    protected override Size MeasureOverride(Size availableSize)
    {
        scroller.Measure(availableSize);
        return scroller.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        scroller.Arrange(new Rect(finalSize));
        return finalSize;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsSourceProperty)
        {
            panel.ItemsSource = change.GetNewValue<IEnumerable?>();
        }
        else if (change.Property == ItemTemplateProperty)
        {
            panel.ItemTemplate = change.GetNewValue<IDataTemplate?>();
        }
        else if (change.Property == PaddingProperty)
        {
            panel.Padding = change.GetNewValue<Thickness>();
        }
    }

    private void OnThumbDragStarted(object? sender, VectorEventArgs e)
    {
        if (IsOwnVerticalScrollBar(e.Source as Visual))
        {
            panel.BeginThumbDrag();
        }
    }

    private void OnThumbDragCompleted(object? sender, VectorEventArgs e)
    {
        if (IsOwnVerticalScrollBar(e.Source as Visual))
        {
            panel.EndThumbDrag();
        }
    }

    private bool IsOwnVerticalScrollBar(Visual? source) =>
        source is not null
        && source.FindAncestorOfType<ScrollBar>(includeSelf: true) is { Orientation: Orientation.Vertical } bar
        && ReferenceEquals(bar.FindAncestorOfType<ScrollViewer>(), scroller);
}
