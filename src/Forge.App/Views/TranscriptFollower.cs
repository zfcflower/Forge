using System.Collections;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Workbench.Controls;

namespace Forge.App.Views;

/// <summary>
/// Scroll behaviour of a transcript list: it follows the reply while the user stays at the bottom; once the user scrolls
/// away (wheel, scroll bar, keys) it stops and shows a floating "follow replies" button that jumps back and resumes
/// following. While a turn is partly on screen but its user message has scrolled off the top, that message floats at the
/// top (click it to jump back to it). The list itself is untouched; the two overlays are added next to it.
/// </summary>
internal sealed class TranscriptFollower
{
    private const double BottomSlack = 2;
    private const double StickyOpacity = 0.9;
    private const double StickyInset = 12;
    private const double LocateOutsideBy = 1;
    private const double PrefetchRunway = 4;

    private readonly TranscriptListView list;
    private readonly ScrollViewer scroller;
    private readonly Border sticky;
    private readonly TextBlock stickyText;
    private readonly TextBlock stickyTip;
    private readonly Button follow;
    private readonly Func<Task<bool>>? loadOlder;
    private INotifyCollectionChanged? items;
    private TranscriptViewModel? transcript;
    private UserMessageViewModel? stickyMessage;
    private bool following = true;
    private bool detached;
    private bool prefetchArmed = true;
    private bool prefetchStopped;
    private double prefetchOffset;
    private double prefetchExtent;
    private int stickyIndex = -1;

    private TranscriptFollower(TranscriptListView list, Panel host, Func<Task<bool>>? loadOlder)
    {
        this.list = list;
        this.loadOlder = loadOlder;
        scroller = list.Scroller;

        stickyText = new TextBlock
        {
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(StickyInset, 0, StickyInset, 0),
        };
        stickyText.Bind(TextBlock.ForegroundProperty, stickyText.GetResourceObservable("TextPrimaryBrush"));

        var band = new Border { Opacity = StickyOpacity, BorderThickness = new Thickness(0, 0, 0, 1) };
        band.Bind(Border.BackgroundProperty, band.GetResourceObservable("PanelBandBrush"));
        band.Bind(Border.BorderBrushProperty, band.GetResourceObservable("BorderBrush"));
        sticky = new Border
        {
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = PanelChrome.TitleBarHeight,
            BorderThickness = new Thickness(0),
            IsVisible = false,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new Grid { Children = { band, stickyText } },
        };
        stickyTip = ToolTipText.Wrap(null);
        ToolTip.SetTip(sticky, stickyTip);
        sticky.Bind(Border.BoxShadowProperty, sticky.GetResourceObservable("ShadowSticky"));
        sticky.PointerPressed += OnStickyPressed;

        var followIcon = new FluentIcon { Width = 16, Height = 16 };
        followIcon.Bind(FluentIcon.DataProperty, followIcon.GetResourceObservable("IconChatArrowBackDown"));
        follow = new Button
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 12, 12),
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1),
            IsVisible = false,
            Classes = { "icon" },
            Content = followIcon,
        };
        follow.Bind(TemplatedControl.BackgroundProperty, follow.GetResourceObservable("CardBackgroundBrush"));
        follow.Bind(TemplatedControl.BorderBrushProperty, follow.GetResourceObservable("BrandSoftBrush"));
        follow.Bind(TemplatedControl.ForegroundProperty, follow.GetResourceObservable("BrandActionBrush"));
        follow.Click += (_, _) => Resume();
        RefreshText();

        foreach (var overlay in new Control[] { sticky, follow })
        {
            Grid.SetRow(overlay, Grid.GetRow(list));
            Grid.SetColumn(overlay, Grid.GetColumn(list));
            Grid.SetRowSpan(overlay, Grid.GetRowSpan(list));
            Grid.SetColumnSpan(overlay, Grid.GetColumnSpan(list));
            host.Children.Add(overlay);
        }

        list.Panel.FollowTail = true;
        scroller.ScrollChanged += OnScrollChanged;
        scroller.AddHandler(InputElement.PointerPressedEvent, OnScrollerPressed, RoutingStrategies.Tunnel);
        list.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        list.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        list.PropertyChanged += OnListPropertyChanged;
        list.AttachedToVisualTree += (_, _) =>
        {
            detached = false;
            Loc.Instance.LanguageChanged += OnLanguageChanged;
            Hook(list.ItemsSource as INotifyCollectionChanged);
            RefreshText();
        };
        list.DetachedFromVisualTree += (_, _) =>
        {
            detached = true;
            Loc.Instance.LanguageChanged -= OnLanguageChanged;
            Hook(null);
        };
        Hook(list.ItemsSource as INotifyCollectionChanged);
    }

    /// <summary>
    /// Installs the behaviour on <paramref name="list"/>, whose parent must be a panel (the overlays join it).
    /// <paramref name="loadOlder"/> asks for the page above when the reader gets close to the top; it answers whether the
    /// behaviour may ask again on a later scroll. A transcript without paging (a sub-agent's) passes none.
    /// </summary>
    public static TranscriptFollower? Attach(TranscriptListView list, Func<Task<bool>>? loadOlder = null) =>
        list.Parent is Panel host ? new TranscriptFollower(list, host, loadOlder) : null;

    /// <summary>Whether the list is following the reply (kept at the bottom as it grows).</summary>
    internal bool IsFollowing => following;

    internal void StopFollowing() => SetFollowing(false);

    /// <summary>Brings one list item to the top of the viewport and stops following.</summary>
    internal void Locate(int index) => BringToTop(index, message: false);

    private void SetFollowing(bool value)
    {
        if (following == value)
        {
            return;
        }

        following = value;
        list.Panel.FollowTail = value;
        UpdateOverlays();
    }

    private void BindTranscript(TranscriptViewModel? value)
    {
        if (transcript is not null)
        {
            transcript.Prepended -= OnPrepended;
        }

        transcript = value;
        prefetchArmed = true;
        prefetchStopped = false;
        if (transcript is not null)
        {
            transcript.Prepended += OnPrepended;
        }
    }

    private void Hook(INotifyCollectionChanged? source)
    {
        if (items is not null)
        {
            items.CollectionChanged -= OnItemsChanged;
        }

        BindTranscript((source as TranscriptRowCollection)?.Owner);
        items = source;
        if (items is not null)
        {
            items.CollectionChanged += OnItemsChanged;
        }
    }

    private void OnListPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (!detached && e.Property == TranscriptListView.ItemsSourceProperty)
        {
            Hook(list.ItemsSource as INotifyCollectionChanged);
            Resume();
        }
    }

    private void OnScrollerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual visual)
        {
            return;
        }

        if (visual.FindAncestorOfType<ScrollBar>(includeSelf: true) is { } bar
            && ReferenceEquals(bar.FindAncestorOfType<ScrollViewer>(), scroller))
        {
            SetFollowing(false);
        }
        else if (e.GetCurrentPoint(null).Properties.IsLeftButtonPressed
                 && visual.FindAncestorOfType<Button>(includeSelf: true) is { } button
                 && button.Classes.Contains("link"))
        {
            SetFollowing(false);
        }
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0 || e.KeyModifiers == KeyModifiers.Shift)
        {
            return;
        }

        if (e.Source is Visual source && InnerViewerTakesWheel(source, e.Delta.Y))
        {
            return;
        }

        if (e.Delta.Y > 0 && CanScrollUp)
        {
            SetFollowing(false);
        }
    }

    /// <summary>Whether a scroll viewer between the wheel's source and the transcript consumes this vertical wheel: it may
    /// scroll vertically and still has room in that direction. A horizontal-only code view does not.</summary>
    private bool InnerViewerTakesWheel(Visual source, double deltaY)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is ScrollViewer viewer && !ReferenceEquals(viewer, scroller) && ScrollsVertically(viewer, deltaY))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ScrollsVertically(ScrollViewer viewer, double deltaY)
    {
        if (viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled
            || viewer.Extent.Height <= viewer.Viewport.Height + 0.5)
        {
            return false;
        }

        var max = viewer.Extent.Height - viewer.Viewport.Height;
        return deltaY > 0 ? viewer.Offset.Y > 0.5 : viewer.Offset.Y < max - 0.5;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && e.Source is Button { } pressed && pressed.Classes.Contains("link"))
        {
            SetFollowing(false);
        }

        if (e.Key is Key.PageUp or Key.Home or Key.Up && e.Source is not TextBox && CanScrollUp)
        {
            SetFollowing(false);
        }
    }

    private void Resume()
    {
        SetFollowing(true);
        list.ScrollToEnd();
        UpdateOverlays();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (transcript?.IsPrepending == true)
        {
            SetFollowing(false);
            return;
        }

        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { Count: > 0 } added
            && added[^1] is UserMessageViewModel)
        {
            SetFollowing(true);
        }
    }

    private bool CanScrollUp => scroller.Offset.Y > 0.5;

    private bool AtBottom => scroller.Offset.Y >= scroller.Extent.Height - scroller.Viewport.Height - BottomSlack;

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var contentChanged = Math.Abs(e.ExtentDelta.Y) > 0.5 || Math.Abs(e.ViewportDelta.Y) > 0.5;
        if (!following && !contentChanged && AtBottom)
        {
            SetFollowing(true);
        }

        UpdateOverlays();
        TryPrefetch();
    }

    private void TryPrefetch()
    {
        if (loadOlder is null || prefetchStopped || following)
        {
            return;
        }

        if (!prefetchArmed)
        {
            var shortTranscript = scroller.Extent.Height <= scroller.Viewport.Height;
            var movedTop = Math.Abs(scroller.Offset.Y - prefetchOffset);
            var movedBottom = Math.Abs((scroller.Extent.Height - scroller.Offset.Y) - (prefetchExtent - prefetchOffset));
            var moved = Math.Max(movedTop, movedBottom) >= scroller.Viewport.Height - 0.5;
            var grew = scroller.Extent.Height - prefetchExtent >= scroller.Viewport.Height - 0.5;
            if (!shortTranscript && !moved && !grew)
            {
                return;
            }

            prefetchArmed = true;
        }

        if (scroller.Offset.Y > PrefetchRunway * scroller.Viewport.Height)
        {
            return;
        }

        prefetchArmed = false;
        prefetchOffset = scroller.Offset.Y;
        prefetchExtent = scroller.Extent.Height;
        _ = AskAsync(loadOlder);
    }

    private async Task AskAsync(Func<Task<bool>> load)
    {
        bool again;
        try
        {
            again = await load().ConfigureAwait(true);
        }
        catch (Exception)
        {
            // The view model owns its failures (the red line is its retry); a probe that threw must not take the
            // transcript's scroll behaviour down with it.
            again = false;
        }

        if (!again)
        {
            prefetchStopped = true;
        }
    }

    private void OnPrepended(object? sender, EventArgs e)
    {
        SetFollowing(false);
        prefetchStopped = false;
        prefetchOffset = list.Panel.Offset.Y;
        prefetchExtent = list.Panel.Extent.Height;

        var shortTranscript = prefetchExtent <= list.Panel.Viewport.Height;
        prefetchArmed = shortTranscript;
        UpdateOverlays();
        if (shortTranscript)
        {
            Dispatcher.UIThread.Post(TryPrefetch, DispatcherPriority.Background);
        }
    }

    private void UpdateOverlays()
    {
        follow.IsVisible = !following && scroller.Extent.Height > scroller.Viewport.Height + BottomSlack;
        UpdateSticky();
    }

    private void UpdateSticky()
    {
        stickyIndex = -1;
        UserMessageViewModel? found = null;
        if (list.ItemsSource is IList source && source.Count > 0)
        {
            var first = list.Panel.FirstVisibleIndex;
            if (first >= 0 && first < source.Count)
            {
                var candidate = list.Panel.GetItemViewportTop(first) is >= 0 ? first - 1 : first;
                for (var i = Math.Min(candidate, source.Count - 1); i >= 0; i--)
                {
                    if (source[i] is UserMessageViewModel message)
                    {
                        stickyIndex = i;
                        found = message;
                        break;
                    }
                }
            }
        }

        if (found is not null)
        {
            if (!ReferenceEquals(stickyMessage, found))
            {
                stickyMessage = found;
                stickyText.Text = found.Text;
                stickyTip.Text = found.Text;
            }

            sticky.IsVisible = true;
        }
        else
        {
            stickyMessage = null;
            sticky.IsVisible = false;
        }
    }

    private void OnStickyPressed(object? sender, PointerPressedEventArgs e)
    {
        if (stickyIndex < 0)
        {
            return;
        }

        LocateMessage(stickyIndex);
        e.Handled = true;
    }

    private void LocateMessage(int index) => BringToTop(index, message: true);

    private void BringToTop(int index, bool message)
    {
        if (index < 0 || index >= list.ItemCount)
        {
            return;
        }

        StopFollowing();
        list.Panel.AllowNextBringIntoView();
        list.Panel.ScrollIndexToViewportY(index, message ? PanelChrome.TitleBarHeight + LocateOutsideBy : 0);

        if (!message)
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                if (list.ContainerFromIndex(index) is not { } container)
                {
                    return;
                }

                var anchorBox = MessageBubble(container) ?? container;
                if (anchorBox.TranslatePoint(default, scroller) is not { } point)
                {
                    return;
                }

                var target = point.Y - (PanelChrome.TitleBarHeight + LocateOutsideBy);
                scroller.Offset = new Vector(scroller.Offset.X, Math.Max(0, scroller.Offset.Y + target));
            },
            DispatcherPriority.Background);
    }

    private static SelectableCard? MessageBubble(Control container) =>
        container.GetVisualDescendants()
            .OfType<SelectableCard>()
            .FirstOrDefault(card => card.Classes.Contains("user-bubble"));

    private void OnLanguageChanged(object? sender, EventArgs e) => RefreshText();

    private void RefreshText()
    {
        ToolTip.SetTip(follow, TranscriptScrollStrings.TranscriptFollow);
        AutomationProperties.SetName(follow, TranscriptScrollStrings.TranscriptFollow);
    }
}
