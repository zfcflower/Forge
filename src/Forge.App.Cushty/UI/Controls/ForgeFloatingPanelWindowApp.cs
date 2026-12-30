using CushtyUI;
using CushtyUI.Platform;
using Forge.App.Cushty.Backend;
using Forge.App.Cushty.Models;

using Forge.App.Localization;

namespace Forge.UI.Cushty;

public enum ForgeDockPanelKind
{
    LeftSidebar = 0,
    RightTop = 1,
    RightBottom = 2,
    BottomDock = 3,
}

/// <summary>What one floating panel window holds: a whole left sidebar, one inspector page, or one preview tab.</summary>
public enum ForgeFloatingItemKind
{
    RightTopPage = 1,
    RightBottomPage = 2,
    PreviewTab = 3,
    MainTab = 4,
}

/// <summary>Identity of one floating panel window (1:1 <c>Forge.App/FloatingItem</c>).</summary>
public readonly record struct ForgeFloatingItem(
    ForgeFloatingItemKind Kind,
    int Index = -1,
    string TabId = "",
    bool RidesPreview = false);

/// <summary>Layout reads from the floating window a panel is rendered into (its own last presented frame).</summary>
public interface IForgeFloatingWindowMetrics
{
    RectF BoundsOf(ElementId id);
    System.Numerics.Vector2 ScrollOffsetOf(ElementId id);
}

/// <summary>
/// Callback bridge for floating native OS panel windows (<see cref="ForgeFloatingPanelWindowApp"/>):
/// the floating window renders the same live content as the docked workbench and docks back on close.
/// </summary>
public interface IForgeFloatingPanelHost
{
    bool IsDarkTheme { get; }
    string GetFloatingItemTitle(ForgeFloatingItem item);
    void RenderFloatingItemContent(Ui<Command> ui, ForgePalette p, ForgeFloatingItem item, float width, float height, IForgeFloatingWindowMetrics metrics);
    void RenderFloatingItemHeaderTools(Ui<Command> ui, ForgePalette p, ForgeFloatingItem item);
    void OnFloatingItemClosed(ForgeFloatingItem item);
    void OnFloatingItemActivated(ForgeFloatingItem item, bool active);
}

/// <summary>
/// Independent native OS window host for a floated workbench item (1:1 old <c>FloatingPanelWindow</c>):
/// a 40 px WindowShell header with title, group header tools, maximize/close caption buttons,
/// and the live shared panel content.
/// </summary>
public sealed partial class ForgeFloatingPanelWindowApp : CushtyUI.App, IForgeFloatingWindowMetrics, IDisposable
{
    private readonly IForgeFloatingPanelHost _host;
    private readonly ForgeFloatingItem _item;
    private readonly ForgeNotificationCenter _notificationCenter = ForgeNotificationCenter.Current;
    private readonly ForgeNotificationView[] _notificationViewBuffer = new ForgeNotificationView[ForgeNotificationCenter.MaxItems];
    private Func<string, Command>? _dismissNotificationCommandFactory;
    private Func<string, Command>? _invokeNotificationActionCommandFactory;
    private bool _windowTracked;
    private AppWindow? _trackedWindow;
    private bool _closedNotified;

    public ForgeFloatingPanelWindowApp(IForgeFloatingPanelHost host, ForgeFloatingItem item)
    {
        _host = host;
        _item = item;
        Theme = host.IsDarkTheme ? ForgeTheme.Dark : ForgeTheme.Light;
    }

    RectF IForgeFloatingWindowMetrics.BoundsOf(ElementId id) => BoundsOf(id);

    System.Numerics.Vector2 IForgeFloatingWindowMetrics.ScrollOffsetOf(ElementId id) => ScrollOffsetOf(id);

    public void SyncTheme(bool isDark)
    {
        var theme = isDark ? ForgeTheme.Dark : ForgeTheme.Light;
        if (Theme != theme)
        {
            Theme = theme;
            Invalidate();
        }
    }

    internal void SyncLanguage(string tag)
    {
        Language = tag;
    }

    public void ScrollElementIntoView(ElementId id) => ScrollIntoView(id);

    protected override void Started(UiContext ui)
    {
        base.Started(ui);
        ForgeWindowShell.SuppressTaskbarButtonForOwnedWindow(Window);
        ForgeFonts.RegisterWindow(this);
        _trackedWindow = Window;
        ForgeNotificationWindowTracker.Track(Window, rendersNotifications: true);
        _windowTracked = true;
        _notificationCenter.AttachUi(this, Invalidate);
    }

    public void Dispose()
    {
        _notificationCenter.DetachUi(this);
        if (_windowTracked && _trackedWindow is { } window)
        {
            _windowTracked = false;
            _trackedWindow = null;
            ForgeNotificationWindowTracker.Untrack(window);
        }

        ForgeFonts.UnregisterWindow(this);
        NotifyClosed();
    }

    public override void OnWindowChanged(UiContext ui, WindowChanges changes)
    {
        base.OnWindowChanged(ui, changes);
        Forge.App.Cushty.Backend.ForgeNotificationWindowTracker.Update(Window);
        if ((changes & WindowChanges.Active) != 0)
        {
            _host.OnFloatingItemActivated(_item, Window.IsActive);
        }

        if ((changes & (WindowChanges.Size | WindowChanges.Scale)) != 0)
        {
            Invalidate();
        }
    }

    public override void OnClosed(UiContext ui)
    {
        _notificationCenter.DetachUi(this);
        if (_windowTracked && _trackedWindow is { } window)
        {
            _windowTracked = false;
            _trackedWindow = null;
            ForgeNotificationWindowTracker.Untrack(window);
        }

        ForgeFonts.UnregisterWindow(this);
        NotifyClosed();
        base.OnClosed(ui);
    }

    private void NotifyClosed()
    {
        if (_closedNotified)
        {
            return;
        }

        _closedNotified = true;
        _host.OnFloatingItemClosed(_item);
    }

    [Command]
    private void FloatingToggleMaximize() => Window.ToggleMaximize();

    [Command]
    private void FloatingCloseWindow() => Window.Close();

    [Command]
    private void DismissNotification(string key) => _notificationCenter.Dismiss(key);

    [Command]
    private void InvokeNotificationAction(string key) => _notificationCenter.InvokeAction(key);

    private Func<string, Command> DismissNotificationCommandFactory =>
        _dismissNotificationCommandFactory ??= DismissNotificationCommand;

    private Func<string, Command> InvokeNotificationActionCommandFactory =>
        _invokeNotificationActionCommandFactory ??= InvokeNotificationActionCommand;

    protected override void Render()
    {
        var ui = CurrentUi;
        var p = ui.Palette();
        var title = _host.GetFloatingItemTitle(_item);
        var bounds = Window.Bounds;
        var width = bounds.Width > 0 ? bounds.Width : 380f;
        var height = bounds.Height > 0 ? bounds.Height : 620f;

        Root.Font(ForgeFonts.UiRegular);
        using (Content(title).Fill(p.WindowBg))
        {
            RenderHeader(ui, p, title);
            using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
            {
                _host.RenderFloatingItemContent(ui, p, _item, width, height, this);
            }

            ForgeNotificationOverlay.Render(
                ui,
                p,
                _notificationCenter,
                _notificationViewBuffer,
                DismissNotificationCommandFactory,
                InvokeNotificationActionCommandFactory);
        }
    }

    private void RenderHeader(Ui<Command> ui, ForgePalette p, string windowTitle)
    {
        var barHeight = MathF.Max(ForgeMetrics.TitleBarHeight, ui.TitleBarHeight);
        var maximized = Window.State == WindowState.Maximized;
        using (var outer = ui.Open(ui.TitleBar()
            .Height(barHeight)
            .Fill(p.PanelTitleBar)
            .BorderBottom(1f, p.Border)
            .ItemsCenter()))
        {
            using (ui.Row().Grow().FillHeight().PadX(14f).ItemsCenter())
            {
                ui.Icon(PanelIcon(_item.Kind)).Size(15f).TextColor(p.BrandAction).Decorative();
                ui.Text(windowTitle)
                    .FontSize(ForgeMetrics.FontSizeMd)
                    .UiBold()
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);
                _host.RenderFloatingItemHeaderTools(ui, p, _item);
                using (ui.Row().Pad(new Edges(8f, 0f, 0f, 0f)).Gap(2f).ItemsCenter())
                {
                    TitleBoxButton(
                        ui,
                        p,
                        maximized ? ForgeIcons.Restore : ForgeIcons.Maximize,
                        maximized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["window.maximize"],
                        maximized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["window.maximize"],
                        13f,
                        id: "floating-panel-maximize",
                        onClick: FloatingToggleMaximizeCommand,
                        caption: WindowPart.Maximize);
                    TitleBoxButton(
                        ui,
                        p,
                        ForgeIcons.Close,
                        Loc.Instance["window.closeWindow"],
                        Loc.Instance["providers.acp.close"],
                        12f,
                        id: "floating-panel-close",
                        onClick: FloatingCloseWindowCommand,
                        caption: WindowPart.Close);
                }
            }
        }
    }

    private static VectorPath PanelIcon(ForgeFloatingItemKind kind) => kind switch
    {
        ForgeFloatingItemKind.RightTopPage => ForgeIcons.Folder,
        ForgeFloatingItemKind.RightBottomPage => ForgeIcons.TaskList,
        ForgeFloatingItemKind.MainTab => ForgeIcons.Chat,
        _ => ForgeIcons.Code,
    };

    private static void TitleBoxButton(
        Ui<Command> ui,
        ForgePalette p,
        VectorPath icon,
        string label,
        string tooltip,
        float iconSize,
        ElementId? id = null,
        Command? onClick = null,
        WindowPart? caption = null)
    {
        using (var button = ui.Row(id: id, role: Role.Button, label: label)
            .Width(30f)
            .Height(26f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(ColorF.Transparent)
            .HoverFill(p.IconButtonHover)
            .PressedFill(p.IconButtonPressed)
            .TextColor(p.TextPrimary)
            .HoverTextColor(p.TextPrimary)
            .ItemsCenter()
            .JustifyCenter()
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .Tooltip(tooltip))
        {
            if (caption.HasValue)
            {
                button.WindowCaption(caption.Value);
            }

            if (onClick.HasValue)
            {
                button.OnClick(onClick.Value);
            }

            ui.Icon(icon).Size(iconSize).TextColor(p.TextPrimary).Decorative();
        }
    }
}
