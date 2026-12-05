using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using SubAgentStatus = Forge.Abstractions.SubAgentStatus;
using Forge.App.ViewModels;

namespace Forge.App.Workbench.Controls;

/// <summary>What a tab's leading glyph says besides which kind of thing the tab is.</summary>
internal enum TabIconTone
{
    /// <summary>The template's own tab-foreground colours (muted at rest, primary over the pointer, primary when active).</summary>
    Default,

    /// <summary>A conversation whose turn is running right now.</summary>
    Running,

    /// <summary>A history tab - a replayed or restored sub-agent that is not live.</summary>
    History,
}

/// <summary>
/// One tab of a <see cref="PanelTabStrip"/>: the title, the active silhouette and the close button. Interaction is not
/// handled here — presses are forwarded to the strip, which owns the drag, reorder and float-out state.
/// </summary>
internal sealed partial class TabHeaderView : TemplatedControl
{
    /// <summary>Radius of the two top corners, measured on the frame's outer edge.</summary>
    private const double Radius = 5;

    /// <summary>
    /// Radius of the outward fillet at the two bottom corners, measured on the frame's outer edge: the frame leaves the
    /// tab's sides and curves outward as it reaches the title bar's bottom line, so the active tab widens into the panel
    /// body below instead of ending on a square step. Larger than the top corner rounds on purpose — the foot only works
    /// if the flare reads at a glance — but kept a notch under it so the neighbouring tab never feels crowded.
    /// </summary>
    private const double FootRadius = 5;

    /// <summary>Horizontal span of the short, tangent-matched transition from the divider row into the inner foot arc.</summary>
    private const double FootBandTransition = 2.5;

    /// <summary>Thickness of the frame.</summary>
    private const double FrameThickness = 1;

    private PanelIconButton? closeButton;
    private TabModel? watched;
    private INotifyPropertyChanged? watchedContent;

    /// <summary>The tip's content: the tab's whole text, wrapped so the tooltip's own width cap cannot clip it.</summary>
    private readonly TextBlock tipText = Views.ToolTipText.Wrap(null);
    private Size silhouetteSize;
    private StreamGeometry? silhouette;
    private StreamGeometry? frame;

    static TabHeaderView()
    {
        ModelProperty.Changed.AddClassHandler<TabHeaderView>((header, _) => header.ApplyModel());
        IsActiveProperty.Changed.AddClassHandler<TabHeaderView>((header, e) =>
        {
            header.PseudoClasses.Set(":selected", e.NewValue is true);
            header.ApplyIcon();
        });
        AffectsRender<TabHeaderView>(IsActiveProperty, BackgroundProperty, BorderBrushProperty);
    }

    /// <summary>The strip that owns this header; presses and the close button are routed through it.</summary>
    public PanelTabStrip? Strip { get; set; }

    /// <summary>Backdrop brush of the active tab; the theme keeps the rest transparent.</summary>
    [GeneratedStyledProperty]
    public partial TabModel? Model { get; set; }

    [GeneratedStyledProperty]
    public partial string? TabTitle { get; set; }

    /// <summary>
    /// The close box's offer, as the user sees it: the tab's own <see cref="TabModel.IsClosable"/>, minus the rule that a
    /// live sub-agent's tab - the window onto a run in progress - is closed by no user gesture until its run ends.
    /// </summary>
    [GeneratedStyledProperty]
    public partial bool IsClosable { get; set; }

    [GeneratedStyledProperty]
    public partial bool IsActive { get; set; }

    /// <summary>
    /// True for a tab whose kind draws a leading icon: a conversation's chat bubble, or the document a file preview opens
    /// with — the same glyph the file tree draws before the file's name. Other kinds reserve no icon slot and carry their
    /// marker in the title text.
    /// </summary>
    [GeneratedStyledProperty]
    public partial bool IsIconVisible { get; set; }

    /// <summary>The leading glyph, already resolved to the active/inactive variant of this tab's kind by <see cref="ApplyIcon"/>.</summary>
    /// <summary>
    /// The glyph this tab leads with: a conversation wears the chat bubble, a file preview wears the same document the
    /// file tree puts in front of the file's name, and the remaining kinds carry their marker in the title text alone.
    /// </summary>
    [GeneratedStyledProperty]
    public partial Geometry? Icon { get; set; }

    /// <summary>
    /// What the leading glyph's colour says besides "this kind of thing": a conversation whose turn is running wears the
    /// accent colour, a history tab (a replayed or restored sub-agent) wears the muted one, and everything else takes the
    /// template's own tab-foreground colours. The tone is an attribute so the template can pick the brush with a style
    /// instead of the header writing one onto the icon.
    /// </summary>
    [GeneratedStyledProperty]
    public partial TabIconTone IconTone { get; set; }

    /// <summary>Automation id of the close button, so the tab's own close box can be clicked.</summary>
    [GeneratedStyledProperty]
    public partial string? CloseAutomationId { get; set; }

    /// <summary>Refreshes the visuals after the tab model changed a property the header shows.</summary>
    public void Refresh()
    {
        if (Model is not { } tab)
        {
            return;
        }

        // A tab's content can be re-bound in place (OpenTab does that); the tone follows the content, so it follows the swap.
        WatchContent(tab.Content);
        TabTitle = tab.Title;
        ApplyClosable();
        IsActive = ReferenceEquals(tab, tab.Group?.ActiveTab);
        ApplyIcon();
        AutomationProperties.SetName(this, tab.Title);
        // The tab is titled by the sub-agent's own id (`Worker-3`) and says nothing about the task, so the tip carries the
        // task in full. An agent session is titled by the child's name alone, so its tip carries the whole "root › child"
        // - otherwise the root it hangs under would be readable nowhere. Everything else tips with the tab's own title.
        // Wrapped, because the tooltip has a width cap of its own and a one-line string is clipped there without any
        // ellipsis to tell the reader something was left out.
        tipText.Text = tab.Content switch
        {
            SubAgentViewModel agent => agent.Task,
            SessionWorkspaceViewModel { IsAgentSession: true } session => session.AgentFullTitle,
            _ => tab.Title,
        };
        ToolTip.SetTip(this, tipText);
    }

    /// <summary>
    /// Resolves the tab's leading glyph: the same one the project tree paints for that row, so the tab and the tree never
    /// disagree about what a conversation is - a session's chat bubble (filled while its tab is active), an agent session's
    /// mention bubble, a sub-agent's conversation-and-return glyph, the file tree's document for a file preview, and nothing
    /// for the kinds that spell themselves out in the title.
    /// </summary>
    private void ApplyIcon()
    {
        var (rest, active) = Model switch
        {
            // The tree's own glyphs for the rows whose tab used to fall back to the plain chat bubble: the agent session's
            // mention bubble, and the sub-agent's conversation-and-return glyph - the lock for the last level, which is any
            // agent that hangs under another agent rather than directly under the session.
            { Content: SubAgentViewModel { IsFirstLevel: true } } =>
                (TreeIcons.ChatArrowBackDown, TreeIcons.ChatArrowBackDownFilled),
            { Content: SubAgentViewModel } => (TreeIcons.ChatLock, TreeIcons.ChatLockFilled),
            { Content: SessionWorkspaceViewModel { IsAgentSession: true } } =>
                (TreeIcons.CommentMention, TreeIcons.CommentMentionFilled),
            { Kind: TabKind.Session or TabKind.SubAgent } =>
                (WorkbenchIcons.Find(this, "IconChat"), WorkbenchIcons.Find(this, "IconChatFilled")),
            { Kind: TabKind.FilePreview } => (TreeIcons.File, null),
            { Kind: TabKind.Question } => (WorkbenchIcons.Find(this, "IconInfo"), null),
            _ => (null, null),
        };

        IsIconVisible = rest is not null;
        Icon = IsActive && active is not null ? active : rest;
        ApplyIconTone();
    }

    /// <summary>
    /// What the icon's colour reads: running beats history (a read-only tab is never running), and a tab that is neither
    /// keeps the template's colours. Only conversations have a tone - a file preview's document says nothing about a turn.
    /// </summary>
    private void ApplyIconTone() => IconTone = Model?.Content switch
    {
        SessionWorkspaceViewModel { IsRunning: true } => TabIconTone.Running,
        SubAgentViewModel { Status: SubAgentStatus.Running } => TabIconTone.Running,
        SubAgentViewModel { IsReadOnly: true } => TabIconTone.History,
        _ => TabIconTone.Default,
    };

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (closeButton is not null)
        {
            closeButton.Click -= OnCloseClick;
        }

        closeButton = e.NameScope.Find<PanelIconButton>("PART_Close");
        if (closeButton is not null)
        {
            closeButton.Click += OnCloseClick;
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (silhouetteSize != finalSize)
        {
            InvalidateVisual();
        }

        return base.ArrangeOverride(finalSize);
    }

    /// <summary>
    /// Draws the active tab: its body, whose top corners are rounded and whose two bottom corners turn outward through
    /// <see cref="FootRadius"/> into the title bar's bottom line, and a <see cref="FrameThickness"/> frame inside that
    /// outline. Drawn here rather than by the template's border because a border can only round a corner inward. The frame
    /// is a filled ring between the outline and its own concentric-and-straight inward offset — the ring's foot band and
    /// the divider line then sit on the same pixel row for the whole joint, so no hairline tangent survives anywhere.
    /// </summary>
    public override void Render(DrawingContext context)
    {
        var active = IsActive;
        // A pseudo-class is not a style class: it lives in PseudoClasses, and `Classes` only ever holds the view's own names.
        var focused = PseudoClasses.Contains(":focus-visible");
        if (!active && !focused)
        {
            return;
        }

        var size = Bounds.Size;
        if (size.Width <= 2 * FootRadius || size.Height <= Radius + FootRadius)
        {
            return;
        }

        if (silhouetteSize != size || silhouette is null || frame is null)
        {
            silhouetteSize = size;
            silhouette = BuildSilhouette(size);
            frame = BuildFrame(size);
        }

        if (active && Background is { } fill)
        {
            context.DrawGeometry(fill, null, silhouette);
        }

        if (BorderBrush is { } border)
        {
            context.DrawGeometry(border, null, frame);
        }
    }

    /// <summary>The tab's body: its box, rounded on top and widened by <see cref="FootRadius"/> at the bottom.</summary>
    private static StreamGeometry BuildSilhouette(Size size)
    {
        var right = size.Width;
        var bottom = size.Height;
        var corner = new Size(Radius, Radius);
        var foot = new Size(FootRadius, FootRadius);
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(new Point(Radius, 0), true);
            path.LineTo(new Point(right - Radius, 0));
            path.ArcTo(new Point(right, Radius), corner, 0, false, SweepDirection.Clockwise);
            path.LineTo(new Point(right, bottom - FootRadius));
            path.ArcTo(new Point(right + FootRadius, bottom), foot, 0, false, SweepDirection.CounterClockwise);
            path.LineTo(new Point(-FootRadius, bottom));
            path.ArcTo(new Point(0, bottom - FootRadius), foot, 0, false, SweepDirection.CounterClockwise);
            path.LineTo(new Point(0, Radius));
            path.ArcTo(new Point(Radius, 0), corner, 0, false, SweepDirection.Clockwise);
            path.EndFigure(true);
        }

        return geometry;
    }

    /// <summary>
    /// The frame: the silhouette traversed one way and, back along the bottom, the same outline shrunk by the frame
    /// thickness, so the filled region between them is the frame. The foot's inner edge is concentric with its outer
    /// edge — the flare is convex, so stepping inward off a radius-R arc means the same circle at R+1 — which keeps the
    /// ring a true 1 px through the whole curve. The inner circle crosses the row one frame thickness above the bottom
    /// edge at x = r + R − 2·√(R·T). At each crossing, a short cubic blends the divider-row run into the inner arc with
    /// matching endpoint tangents. The transition and the remaining straight run stay outside the tab's bounds, so the
    /// frame joins the exposed divider without a sharp corner or a border tongue inside the tab.
    /// </summary>
    private static StreamGeometry BuildFrame(Size size)
    {
        var right = size.Width;
        var bottom = size.Height;
        var corner = new Size(Radius, Radius);
        var innerCorner = new Size(Radius - FrameThickness, Radius - FrameThickness);
        var foot = new Size(FootRadius, FootRadius);
        var innerFoot = new Size(FootRadius + FrameThickness, FootRadius + FrameThickness);
        // Half-chord of the inner circle's intersection with the row one frame thickness above the bottom edge.
        var crossing = Math.Sqrt(4 * FootRadius * FrameThickness);
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            // Outer edge: left tip, up the left fillet and side, over the top, down the right side and fillet to the tip.
            path.BeginFigure(new Point(-FootRadius, bottom), true);
            path.ArcTo(new Point(0, bottom - FootRadius), foot, 0, false, SweepDirection.CounterClockwise);
            path.LineTo(new Point(0, Radius));
            path.ArcTo(new Point(Radius, 0), corner, 0, false, SweepDirection.Clockwise);
            path.LineTo(new Point(right - Radius, 0));
            path.ArcTo(new Point(right, Radius), corner, 0, false, SweepDirection.Clockwise);
            path.LineTo(new Point(right, bottom - FootRadius));
            path.ArcTo(new Point(right + FootRadius, bottom), foot, 0, false, SweepDirection.CounterClockwise);
            // Inner, right foot: keep only a short straight run on the divider row, then blend into the concentric inner
            // arc. The cubic's endpoint tangents match the horizontal divider and the arc, so the frame has no sharp join.
            var rightCrossing = right + FootRadius - crossing;
            var rightTransitionStart = rightCrossing + FootBandTransition;
            var transitionHandle = FootBandTransition / 3;
            var innerRadius = FootRadius + FrameThickness;
            var arcTangentX = (FootRadius - FrameThickness) / innerRadius;
            var arcTangentY = crossing / innerRadius;
            path.LineTo(new Point(rightTransitionStart, bottom));
            path.CubicBezierTo(
                new Point(rightTransitionStart - transitionHandle, bottom),
                new Point(rightCrossing + (transitionHandle * arcTangentX), bottom - FrameThickness + (transitionHandle * arcTangentY)),
                new Point(rightCrossing, bottom - FrameThickness));
            path.ArcTo(new Point(right - FrameThickness, bottom - FootRadius), innerFoot, 0, false, SweepDirection.Clockwise);
            path.LineTo(new Point(right - FrameThickness, Radius));
            path.ArcTo(new Point(right - Radius, FrameThickness), innerCorner, 0, false, SweepDirection.CounterClockwise);
            path.LineTo(new Point(Radius, FrameThickness));
            path.ArcTo(new Point(FrameThickness, Radius), innerCorner, 0, false, SweepDirection.CounterClockwise);
            path.LineTo(new Point(FrameThickness, bottom - FootRadius));
            // Inner, left foot: mirrored tangent-matched transition; EndFigure closes the short divider run to the outer tip.
            var leftCrossing = -FootRadius + crossing;
            var leftTransitionEnd = leftCrossing - FootBandTransition;
            path.ArcTo(new Point(leftCrossing, bottom - FrameThickness), innerFoot, 0, false, SweepDirection.Clockwise);
            path.CubicBezierTo(
                new Point(leftCrossing - (transitionHandle * arcTangentX), bottom - FrameThickness + (transitionHandle * arcTangentY)),
                new Point(leftTransitionEnd + transitionHandle, bottom),
                new Point(leftTransitionEnd, bottom));
            path.EndFigure(true);
        }

        return geometry;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is not (Key.Enter or Key.Space) || Model is not { } tab)
        {
            return;
        }

        Strip?.Activate(tab);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Model is not { } tab || Strip is not { } strip)
        {
            return;
        }

        // The second click of a double click on the label is the tab's rename gesture, when it has one. The first click
        // already activated the tab, and this press starts no drag, so its release activates nothing a second time.
        if (e.ClickCount == 2 && tab.RenameCommand is { } rename)
        {
            e.Handled = true;
            if (rename.CanExecute(null))
            {
                rename.Execute(null);
            }

            return;
        }

        strip.BeginTabDrag(tab, e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Strip?.CloseTab(Model);

    private void ApplyModel()
    {
        if (Model is not { } tab)
        {
            CloseAutomationId = null;
            WatchContent(null);
            return;
        }

        AutomationProperties.SetAutomationId(this, "tab-" + tab.Id);
        CloseAutomationId = "tab-" + tab.Id + "-close";
        IsVisible = !tab.IsFloating;
        Watch(tab);
        WatchContent(tab.Content);
        Refresh();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Watch(Model);
        WatchContent(Model?.Content);

        // Resource lookups need a host, so a header that was refreshed before it joined the tree resolves its glyph here.
        ApplyIcon();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Watch(null);
        WatchContent(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void Watch(TabModel? tab)
    {
        if (ReferenceEquals(watched, tab))
        {
            return;
        }

        if (watched is not null)
        {
            watched.PropertyChanged -= OnTabChanged;
        }

        watched = tab;
        if (watched is not null)
        {
            watched.PropertyChanged += OnTabChanged;
        }
    }

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TabModel tab)
        {
            return;
        }

        if (e.PropertyName == nameof(TabModel.IsFloating))
        {
            IsVisible = !tab.IsFloating;
            return;
        }

        Refresh();
    }

    /// <summary>
    /// Watches the view model the tab shows: a running turn and a read-only history are states of the content, not of the
    /// tab model, so the header follows the content's own notifications. Called wherever the tab model is watched, so the
    /// two subscriptions live and die together.
    /// </summary>
    private void WatchContent(object? content)
    {
        if (ReferenceEquals(watchedContent, content))
        {
            return;
        }

        if (watchedContent is not null)
        {
            watchedContent.PropertyChanged -= OnContentChanged;
        }

        watchedContent = content as INotifyPropertyChanged;
        if (watchedContent is not null)
        {
            watchedContent.PropertyChanged += OnContentChanged;
        }
    }

    private void OnContentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SessionWorkspaceViewModel.Title))
        {
            // An agent session's label is only the child's name, so a renamed root leaves every tab title alone while the
            // tip has to follow it.
            Refresh();
            return;
        }

        if (e.PropertyName is nameof(SessionWorkspaceViewModel.IsRunning) or nameof(SubAgentViewModel.Status)
            or nameof(SubAgentViewModel.IsReadOnly))
        {
            ApplyIconTone();
            // The run ending is also the close box coming back: the closable the user sees is a state of the content.
            ApplyClosable();
        }
    }

    /// <summary>The close box's offer for the watched tab; see <see cref="IsClosable"/>.</summary>
    private void ApplyClosable() => IsClosable = Model is { } tab && tab.IsClosable && !TabModel.BlocksUserClose(tab);
}
