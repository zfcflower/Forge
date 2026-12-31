using System.Runtime.InteropServices;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using Forge.App.UI.Theme;
using Forge.Logging;

namespace Forge.App.UI.Controls;

/// <summary>
/// Zero-allocation <c>using</c> scope helpers for unified Forge window title bars (<c>WindowFrame.Custom</c>)
/// and panel chrome headers/bodies. Uses CushtyUI's native <see cref="Container{TMsg}"/> scopes instead of
/// <see cref="Action"/> delegates so <c>Render()</c> allocates zero closures per frame.
/// </summary>
public static class ForgeWindowShell
{
    private const int GwlExStyle = -20;
    private const long WsExAppWindow = 0x00040000L;
    private const long WsExToolWindow = 0x00000080L;
    private const uint DwmwaUseImmersiveDarkMode = 20u;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", ExactSpelling = true)]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", ExactSpelling = true, SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hWnd, uint attribute, ref int value, uint size);

    /// <summary>
    /// Keeps the native window frame and its first unpainted surface on the same light/dark side as the app theme,
    /// instead of the OS theme CushtyUI initializes it with. Without this a dark window on a light desktop flashes
    /// white before its first frame is presented.
    /// </summary>
    public static void ApplyWindowTheme(AppWindow window, bool isDark)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var surface = window.Native;
        if (surface.Kind != NativeSurfaceKind.Win32 || surface.Window == 0)
        {
            return;
        }

        var value = isDark ? 1 : 0;
        var hr = DwmSetWindowAttribute(surface.Window, DwmwaUseImmersiveDarkMode, ref value, sizeof(int));
        if (hr != 0)
        {
            ForgeLog.Debug("window", "could not sync the native window dark mode: HRESULT 0x" + hr.ToString("X8"));
        }
    }

    /// <summary>
    /// Keeps an owned child window off the taskbar: CushtyUI creates every top-level window with WS_EX_APPWINDOW,
    /// which forces a taskbar button even when the window has an owner. Clearing it and marking the window as a
    /// tool window leaves the app with a single taskbar button on its main window.
    /// </summary>
    public static void SuppressTaskbarButtonForOwnedWindow(AppWindow window)
    {
        if (!OperatingSystem.IsWindows() || window.Parent is null)
        {
            return;
        }

        var surface = window.Native;
        if (surface.Kind != NativeSurfaceKind.Win32 || surface.Window == 0)
        {
            return;
        }

        var style = GetWindowLongPtrW(surface.Window, GwlExStyle).ToInt64();
        var updated = (style & ~WsExAppWindow) | WsExToolWindow;
        if (updated == style)
        {
            return;
        }

        if (SetWindowLongPtrW(surface.Window, GwlExStyle, new nint(updated)) == 0 && Marshal.GetLastPInvokeError() != 0)
        {
            ForgeLog.Warn("window", "could not hide the taskbar button for an owned window: Win32 error " + Marshal.GetLastPInvokeError());
        }
    }
    public readonly ref struct TitleBarScope<TMessage> where TMessage : struct
    {
        private readonly Ui<TMessage> _ui;
        private readonly Container<TMessage> _outer;
        private readonly Container<TMessage> _inner;

        internal TitleBarScope(Ui<TMessage> ui, Container<TMessage> outer, Container<TMessage> inner)
        {
            _ui = ui;
            _outer = outer;
            _inner = inner;
        }

        public void Dispose()
        {
            _inner.Dispose();
            _ui.WindowButtons(TitleBarSide.End);
            _outer.Dispose();
        }
    }

    public static TitleBarScope<TMessage> BeginForgeTitleBar<TMessage>(this Ui<TMessage> ui)
        where TMessage : struct
    {
        var p = ui.Palette();
        // Match the workbench 40px title bar height (never shorter than the platform caption height).
        var barHeight = MathF.Max(ForgeMetrics.TitleBarHeight, ui.TitleBarHeight);
        var outer = ui.Open(ui.TitleBar()
            .Height(barHeight)
            .Fill(p.PanelTitleBar)
            .BorderBottom(1f, p.Border)
            .ItemsCenter());
        ui.WindowButtons(TitleBarSide.Start);
        var inner = ui.Open(ui.Row().Grow().FillHeight().PadX(14f).Gap(6f).ItemsCenter());
        return new TitleBarScope<TMessage>(ui, outer, inner);
    }

    public static Container<TMessage> BeginForgePanelHeader<TMessage>(
        this Ui<TMessage> ui,
        string title,
        int? countBadge = null,
        VectorPath? leadingIcon = null,
        long? dragRegionKey = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var row = ui.Row()
            .MinHeight(ForgeMetrics.PanelHeaderHeight)
            .Fill(p.PanelTitleBar)
            .Pad(new Edges(8f, 0f, 4f, 0f))
            .Gap(2f)
            .ItemsCenter();

        if (dragRegionKey.HasValue)
        {
            row.Draggable(dragRegionKey.Value).Cursor(PointerCursor.Grab);
        }

        var header = ui.Open(row);

        if (leadingIcon is not null)
        {
            ui.Icon(leadingIcon).Size(ForgeMetrics.IconGlyphSize).TextColor(p.TextSecondary).Decorative();
        }

        ui.Text(title).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextSecondary);

        if (countBadge.HasValue)
        {
            ui.ForgeCountBadge(countBadge.Value);
        }

        ui.Spacer();
        return header;
    }

    public static Container<TMessage> BeginForgePanelBody<TMessage>(
        this Ui<TMessage> ui,
        bool fillCardBody = true,
        bool grow = true)
        where TMessage : struct
    {
        var p = ui.Palette();
        ui.Box().FillWidth().Height(1f).Fill(p.Border);
        var body = ui.Column()
            .MinWidth(0f)
            .MinHeight(0f)
            .Fill(fillCardBody ? p.CardBg : p.SidebarBg);
        if (grow)
        {
            body.Grow();
        }

        return ui.Open(body);
    }
}
