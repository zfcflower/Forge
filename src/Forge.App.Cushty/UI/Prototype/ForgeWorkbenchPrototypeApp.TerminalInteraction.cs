using System.Numerics;
using System.Text;
using CushtyUI;
using CushtyUI.Platform;
using Forge.App.Cushty.Models;
using Forge.UI.Cushty;
using Forge.App.Terminal;
using Forge.App.Terminal.Vt;
using TerminalColor = Forge.App.Terminal.Vt.TerminalColor;

namespace Forge.App.Cushty.UI.Prototype;

internal enum TerminalKeyAction : byte
{
    PassThrough = 0,
    Send = 1,
    OpenSearch = 2,
    CloseSearch = 3,
    CopySelection = 4,
    Paste = 5,
    DeferAmbiguous = 6,
}

internal sealed class TerminalWheelState : WheelState
{
    public bool Accept { get; set; }

    protected override bool OnWheel() => Accept;
}

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const float TerminalWheelNotchPixels = 48f;
    private const int TerminalWheelScrollLines = 3;

    private readonly KeyState _terminalKeyState = new();
    private readonly PointerDrag _terminalPointerDrag = new();
    private readonly PointerState _terminalPointerState = new();
    private readonly TerminalWheelState _terminalWheelState = new();
    private TerminalTabState? _pendingAmbiguousTerminalState;

    [Command]
    private void TerminalKeyEvent()
    {
        if (GetActiveTerminalTabState() is not { } state)
        {
            return;
        }

        FlushPendingTerminalAmbiguousKey();
        var action = EncodeTerminalKeyAction(state, _terminalKeyState, out var data);
        switch (action)
        {
            case TerminalKeyAction.PassThrough:
                _terminalKeyState.Handled = false;
                break;
            case TerminalKeyAction.Send:
                SendTerminalInput(state, data!);
                break;
            case TerminalKeyAction.DeferAmbiguous:
                state.PendingAmbiguousFallback = data;
                _pendingAmbiguousTerminalState = state;
                Post(TerminalFlushAmbiguousKeyCommand);
                break;
            case TerminalKeyAction.OpenSearch:
                OpenActiveTerminalSearch();
                break;
            case TerminalKeyAction.CloseSearch:
                CloseTerminalSearchState(state);
                break;
            case TerminalKeyAction.CopySelection:
                CopyTerminalSelection(state);
                break;
            case TerminalKeyAction.Paste:
                SendTerminalInput(state, WrapTerminalPaste(state, NormalizeTerminalPaste(ClipboardText())));
                break;
        }
    }

    [Command]
    private void TerminalPointerDragEvent()
    {
        if (GetActiveTerminalTabState() is not { } state)
        {
            return;
        }

        var scrollY = ScrollOffsetOf(state.SurfaceId).Y;
        var sequence = ProcessTerminalPointerDrag(state, _terminalPointerDrag, scrollY, out var openUri);
        if (openUri is not null)
        {
            OpenTerminalHyperlink(openUri);
        }
        else if (sequence is not null)
        {
            SendTerminalInputBytes(state, sequence);
        }
    }

    [Command]
    private void TerminalPointerMoveEvent()
    {
        if (GetActiveTerminalTabState() is not { } state)
        {
            return;
        }

        if (ProcessTerminalPointerMove(state, _terminalPointerState, Modifiers) is { } sequence)
        {
            SendTerminalInputBytes(state, sequence);
        }
    }

    [Command]
    private void TerminalWheelEvent()
    {
        if (GetActiveTerminalTabState() is not { } state || _terminalWheelState.Delta.Y == 0f)
        {
            return;
        }

        var emulator = state.Emulator;
        if (emulator.MouseMode == MouseTracking.None && !emulator.IsAlternateScreen)
        {
            var target = TerminalWheelTargetOffset(
                state,
                _terminalWheelState,
                ScrollOffsetOf(state.SurfaceId).Y);
            ScrollTo(state.SurfaceId, target);
            return;
        }

        if (ProcessTerminalWheel(state, _terminalWheelState) is { } sequence)
        {
            SendTerminalInputBytes(state, sequence);
        }
    }

    internal static float TerminalWheelTargetOffset(
        TerminalTabState state,
        WheelState wheel,
        float offsetY)
    {
        var rowHeight = state.RowHeight;
        var notches = Math.Max(1, (int)MathF.Round(MathF.Abs(wheel.Delta.Y) / TerminalWheelNotchPixels));
        var delta = notches * TerminalWheelScrollLines * rowHeight;
        var max = state.Emulator.ScrollbackCount * rowHeight;
        var target = wheel.Delta.Y > 0f ? offsetY + delta : offsetY - delta;
        return Math.Clamp(target, 0f, max);
    }

    internal void SendTerminalInputBytes(TerminalTabState state, ReadOnlySpan<byte> bytes)
    {
        if (_backend is null ||
            state.Status != TerminalTabStatus.Running ||
            string.IsNullOrEmpty(state.HostTerminalId) ||
            bytes.IsEmpty)
        {
            return;
        }

        _backend.WriteTerminalTabInputBytes(state.HostTerminalId, bytes);
    }

    private void CopyTerminalSelection(TerminalTabState state)
    {
        state.IsContextMenuOpen = false;
        var text = GetTerminalSelectionText(state);
        if (text.Length > 0)
        {
            SetClipboard(text);
        }
    }

    private void OpenTerminalHyperlink(string uri)
    {
        if (NormalizeTerminalHyperlinkUri(uri) is not { } target)
        {
            return;
        }

        if (!OpenUrl(target))
        {
            Forge.Logging.ForgeLog.Warn("terminal", $"the link could not be opened: {target}");
        }
    }

    internal static string? NormalizeTerminalHyperlinkUri(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return uri.AbsoluteUri;
    }

    internal void SendTerminalReplyBytes(TerminalTabState state, ReadOnlySpan<byte> bytes)
    {
        if (_backend is null ||
            string.IsNullOrEmpty(state.HostTerminalId) ||
            bytes.IsEmpty)
        {
            return;
        }

        _backend.WriteTerminalTabInputBytes(state.HostTerminalId, bytes);
    }

    internal void ApplyTerminalTitle(TerminalTabState state, string title)
    {
        var tabTitle = title.Length == 0
            ? "终端 " + state.DisplayIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : title;
        state.Title = tabTitle;
        for (var i = 0; i < _bottomTabs.Count; i++)
        {
            var tab = _bottomTabs[i];
            if (!string.Equals(tab.Id, state.TabId, StringComparison.Ordinal))
            {
                continue;
            }

            _bottomTabs[i] = new WorkbenchTab
            {
                Id = tab.Id,
                Title = tabTitle,
                Kind = tab.Kind,
                Icon = tab.Icon,
                Tone = tab.Tone,
                CanClose = tab.CanClose,
                DragKey = tab.DragKey,
                IsDirty = tab.IsDirty,
                CodePreview = tab.CodePreview,
                CodeState = tab.CodeState,
            };
            break;
        }

        if (_floatingBottomTabApps.TryGetValue(state.TabId, out var floatingApp))
        {
            floatingApp.Invalidate();
        }

        Invalidate();
    }

    internal void SetTerminalClipboard(string text) => SetClipboard(text);

    private static TerminalColor ToForgeTerminalColor(ColorF color) =>
        TerminalColor.Rgb(
            (byte)MathF.Round(color.R * 255f),
            (byte)MathF.Round(color.G * 255f),
            (byte)MathF.Round(color.B * 255f));

    internal TerminalColor TerminalDefaultForegroundColor =>
        ToForgeTerminalColor((_isDark ? ForgePalette.Dark : ForgePalette.Light).TextPrimary);

    internal TerminalColor TerminalDefaultBackgroundColor =>
        ToForgeTerminalColor((_isDark ? ForgePalette.Dark : ForgePalette.Light).WindowBg);

    internal void OnTerminalResized(TerminalTabState state)
    {
        if (_backend is null ||
            string.IsNullOrEmpty(state.HostTerminalId))
        {
            return;
        }

        _backend.ResizeTerminalTab(state.HostTerminalId, state.Emulator.Columns, state.Emulator.Rows);
    }

    private void FlushPendingTerminalAmbiguousKey()
    {
        if (_pendingAmbiguousTerminalState is not { } pending)
        {
            return;
        }

        _pendingAmbiguousTerminalState = null;
        if (pending.PendingAmbiguousFallback is { } fallback)
        {
            pending.PendingAmbiguousFallback = null;
            SendTerminalInput(pending, fallback);
        }
    }

    [Command]
    private void TerminalFlushAmbiguousKey() => FlushPendingTerminalAmbiguousKey();

    internal static void ClearPendingTerminalAmbiguous(TerminalTabState state)
    {
        state.PendingAmbiguousFallback = null;
    }

    internal static TerminalKeyAction EncodeTerminalKeyAction(TerminalTabState state, KeyState key, out string? data) =>
        EncodeTerminalKeyAction(state, key.Key, key.Modifiers, OperatingSystem.IsMacOS(), out data);

    internal static TerminalKeyAction EncodeTerminalKeyAction(
        TerminalTabState state,
        int keyCode,
        KeyModifiers rawModifiers,
        bool isMacOs,
        out string? data)
    {
        data = null;

        // CushtyUI maps ⌘ to Ctrl and physical Ctrl to Meta on macOS; the terminal's encoding follows the old
        // Avalonia model where ⌘ is Meta and physical Ctrl is Control.
        var modifiers = LogicalTerminalModifiers(rawModifiers, isMacOs);

        // Ctrl+` is the shell's new-terminal shortcut (⌘+` on macOS), and the old control kept physical Ctrl+` free
        // on macOS too: leave both to the window.
        if (keyCode == Keys.Backquote &&
            ((rawModifiers & KeyModifiers.Ctrl) != 0 || (modifiers & KeyModifiers.Ctrl) != 0))
        {
            return TerminalKeyAction.PassThrough;
        }

        if (isMacOs
                ? keyCode == Keys.F && modifiers == KeyModifiers.Meta
                : keyCode == Keys.F && modifiers == KeyModifiers.Ctrl)
        {
            return TerminalKeyAction.OpenSearch;
        }

        if (state.IsSearchVisible && keyCode == Keys.Escape && modifiers == KeyModifiers.None)
        {
            return TerminalKeyAction.CloseSearch;
        }

        if (isMacOs
                ? keyCode == Keys.C && (modifiers & KeyModifiers.Meta) != 0
                : keyCode == Keys.C && (modifiers & (KeyModifiers.Ctrl | KeyModifiers.Shift)) ==
                    (KeyModifiers.Ctrl | KeyModifiers.Shift))
        {
            return TerminalKeyAction.CopySelection;
        }

        if (isMacOs
                ? keyCode == Keys.V && (modifiers & KeyModifiers.Meta) != 0
                : keyCode == Keys.V && (modifiers & (KeyModifiers.Ctrl | KeyModifiers.Shift)) ==
                    (KeyModifiers.Ctrl | KeyModifiers.Shift))
        {
            return TerminalKeyAction.Paste;
        }

        var terminalModifiers = ToTerminalModifiers(modifiers);
        if (TryMapTerminalKey(keyCode, out var terminalKey))
        {
            Span<byte> buffer = stackalloc byte[KeyEncoder.MaxSequenceLength];
            if (KeyEncoder.TryEncode(
                    terminalKey,
                    terminalModifiers,
                    state.Emulator.Modes,
                    buffer,
                    out var written))
            {
                data = Encoding.UTF8.GetString(buffer[..written]);
                return TerminalKeyAction.Send;
            }

            return TerminalKeyAction.PassThrough;
        }

        if ((modifiers & (KeyModifiers.Ctrl | KeyModifiers.Alt)) == 0)
        {
            return TerminalKeyAction.PassThrough;
        }

        // The layout may use Ctrl+Alt (AltGr) or macOS Option to type a character: the character then arrives through
        // OnText in the same event batch. CushtyUI has no consumed-modifier flag, so defer the key-down encoding one
        // batch: typed text clears the pending fallback, and without text the encoded chord is delivered.
        var ctrlAlt = (modifiers & (KeyModifiers.Ctrl | KeyModifiers.Alt)) ==
                      (KeyModifiers.Ctrl | KeyModifiers.Alt);
        var ambiguousChord = ctrlAlt || (isMacOs && (modifiers & KeyModifiers.Alt) != 0);

        if (!TryGetTerminalKeyRune(keyCode, out var rune))
        {
            return TerminalKeyAction.PassThrough;
        }

        if ((modifiers & KeyModifiers.Shift) != 0)
        {
            rune = ShiftTerminalKeyRune(rune);
        }

        Span<byte> encoded = stackalloc byte[8];
        var free = terminalModifiers & (TerminalModifiers.Control | TerminalModifiers.Alt | TerminalModifiers.Shift);
        if (!KeyEncoder.TryEncodeChar(rune, free, encoded, out var length))
        {
            return TerminalKeyAction.PassThrough;
        }

        data = Encoding.UTF8.GetString(encoded[..length]);
        return ambiguousChord ? TerminalKeyAction.DeferAmbiguous : TerminalKeyAction.Send;
    }

    private static KeyModifiers LogicalTerminalModifiers(KeyModifiers modifiers, bool isMacOs)
    {
        if (!isMacOs)
        {
            return modifiers;
        }

        var translated = modifiers & ~(KeyModifiers.Ctrl | KeyModifiers.Meta);
        if ((modifiers & KeyModifiers.Ctrl) != 0)
        {
            translated |= KeyModifiers.Meta;
        }

        if ((modifiers & KeyModifiers.Meta) != 0)
        {
            translated |= KeyModifiers.Ctrl;
        }

        return translated;
    }

    private static bool TryMapTerminalKey(int keyCode, out TerminalKey terminalKey)
    {
        switch (keyCode)
        {
            case var _ when keyCode == Keys.Enter:
                terminalKey = TerminalKey.Enter;
                return true;
            case var _ when keyCode == Keys.Tab:
                terminalKey = TerminalKey.Tab;
                return true;
            case var _ when keyCode == Keys.Backspace:
                terminalKey = TerminalKey.Backspace;
                return true;
            case var _ when keyCode == Keys.Escape:
                terminalKey = TerminalKey.Escape;
                return true;
            case var _ when keyCode == Keys.Up:
                terminalKey = TerminalKey.Up;
                return true;
            case var _ when keyCode == Keys.Down:
                terminalKey = TerminalKey.Down;
                return true;
            case var _ when keyCode == Keys.Left:
                terminalKey = TerminalKey.Left;
                return true;
            case var _ when keyCode == Keys.Right:
                terminalKey = TerminalKey.Right;
                return true;
            case var _ when keyCode == Keys.Home:
                terminalKey = TerminalKey.Home;
                return true;
            case var _ when keyCode == Keys.End:
                terminalKey = TerminalKey.End;
                return true;
            case var _ when keyCode == Keys.PageUp:
                terminalKey = TerminalKey.PageUp;
                return true;
            case var _ when keyCode == Keys.PageDown:
                terminalKey = TerminalKey.PageDown;
                return true;
            case var _ when keyCode == Keys.Insert:
                terminalKey = TerminalKey.Insert;
                return true;
            case var _ when keyCode == Keys.Delete:
                terminalKey = TerminalKey.Delete;
                return true;
            case var _ when keyCode == Keys.F1:
                terminalKey = TerminalKey.F1;
                return true;
            case var _ when keyCode == Keys.F2:
                terminalKey = TerminalKey.F2;
                return true;
            case var _ when keyCode == Keys.F3:
                terminalKey = TerminalKey.F3;
                return true;
            case var _ when keyCode == Keys.F4:
                terminalKey = TerminalKey.F4;
                return true;
            case var _ when keyCode == Keys.F5:
                terminalKey = TerminalKey.F5;
                return true;
            case var _ when keyCode == Keys.F6:
                terminalKey = TerminalKey.F6;
                return true;
            case var _ when keyCode == Keys.F7:
                terminalKey = TerminalKey.F7;
                return true;
            case var _ when keyCode == Keys.F8:
                terminalKey = TerminalKey.F8;
                return true;
            case var _ when keyCode == Keys.F9:
                terminalKey = TerminalKey.F9;
                return true;
            case var _ when keyCode == Keys.F10:
                terminalKey = TerminalKey.F10;
                return true;
            case var _ when keyCode == Keys.F11:
                terminalKey = TerminalKey.F11;
                return true;
            case var _ when keyCode == Keys.F12:
                terminalKey = TerminalKey.F12;
                return true;
            default:
                terminalKey = default;
                return false;
        }
    }

    private static TerminalModifiers ToTerminalModifiers(KeyModifiers modifiers)
    {
        var result = TerminalModifiers.None;
        if ((modifiers & KeyModifiers.Shift) != 0)
        {
            result |= TerminalModifiers.Shift;
        }

        if ((modifiers & KeyModifiers.Alt) != 0)
        {
            result |= TerminalModifiers.Alt;
        }

        if ((modifiers & KeyModifiers.Ctrl) != 0)
        {
            result |= TerminalModifiers.Control;
        }

        if ((modifiers & KeyModifiers.Meta) != 0)
        {
            result |= TerminalModifiers.Meta;
        }

        return result;
    }

    private static bool TryGetTerminalKeyRune(int keyCode, out int rune)
    {
        if (keyCode >= Keys.A && keyCode <= Keys.Z)
        {
            rune = 'a' + (keyCode - Keys.A);
            return true;
        }

        if (keyCode >= Keys.D0 && keyCode <= Keys.D9)
        {
            rune = '0' + (keyCode - Keys.D0);
            return true;
        }

        rune = keyCode switch
        {
            Keys.Space => ' ',
            Keys.Backquote => '`',
            Keys.Minus => '-',
            Keys.EqualsSign => '=',
            Keys.LeftBracket => '[',
            Keys.RightBracket => ']',
            Keys.Backslash => '\\',
            Keys.Semicolon => ';',
            Keys.Quote => '\'',
            Keys.Comma => ',',
            Keys.Period => '.',
            Keys.Slash => '/',
            _ => -1,
        };
        return rune >= 0;
    }

    private static int ShiftTerminalKeyRune(int rune) => rune switch
    {
        >= 'a' and <= 'z' => rune - 32,
        >= '0' and <= '9' => ")!@#$%^&*("[rune - '0'],
        '`' => '~',
        '-' => '_',
        '=' => '+',
        '[' => '{',
        ']' => '}',
        '\\' => '|',
        ';' => ':',
        '\'' => '"',
        ',' => '<',
        '.' => '>',
        '/' => '?',
        _ => rune,
    };

    internal static byte[]? ProcessTerminalPointerDrag(
        TerminalTabState state,
        PointerDrag drag,
        float scrollOffsetY,
        out string? openUri)
    {
        openUri = null;
        var emulator = state.Emulator;
        if (drag.Cancelled)
        {
            state.IsSelecting = false;
            state.ForwardedMousePress = false;
            state.HasMotionCell = false;
            return null;
        }

        var modifiers = LogicalTerminalModifiers(drag.Modifiers, OperatingSystem.IsMacOS());
        var shift = (modifiers & KeyModifiers.Shift) != 0;

        switch (drag.Phase)
        {
            case DragPhase.Down:
                state.HasMotionCell = false;
                state.IsSelecting = false;
                state.ForwardedMousePress = false;
                if (emulator.MouseMode != MouseTracking.None && !shift)
                {
                    if (TryEncodeTerminalMouseAt(
                            state,
                            MouseEventKind.Press,
                            MouseButton.Left,
                            drag.Point,
                            modifiers,
                            out var press))
                    {
                        state.ForwardedMousePress = true;
                        return press;
                    }

                    return null;
                }

                if ((modifiers & KeyModifiers.Ctrl) != 0 &&
                    TryGetTerminalHyperlinkAt(state, drag.Point, scrollOffsetY) is { } linkUri)
                {
                    openUri = linkUri;
                    return null;
                }

                var cell = TerminalContentCell(state, drag.Point, scrollOffsetY);
                if (drag.Clicks >= 3)
                {
                    SelectTerminalLine(state, cell.LineIndex);
                }
                else if (drag.Clicks == 2)
                {
                    SelectTerminalWord(state, cell.LineIndex, cell.Column);
                }
                else
                {
                    var lineKey = emulator.ScrollbackDropped + cell.LineIndex;
                    state.SelectionAnchorLineKey = lineKey;
                    state.SelectionAnchorColumn = cell.Column;
                    state.SelectionFocusLineKey = lineKey;
                    state.SelectionFocusColumn = cell.Column;
                    state.HasSelection = false;
                    state.IsSelecting = true;
                }

                return null;

            case DragPhase.Move:
                if (state.ForwardedMousePress)
                {
                    return TryEncodeTerminalMouseAt(
                        state,
                        MouseEventKind.Move,
                        MouseButton.Left,
                        drag.Point,
                        modifiers,
                        out var move)
                        ? move
                        : null;
                }

                if (!state.IsSelecting)
                {
                    return null;
                }

                var moved = TerminalContentCell(state, drag.Point, scrollOffsetY);
                var movedKey = emulator.ScrollbackDropped + moved.LineIndex;
                if (movedKey != state.SelectionFocusLineKey || moved.Column != state.SelectionFocusColumn)
                {
                    state.SelectionFocusLineKey = movedKey;
                    state.SelectionFocusColumn = moved.Column;
                    state.HasSelection = movedKey != state.SelectionAnchorLineKey ||
                                         moved.Column != state.SelectionAnchorColumn ||
                                         state.HasSelection;
                }

                return null;

            case DragPhase.Up:
                if (state.IsSelecting)
                {
                    state.IsSelecting = false;
                    state.HasSelection = state.SelectionAnchorLineKey != state.SelectionFocusLineKey ||
                                         state.SelectionAnchorColumn != state.SelectionFocusColumn ||
                                         state.HasSelection;
                    return null;
                }

                if (state.ForwardedMousePress)
                {
                    state.ForwardedMousePress = false;
                    return TryEncodeTerminalMouseAt(
                        state,
                        MouseEventKind.Release,
                        MouseButton.Left,
                        drag.Point,
                        modifiers,
                        out var release)
                        ? release
                        : null;
                }

                return null;
        }

        return null;
    }

    internal static byte[]? ProcessTerminalPointerMove(
        TerminalTabState state,
        PointerState pointer,
        KeyModifiers modifiers)
    {
        modifiers = LogicalTerminalModifiers(modifiers, OperatingSystem.IsMacOS());
        var emulator = state.Emulator;
        if (emulator.MouseMode != MouseTracking.AnyEvent ||
            !pointer.Inside ||
            (modifiers & KeyModifiers.Shift) != 0)
        {
            state.HasMotionCell = false;
            return null;
        }

        TerminalViewportCell(state, pointer.Point, out var column, out var row);
        if (state.HasMotionCell &&
            state.LastMotionColumn == column &&
            state.LastMotionRow == row)
        {
            return null;
        }

        state.LastMotionColumn = column;
        state.LastMotionRow = row;
        state.HasMotionCell = true;
        return TryEncodeTerminalMouseAt(
            state,
            MouseEventKind.Move,
            MouseButton.None,
            pointer.Point,
            modifiers,
            out var sequence)
            ? sequence
            : null;
    }

    internal static byte[]? ProcessTerminalWheel(TerminalTabState state, WheelState wheel)
    {
        if (wheel.Delta.Y == 0f)
        {
            return null;
        }

        var emulator = state.Emulator;
        var notches = Math.Max(1, (int)MathF.Round(MathF.Abs(wheel.Delta.Y) / TerminalWheelNotchPixels));
        var up = wheel.Delta.Y < 0f;
        if (emulator.MouseMode != MouseTracking.None)
        {
            TerminalViewportCell(state, wheel.Point, out var column, out var row);
            var logicalModifiers = LogicalTerminalModifiers(wheel.Modifiers, OperatingSystem.IsMacOS());
            List<byte>? bytes = null;
            for (var i = 0; i < notches; i++)
            {
                if (TryEncodeTerminalMouseAt(
                        state,
                        MouseEventKind.Press,
                        up ? MouseButton.WheelUp : MouseButton.WheelDown,
                        column,
                        row,
                        logicalModifiers,
                        out var sequence))
                {
                    bytes ??= [];
                    bytes.AddRange(sequence);
                }
            }

            return bytes?.ToArray();
        }

        if (emulator.IsAlternateScreen)
        {
            Span<byte> arrow = stackalloc byte[KeyEncoder.MaxSequenceLength];
            if (!KeyEncoder.TryEncode(
                    up ? TerminalKey.Up : TerminalKey.Down,
                    TerminalModifiers.None,
                    emulator.Modes,
                    arrow,
                    out var written))
            {
                return null;
            }

            var result = new byte[written * notches];
            for (var i = 0; i < notches; i++)
            {
                arrow[..written].CopyTo(result.AsSpan(i * written));
            }

            return result;
        }

        return null;
    }

    private static bool TryEncodeTerminalMouseAt(
        TerminalTabState state,
        MouseEventKind kind,
        MouseButton button,
        Vector2 point,
        KeyModifiers modifiers,
        out byte[] sequence)
    {
        TerminalViewportCell(state, point, out var column, out var row);
        return TryEncodeTerminalMouseAt(state, kind, button, column, row, modifiers, out sequence);
    }

    private static bool TryEncodeTerminalMouseAt(
        TerminalTabState state,
        MouseEventKind kind,
        MouseButton button,
        int column,
        int row,
        KeyModifiers modifiers,
        out byte[] sequence)
    {
        Span<byte> buffer = stackalloc byte[MouseEncoder.MaxSequenceLength];
        if (!MouseEncoder.TryEncode(
                kind,
                button,
                column,
                row,
                ToTerminalModifiers(modifiers),
                state.Emulator.MouseMode,
                state.Emulator.MouseSgr,
                buffer,
                out var written))
        {
            sequence = [];
            return false;
        }

        sequence = buffer[..written].ToArray();
        return true;
    }

    private static void TerminalViewportCell(TerminalTabState state, Vector2 point, out int column, out int row)
    {
        var emulator = state.Emulator;
        column = Math.Clamp((int)MathF.Floor(point.X / state.CellWidth), 0, Math.Max(0, emulator.Columns - 1));
        row = Math.Clamp(
            (int)MathF.Floor(point.Y / state.RowHeight),
            0,
            Math.Max(0, emulator.Rows - 1));
    }

    private static (int LineIndex, int Column) TerminalContentCell(
        TerminalTabState state,
        Vector2 point,
        float scrollOffsetY)
    {
        var emulator = state.Emulator;
        var column = Math.Clamp((int)MathF.Floor(point.X / state.CellWidth), 0, Math.Max(0, emulator.Columns - 1));
        var line = Math.Clamp(
            (int)MathF.Floor((point.Y + scrollOffsetY) / state.RowHeight),
            0,
            Math.Max(0, emulator.TotalLines - 1));
        return (line, column);
    }

    private static void SelectTerminalLine(TerminalTabState state, int lineIndex)
    {
        var emulator = state.Emulator;
        var key = emulator.ScrollbackDropped + lineIndex;
        state.SelectionAnchorLineKey = key;
        state.SelectionAnchorColumn = 0;
        state.SelectionFocusLineKey = key;
        state.SelectionFocusColumn = Math.Max(0, emulator.Columns - 1);
        state.HasSelection = true;
        state.IsSelecting = false;
    }

    private static void SelectTerminalWord(TerminalTabState state, int lineIndex, int column)
    {
        var emulator = state.Emulator;
        var (start, end) = TerminalText.WordAt(emulator, lineIndex, column);
        var key = emulator.ScrollbackDropped + lineIndex;
        state.SelectionAnchorLineKey = key;
        state.SelectionAnchorColumn = start;
        state.SelectionFocusLineKey = key;
        state.SelectionFocusColumn = end;
        state.HasSelection = true;
        state.IsSelecting = false;
    }

    internal static bool TryComputeTerminalSelectionForLine(
        TerminalTabState state,
        long lineKey,
        int columns,
        out int fromColumn,
        out int toColumn)
    {
        fromColumn = -1;
        toColumn = -1;
        if (!state.HasSelection || columns <= 0)
        {
            return false;
        }

        GetTerminalSelectionOrder(
            state,
            out var anchorKey,
            out var anchorColumn,
            out var focusKey,
            out var focusColumn);
        if (lineKey < anchorKey || lineKey > focusKey)
        {
            return false;
        }

        int start;
        int end;
        if (anchorKey == focusKey)
        {
            start = anchorColumn;
            end = focusColumn;
        }
        else if (lineKey == anchorKey)
        {
            start = anchorColumn;
            end = columns - 1;
        }
        else if (lineKey == focusKey)
        {
            start = 0;
            end = focusColumn;
        }
        else
        {
            start = 0;
            end = columns - 1;
        }

        start = Math.Clamp(start, 0, columns - 1);
        end = Math.Clamp(end, start, columns - 1);
        fromColumn = start;
        toColumn = end;
        return true;
    }

    private static void GetTerminalSelectionOrder(
        TerminalTabState state,
        out long anchorKey,
        out int anchorColumn,
        out long focusKey,
        out int focusColumn)
    {
        if (state.SelectionAnchorLineKey < state.SelectionFocusLineKey ||
            (state.SelectionAnchorLineKey == state.SelectionFocusLineKey &&
             state.SelectionAnchorColumn <= state.SelectionFocusColumn))
        {
            anchorKey = state.SelectionAnchorLineKey;
            anchorColumn = state.SelectionAnchorColumn;
            focusKey = state.SelectionFocusLineKey;
            focusColumn = state.SelectionFocusColumn;
        }
        else
        {
            anchorKey = state.SelectionFocusLineKey;
            anchorColumn = state.SelectionFocusColumn;
            focusKey = state.SelectionAnchorLineKey;
            focusColumn = state.SelectionAnchorColumn;
        }
    }

    internal static string GetTerminalSelectionText(TerminalTabState state)
    {
        if (!state.HasSelection)
        {
            return string.Empty;
        }

        GetTerminalSelectionOrder(
            state,
            out var firstKey,
            out var firstColumn,
            out var lastKey,
            out var lastColumn);
        var emulator = state.Emulator;
        var dropped = emulator.ScrollbackDropped;
        if (firstKey < dropped || lastKey < dropped || emulator.TotalLines == 0)
        {
            return string.Empty;
        }

        var firstLine = (int)Math.Clamp(firstKey - dropped, 0, emulator.TotalLines - 1);
        var lastLine = (int)Math.Clamp(lastKey - dropped, 0, emulator.TotalLines - 1);
        if (lastLine < firstLine)
        {
            return string.Empty;
        }

        return TerminalText.GetText(emulator, (firstLine, firstColumn), (lastLine, lastColumn));
    }

    private static string? TryGetTerminalHyperlinkAt(
        TerminalTabState state,
        Vector2 point,
        float scrollOffsetY)
    {
        var emulator = state.Emulator;
        if (emulator.TotalLines == 0)
        {
            return null;
        }

        var (lineIndex, column) = TerminalContentCell(state, point, scrollOffsetY);
        if (lineIndex < 0 || lineIndex >= emulator.TotalLines)
        {
            return null;
        }

        var line = emulator.GetLine(lineIndex);
        if (column < 0 || column >= line.Count)
        {
            return null;
        }

        var cell = line[column];
        return cell.HyperlinkId != 0 ? emulator.GetHyperlink(cell.HyperlinkId) : null;
    }
}

internal sealed partial class ForgeFloatingBottomTabWindowApp
{
    private readonly KeyState _floatingTerminalKeyState = new();
    private readonly PointerDrag _floatingTerminalPointerDrag = new();
    private readonly PointerState _floatingTerminalPointerState = new();
    private readonly TerminalWheelState _floatingTerminalWheelState = new();
    private ForgeWorkbenchPrototypeApp.TerminalTabState? _floatingPendingAmbiguousTerminalState;

    [Command]
    private void FloatingTerminalKeyEvent()
    {
        if (_host.GetFloatingTerminalState(_tabId) is not { } state)
        {
            return;
        }

        FlushFloatingTerminalAmbiguousKey();
        var action = ForgeWorkbenchPrototypeApp.EncodeTerminalKeyAction(state, _floatingTerminalKeyState, out var data);
        switch (action)
        {
            case TerminalKeyAction.PassThrough:
                _floatingTerminalKeyState.Handled = false;
                break;
            case TerminalKeyAction.Send:
                _host.SendFloatingTerminalInput(_tabId, data!);
                break;
            case TerminalKeyAction.DeferAmbiguous:
                state.PendingAmbiguousFallback = data;
                _floatingPendingAmbiguousTerminalState = state;
                Post(FloatingTerminalFlushAmbiguousKeyCommand);
                break;
            case TerminalKeyAction.OpenSearch:
                ForgeWorkbenchPrototypeApp.OpenTerminalSearchState(state);
                Focus(state.SearchInputId);
                break;
            case TerminalKeyAction.CloseSearch:
                ForgeWorkbenchPrototypeApp.CloseTerminalSearchState(state);
                break;
            case TerminalKeyAction.CopySelection:
                state.IsContextMenuOpen = false;
                var text = ForgeWorkbenchPrototypeApp.GetTerminalSelectionText(state);
                if (text.Length > 0)
                {
                    SetClipboard(text);
                }

                break;
            case TerminalKeyAction.Paste:
                _host.SendFloatingTerminalInput(
                    _tabId,
                    ForgeWorkbenchPrototypeApp.WrapTerminalPaste(
                        state,
                        ForgeWorkbenchPrototypeApp.NormalizeTerminalPaste(ClipboardText())));
                break;
        }
    }

    private void FlushFloatingTerminalAmbiguousKey()
    {
        if (_floatingPendingAmbiguousTerminalState is not { } pending)
        {
            return;
        }

        _floatingPendingAmbiguousTerminalState = null;
        if (pending.PendingAmbiguousFallback is { } fallback)
        {
            pending.PendingAmbiguousFallback = null;
            _host.SendFloatingTerminalInput(_tabId, fallback);
        }
    }

    [Command]
    private void FloatingTerminalFlushAmbiguousKey() => FlushFloatingTerminalAmbiguousKey();

    [Command]
    private void FloatingTerminalPointerDragEvent()
    {
        if (_host.GetFloatingTerminalState(_tabId) is not { } state)
        {
            return;
        }

        var scrollY = ScrollOffsetOf(state.SurfaceId).Y;
        var sequence = ForgeWorkbenchPrototypeApp.ProcessTerminalPointerDrag(
            state,
            _floatingTerminalPointerDrag,
            scrollY,
            out var openUri);
        if (openUri is not null)
        {
            OpenFloatingTerminalHyperlink(openUri);
        }
        else if (sequence is not null)
        {
            state.Owner?.SendTerminalInputBytes(state, sequence);
        }
    }

    [Command]
    private void FloatingTerminalPointerMoveEvent()
    {
        if (_host.GetFloatingTerminalState(_tabId) is not { } state)
        {
            return;
        }

        if (ForgeWorkbenchPrototypeApp.ProcessTerminalPointerMove(
                state,
                _floatingTerminalPointerState,
                Modifiers) is { } sequence)
        {
            state.Owner?.SendTerminalInputBytes(state, sequence);
        }
    }

    [Command]
    private void FloatingTerminalWheelEvent()
    {
        if (_host.GetFloatingTerminalState(_tabId) is not { } state ||
            _floatingTerminalWheelState.Delta.Y == 0f)
        {
            return;
        }

        var emulator = state.Emulator;
        if (emulator.MouseMode == MouseTracking.None && !emulator.IsAlternateScreen)
        {
            var target = ForgeWorkbenchPrototypeApp.TerminalWheelTargetOffset(
                state,
                _floatingTerminalWheelState,
                ScrollOffsetOf(state.SurfaceId).Y);
            ScrollTo(state.SurfaceId, target);
            return;
        }

        if (ForgeWorkbenchPrototypeApp.ProcessTerminalWheel(state, _floatingTerminalWheelState) is { } sequence)
        {
            state.Owner?.SendTerminalInputBytes(state, sequence);
        }
    }

    private void OpenFloatingTerminalHyperlink(string uri)
    {
        if (ForgeWorkbenchPrototypeApp.NormalizeTerminalHyperlinkUri(uri) is not { } target)
        {
            return;
        }

        if (!OpenUrl(target))
        {
            Forge.Logging.ForgeLog.Warn("terminal", $"the link could not be opened: {target}");
        }
    }
}
