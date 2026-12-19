using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.App.Services;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The one drawer a segment opens: a step's arguments and output, a reasoning stretch, or a merged run's steps. Three things
/// live here rather than in the view model: the clock that keeps a running call's output fresh while the drawer is open (one
/// timer, only while it is both running and visible, so a closed drawer costs nothing), the click that opens a script's
/// reported path in the editor (the target is carried as a plain string, and the row template cannot reach the launcher), and
/// the panel's height - a share of the transcript it was opened in, which the reader can trade against the transcript with the
/// grip at the bottom. The body always opens at its beginning and resets to it when another segment is selected.
/// </summary>
public partial class TurnBarDrawer : UserControl
{
    /// <summary>Where the panel opens: a share of the transcript, so the reader keeps the turn above it in view.</summary>
    private const double Share = 0.4;

    /// <summary>The smallest useful panel: one header line and a few lines of output.</summary>
    private const double MinimumBodyHeight = 120;

    /// <summary>Used when the drawer is not hosted by a transcript (a preview, a test): the panel still keeps a ceiling.</summary>
    private const double FallbackBodyHeight = 480;

    private DispatcherTimer? clock;
    private TurnBarViewModel? bar;
    private TurnStepViewModel? shownStep;
    private Control? host;
    private bool dragging;
    private bool dragged;
    private double dragStart;
    private double dragOrigin;

    public TurnBarDrawer()
    {
        InitializeComponent();
        AddHandler(Button.ClickEvent, OnPathClick, RoutingStrategies.Bubble);
        DataContextChanged += (_, _) => Hook();
        AttachedToVisualTree += (_, _) => Hook();
        DetachedFromVisualTree += (_, _) =>
        {
            clock?.Stop();
            if (bar is not null)
            {
                bar.PropertyChanged -= OnBarChanged;
            }

            Watch(null);
        };

        DrawerGrip.PointerPressed += OnGripPressed;
        DrawerGrip.PointerMoved += OnGripMoved;
        DrawerGrip.PointerReleased += OnGripReleased;
        DrawerGrip.PointerCaptureLost += (_, _) => dragging = false;
    }

    private void Hook()
    {
        var model = DataContext as TurnBarViewModel;
        if (!ReferenceEquals(model, bar))
        {
            if (bar is not null)
            {
                bar.PropertyChanged -= OnBarChanged;
            }

            bar = model;
            shownStep = bar?.Selected;
            if (bar is not null)
            {
                bar.PropertyChanged += OnBarChanged;
            }

            // Another bar (a recycled row, another turn): the panel opens at the top of its default ceiling, never at the
            // height or the scroll position the previous one was left in - those belong to the segment they were read in.
            DrawerBody.MaxHeight = double.PositiveInfinity;
            DrawerBody.Offset = default;
            dragged = false;
        }

        Watch(FindTranscript());
        EnsureClock();
        ApplyCeiling();
    }

    /// <summary>The transcript list this drawer was opened in, or null in a host that has none.</summary>
    private Control? FindTranscript()
    {
        for (Visual? current = this.GetVisualParent(); current is not null; current = current.GetVisualParent())
        {
            if (current is TranscriptListView or ListBox)
            {
                return (Control)current;
            }
        }

        for (var parent = Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is TranscriptListView or ListBox)
            {
                return parent as Control;
            }
        }

        return null;
    }

    /// <summary>Follows the host list's height: a window resize moves the ceiling with it.</summary>
    private void Watch(Control? list)
    {
        if (ReferenceEquals(host, list))
        {
            return;
        }

        if (host is not null)
        {
            host.SizeChanged -= OnHostResized;
        }

        host = list;
        if (host is not null)
        {
            host.SizeChanged += OnHostResized;
        }
    }

    private void OnHostResized(object? sender, SizeChangedEventArgs e) => ApplyCeiling();

    /// <summary>Where the panel opens: a share of the transcript, never less than one usable block.</summary>
    private double OpeningCeiling()
    {
        var available = host?.Bounds.Height ?? 0;
        if (available <= 0.0 && TopLevel.GetTopLevel(this) is { } root)
        {
            available = root.ClientSize.Height;
        }

        return available > 0 ? Math.Max(MinimumBodyHeight, available * Share) : FallbackBodyHeight;
    }

    /// <summary>
    /// The tallest the panel may be dragged: the whole body, the height at which its own scroll bar is gone. The reader asked
    /// for "drag until the content is complete, then it stops", so the body's own extent is the only limit - no share of the
    /// transcript caps it.
    /// </summary>
    private double DragCeiling() => Math.Max(MinimumBodyHeight, DrawerBody.Extent.Height);

    /// <summary>
    /// Keeps the opening height inside the share. Once the reader has dragged the grip the share no longer applies: from then
    /// on the panel is where they put it, and only the window moving takes it back to its opening size.
    /// </summary>
    private void ApplyCeiling()
    {
        if (!dragged)
        {
            DrawerBody.MaxHeight = Math.Min(DrawerBody.MaxHeight, OpeningCeiling());
        }
    }

    private void OnGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(DrawerGrip).Properties.IsLeftButtonPressed)
        {
            return;
        }

        dragging = true;
        dragStart = e.GetPosition(this).Y;
        dragOrigin = DrawerBody.Bounds.Height;
        e.Pointer.Capture(DrawerGrip);
        e.Handled = true;
    }

    private void OnGripMoved(object? sender, PointerEventArgs e)
    {
        if (!dragging)
        {
            return;
        }

        // The grip is the bottom edge: dragging it down makes the panel taller, up hands the height back to the transcript.
        var wanted = dragOrigin + (e.GetPosition(this).Y - dragStart);
        dragged = true;
        DrawerBody.MaxHeight = Math.Clamp(wanted, MinimumBodyHeight, DragCeiling());
        e.Handled = true;
    }

    private void OnGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!dragging)
        {
            return;
        }

        dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    internal void ResetForReuse()
    {
        clock?.Stop();
        DrawerBody.ClearValue(ScrollViewer.OffsetProperty);
        DrawerCard.ResetForReuse();
    }

    private void OnBarChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(TurnBarViewModel.Selected), StringComparison.Ordinal)
            && !ReferenceEquals(shownStep, bar?.Selected))
        {
            // A new segment starts at the beginning of its body; the scroll position belongs to the segment it was read in.
            shownStep = bar?.Selected;
            DrawerBody.Offset = default;
        }

        EnsureClock();
    }

    /// <summary>One 100 ms clock while a running tool's drawer is open; stopped the moment it is not.</summary>
    private void EnsureClock()
    {
        var live = bar is { IsSingleTool: true, IsRunningStep: true } running ? running : null;
        if (live is null)
        {
            clock?.Stop();
            return;
        }

        if (clock is null)
        {
            clock = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) =>
            {
                if (bar is { IsSingleTool: true, IsRunningStep: true })
                {
                    bar.RefreshLiveOutput();
                }
                else
                {
                    clock?.Stop();
                }
            });
        }

        if (!clock.IsEnabled)
        {
            clock.Start();
        }
    }

    /// <summary>A reported path is a button whose <c>Tag</c> is the path: it opens through the one link launcher.</summary>
    private void OnPathClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { Tag: string { Length: > 0 } path } button)
        {
            _ = LinkLauncher.OpenAsync(button, path);
        }
    }
}
