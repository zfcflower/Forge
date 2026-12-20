using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Forge.App.Localization;

namespace Forge.App.Workbench.Controls;

/// <summary>Which frame a <see cref="WindowShell"/> wears.</summary>
internal enum WindowFrame
{
    /// <summary>A top-level window: the OS rounds it, draws its shadow and keeps the resize border.</summary>
    Window,

    /// <summary>A card drawn inside a window: one radius, one shadow, and the click outside it is the host's.</summary>
    Overlay,
}

/// <summary>
/// The frame every independent window wears: a 40 px
/// header (title, optional subtitle and tool cluster, the caption buttons), an optional sidebar, a card-coloured body, and
/// an optional footer band. The shell owns the chrome — the colours, the paddings, the scroll gutter, the drag rule and the
/// window buttons — so a window's XAML only fills slots and a new window cannot pick its own numbers.
/// <para>The measurements themselves live in <c>Resources/WindowStyles.axaml</c>, the one place the header height, the body
/// padding, the scroll gutter and the footer band are written; a window that needs a different value is a SPEC change, not a
/// property of its own. Only the numbers this type has to compute with are constants here.</para>
/// </summary>
internal sealed partial class WindowShell : TemplatedControl
{
    /// <summary>Height of the header row, caption buttons included.</summary>
    public const double HeaderHeight = 40;

    /// <summary>Height of the compact header a popover wears (a queue, a check strip, a comment card).</summary>
    public const double CompactHeaderHeight = 32;

    /// <summary>Cap of a content-sized dialog; past it the body scrolls instead of the window growing.</summary>
    public const double DialogMaxHeight = 720;

    private Button? minimize;
    private Button? maximize;
    private Button? close;
    private Control? maxIcon;
    private Control? restoreIcon;
    private ContentPresenter? bodyPlain;
    private ContentPresenter? bodyScroll;
    private ScrollViewer? scroll;
    private Window? window;
    private int uiThread;
    private Point? cardDragOrigin;
    private Vector cardOffset;

    static WindowShell()
    {
        HeaderLeadingProperty.Changed.AddClassHandler<WindowShell>((shell, e) =>
            shell.PseudoClasses.Set(":leading", e.NewValue is not null));
        HeaderSubtitleProperty.Changed.AddClassHandler<WindowShell>((shell, e) =>
            shell.PseudoClasses.Set(":subtitle", e.NewValue is not null));
        HeaderActionsProperty.Changed.AddClassHandler<WindowShell>((shell, e) =>
            shell.PseudoClasses.Set(":actions", e.NewValue is not null));
        SidebarProperty.Changed.AddClassHandler<WindowShell>((shell, e) =>
            shell.PseudoClasses.Set(":sidebar", e.NewValue is not null));
        FooterProperty.Changed.AddClassHandler<WindowShell>((shell, e) =>
            shell.PseudoClasses.Set(":footer", e.NewValue is not null));
        BodyScrollsProperty.Changed.AddClassHandler<WindowShell>((shell, e) =>
        {
            shell.PseudoClasses.Set(":scrolling", e.NewValue is true);
            shell.ApplyBody();
        });
        BodyProperty.Changed.AddClassHandler<WindowShell>((shell, _) => shell.ApplyBody());
        FrameProperty.Changed.AddClassHandler<WindowShell>((shell, e) =>
            shell.PseudoClasses.Set(":overlay", e.NewValue is WindowFrame.Overlay));
        SidebarOnRightProperty.Changed.AddClassHandler<WindowShell>((shell, e) =>
            shell.PseudoClasses.Set(":rail-right", e.NewValue is true));
        CompactHeaderProperty.Changed.AddClassHandler<WindowShell>((shell, e) =>
            shell.PseudoClasses.Set(":compact", e.NewValue is true));
        HideBodyProperty.Changed.AddClassHandler<WindowShell>((shell, e) =>
            shell.PseudoClasses.Set(":body-hidden", e.NewValue is true));
        BodyBleedProperty.Changed.AddClassHandler<WindowShell>((shell, e) =>
            shell.PseudoClasses.Set(":bleed", e.NewValue is true));
    }

    /// <summary>The header's leading lockup (a product mark, a wordmark), left of the title; the main window's brand sits here.</summary>
    [GeneratedStyledProperty]
    public partial object? HeaderLeading { get; set; }

    /// <summary>The header's title. A window binds it to its own <see cref="Window.Title"/> so the taskbar and the header agree.</summary>
    [GeneratedStyledProperty]
    public partial string? HeaderTitle { get; set; }

    /// <summary>What the window reads, shown beside the title in the muted tier; hidden while empty.</summary>
    [GeneratedStyledProperty]
    public partial string? HeaderSubtitle { get; set; }

    /// <summary>The tooltip of <see cref="HeaderSubtitle"/> when the stored text is longer than the shortened subtitle.</summary>
    [GeneratedStyledProperty]
    public partial string? HeaderSubtitleTip { get; set; }

    /// <summary>The window's own tools, right of the title and left of the caption buttons; the caller supplies the cluster.</summary>
    [GeneratedStyledProperty]
    public partial object? HeaderActions { get; set; }

    /// <summary>The left column: navigation or a rail. The shell gives it the surface, the rule, the padding and the scroll.</summary>
    [GeneratedStyledProperty]
    public partial object? Sidebar { get; set; }

    /// <summary>Width of the sidebar column; the theme sets 280, and a window only overrides it when its column is wider.</summary>
    [GeneratedStyledProperty]
    public partial double SidebarWidth { get; set; }

    /// <summary>Draws the sidebar right of the body instead of left; the rule and the surface follow it.</summary>
    [GeneratedStyledProperty]
    public partial bool SidebarOnRight { get; set; }

    /// <summary>Which frame to wear; <see cref="WindowFrame.Window"/> unless this is a card drawn inside a window.</summary>
    [GeneratedStyledProperty]
    public partial WindowFrame Frame { get; set; }

    /// <summary>A popover's 32 px header instead of the 40 px one; the action boxes and the title step down with it.</summary>
    [GeneratedStyledProperty]
    public partial bool CompactHeader { get; set; }

    /// <summary>Drops the body for a card that folds down to its header (the approval queue).</summary>
    [GeneratedStyledProperty]
    public partial bool HideBody { get; set; }

    /// <summary>Lets the body run to the frame (a workbench canvas) instead of the 16 px sheet inset.</summary>
    [GeneratedStyledProperty]
    public partial bool BodyBleed { get; set; }

    /// <summary>Draws the close button.</summary>
    [GeneratedStyledProperty]
    public partial bool CanClose { get; set; }

    /// <summary>What the close button runs; without one, a window frame closes its window and a card does nothing.</summary>
    [GeneratedStyledProperty]
    public partial ICommand? CloseCommand { get; set; }

    /// <summary>The window's content, inside the body's padding and scroll region.</summary>
    [GeneratedStyledProperty]
    public partial object? Body { get; set; }

    /// <summary>The footer band: a row of actions, or a note with the actions beside it.</summary>
    [GeneratedStyledProperty]
    public partial object? Footer { get; set; }

    /// <summary>True when the body scrolls: it then gets the scroll region with the 4 + 12 gutter instead of a plain presenter.</summary>
    [GeneratedStyledProperty]
    public partial bool BodyScrolls { get; set; }

    /// <summary>Draws the minimize button. Off for a dialog, which has nowhere to go.</summary>
    [GeneratedStyledProperty]
    public partial bool CanMinimize { get; set; }

    /// <summary>Draws the maximize button and lets a double press on the header toggle it.</summary>
    [GeneratedStyledProperty]
    public partial bool CanMaximize { get; set; }

    /// <summary>What the maximize button says it will do: "maximize" while normal, "restore" while maximized.</summary>
    [GeneratedStyledProperty]
    public partial string? MaximizeLabel { get; set; }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        Unhook();

        minimize = e.NameScope.Find<Button>("PART_Minimize");
        maximize = e.NameScope.Find<Button>("PART_Maximize");
        close = e.NameScope.Find<Button>("PART_Close");
        maxIcon = e.NameScope.Find<Control>("PART_MaxIcon");
        restoreIcon = e.NameScope.Find<Control>("PART_RestoreIcon");
        bodyPlain = e.NameScope.Find<ContentPresenter>("PART_BodyPlain");
        bodyScroll = e.NameScope.Find<ContentPresenter>("PART_BodyScroll");
        scroll = e.NameScope.Find<ScrollViewer>("PART_Scroll");
        ApplyBody();

        if (minimize is not null)
        {
            minimize.Click += OnMinimize;
        }

        if (maximize is not null)
        {
            maximize.Click += OnMaximize;
        }

        if (close is not null)
        {
            close.Click += OnClose;
        }

        UpdateMaximizeIcon();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        window = TopLevel.GetTopLevel(this) as Window;
        if (window is not null)
        {
            window.PropertyChanged += OnWindowPropertyChanged;
        }

        uiThread = Environment.CurrentManagedThreadId;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        UpdateMaximizeIcon();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (window is not null)
        {
            window.PropertyChanged -= OnWindowPropertyChanged;
            window = null;
        }

        Loc.Instance.LanguageChanged -= OnLanguageChanged;

        Unhook();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// The header is the window's drag handle: the system title bar is gone, so a press above the body moves the window and
    /// a double press maximizes it — the one rule <see cref="WindowCaption"/> states for every self-drawn window.
    /// </summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var headerHeight = CompactHeader ? CompactHeaderHeight : HeaderHeight;
        if (e.GetPosition(this).Y > headerHeight + 1)
        {
            return;
        }

        if (Frame is WindowFrame.Overlay)
        {
            BeginCardDrag(e);
            return;
        }

        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            WindowCaption.Handle(owner, e, CanMaximize);
        }
    }

    /// <summary>
    /// A card's header drags the card itself: an overlay lives inside its host window, so the drag moves it there instead
    /// of moving a window. The offset is clamped to the host, so a card can never be dragged out of reach.
    /// </summary>
    private void BeginCardDrag(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is Control source && IsOwned(source))
        {
            return;
        }

        if (Parent is not Visual parent)
        {
            return;
        }

        cardDragOrigin = e.GetPosition(parent);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    /// <summary>A button or a text box keeps its own press; the rest of the header is the card's handle.</summary>
    private static bool IsOwned(Control source) =>
        source is Button or TextBox || source.FindAncestorOfType<Button>() is not null;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (cardDragOrigin is not { } origin || Parent is not Visual parent)
        {
            return;
        }

        var position = e.GetPosition(parent);
        var delta = position - origin;
        cardDragOrigin = position;

        var bounds = Bounds;
        var minX = -bounds.X;
        var minY = -bounds.Y;
        var maxX = parent.Bounds.Width - bounds.X - bounds.Width;
        var maxY = parent.Bounds.Height - bounds.Y - bounds.Height;
        cardOffset = new Vector(
            Math.Clamp(cardOffset.X + delta.X, Math.Min(minX, maxX), Math.Max(minX, maxX)),
            Math.Clamp(cardOffset.Y + delta.Y, Math.Min(minY, maxY), Math.Max(minY, maxY)));
        RenderTransform = new TranslateTransform(cardOffset.X, cardOffset.Y);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (cardDragOrigin is null)
        {
            return;
        }

        cardDragOrigin = null;
        e.Pointer.Capture(null);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty)
        {
            UpdateMaximizeIcon();
        }
    }

    private void OnMinimize(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            owner.WindowState = WindowState.Minimized;
        }
    }

    private void OnMaximize(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            WindowCaption.ToggleMaximize(owner);
            UpdateMaximizeIcon();
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e)
    {
        if (CloseCommand is { } command && command.CanExecute(null))
        {
            command.Execute(null);
            return;
        }

        if (Frame is WindowFrame.Window)
        {
            (TopLevel.GetTopLevel(this) as Window)?.Close();
        }
    }

    /// <summary>The maximize button shows the direction it goes: maximize while normal, restore while maximized.</summary>
    private void UpdateMaximizeIcon()
    {
        var maximized = (TopLevel.GetTopLevel(this) as Window)?.WindowState == WindowState.Maximized;
        if (maxIcon is not null)
        {
            maxIcon.IsVisible = !maximized;
        }

        if (restoreIcon is not null)
        {
            restoreIcon.IsVisible = maximized;
        }

        MaximizeLabel = Loc.Instance[maximized ? "window.restore" : "window.maximize"];
    }

    /// <summary>The button's word is translated, so a language switch re-reads it; a foreign thread owns another window.</summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (Environment.CurrentManagedThreadId == uiThread)
        {
            UpdateMaximizeIcon();
        }
    }

    /// <summary>
    /// Hands the body to one of the two presenters. A body that does not scroll is placed in a plain presenter: wrapping it in
    /// a disabled <see cref="ScrollViewer"/> would add a layout pass of its own, and a table that scrolls itself reads that
    /// pass as a scroll of its own (it closed the open cell editor).
    /// </summary>
    private void ApplyBody()
    {
        var scrolls = BodyScrolls;

        // Detach before attaching: a control still parented by the other presenter cannot be adopted by this one.
        if (scrolls)
        {
            if (bodyPlain is not null)
            {
                bodyPlain.Content = null;
            }

            if (bodyScroll is not null)
            {
                bodyScroll.Content = Body;
            }
        }
        else
        {
            if (bodyScroll is not null)
            {
                bodyScroll.Content = null;
            }

            if (bodyPlain is not null)
            {
                bodyPlain.Content = Body;
            }
        }

        if (scroll is not null)
        {
            scroll.IsVisible = scrolls;
        }
    }

    private void Unhook()
    {
        if (minimize is not null)
        {
            minimize.Click -= OnMinimize;
            minimize = null;
        }

        if (maximize is not null)
        {
            maximize.Click -= OnMaximize;
            maximize = null;
        }

        if (close is not null)
        {
            close.Click -= OnClose;
            close = null;
        }

        maxIcon = null;
        restoreIcon = null;
        bodyPlain = null;
        bodyScroll = null;
        scroll = null;
    }
}
