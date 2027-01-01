using System.Globalization;
using CushtyUI.Platform;
using Forge.App.Localization;

namespace Forge.App.UI.Controls;

internal readonly record struct ForgeKeymapDef(
    string ActionId,
    string ScopeKey,
    string TitleKey,
    string DefaultGesture,
    bool EditorAndViewConflictGroup)
{
    public string Scope => Loc.Instance[ScopeKey];

    public string Title => Loc.Instance[TitleKey];
}

internal static class ForgeKeymapCatalog
{
    public static readonly ForgeKeymapDef[] Defs =
    [
        new("window.newTerminal", "keymap.scope.window", "keymap.action.window.newTerminal", "Ctrl+OemTilde", false),
        new("window.openFilePalette", "keymap.scope.window", "keymap.action.window.openFilePalette", "Ctrl+P", false),
        new("window.openCommandPalette", "keymap.scope.window", "keymap.action.window.openCommandPalette", "Ctrl+Shift+P", false),
        new("window.toggleCommandPalette", "keymap.scope.window", "keymap.action.window.toggleCommandPalette", "Ctrl+K", false),
        new("window.openSearchPalette", "keymap.scope.window", "keymap.action.window.openSearchPalette", "Ctrl+Shift+F", false),
        new("window.toggleSpeech", "keymap.scope.window", "keymap.action.window.toggleSpeech", "Alt+M", false),
        new("window.cancelSpeech", "keymap.scope.window", "keymap.action.window.cancelSpeech", "Alt+N", false),
        new("editor.undo", "keymap.scope.editor", "keymap.action.editor.undo", "Ctrl+Z", true),
        new("editor.redo", "keymap.scope.editor", "keymap.action.editor.redo", "Ctrl+Y", true),
        new("editor.cut", "keymap.scope.editor", "keymap.action.editor.cut", "Ctrl+X", true),
        new("editor.copy", "keymap.scope.editor", "keymap.action.editor.copy", "Ctrl+C", true),
        new("editor.paste", "keymap.scope.editor", "keymap.action.editor.paste", "Ctrl+V", true),
        new("editor.selectAll", "keymap.scope.editor", "keymap.action.editor.selectAll", "Ctrl+A", true),
        new("editor.toggleFold", "keymap.scope.editor", "keymap.action.editor.toggleFold", "Ctrl+Shift+OemOpenBrackets", true),
        new("editor.foldAll", "keymap.scope.editor", "keymap.action.editor.foldAll", "Ctrl+Alt+OemOpenBrackets", true),
        new("editor.unfoldAll", "keymap.scope.editor", "keymap.action.editor.unfoldAll", "Ctrl+Alt+OemCloseBrackets", true),
        new("editor.find", "keymap.scope.editor", "keymap.action.editor.find", "Ctrl+F", true),
        new("editor.replace", "keymap.scope.editor", "keymap.action.editor.replace", "Ctrl+H", true),
        new("editor.codeAction", "keymap.scope.editor", "keymap.action.editor.codeAction", "Ctrl+OemPeriod", true),
        new("editor.rename", "keymap.scope.editor", "keymap.action.editor.rename", "F2", true),
        new("editor.format", "keymap.scope.editor", "keymap.action.editor.format", "Shift+Alt+F", true),
        new("editor.definition", "keymap.scope.editor", "keymap.action.editor.definition", "F12", true),
        new("editor.implementation", "keymap.scope.editor", "keymap.action.editor.implementation", "Ctrl+F12", true),
        new("editor.signatureHelp", "keymap.scope.editor", "keymap.action.editor.signatureHelp", "Ctrl+Shift+Space", true),
        new("editor.toggleInlayHints", "keymap.scope.editor", "keymap.action.editor.toggleInlayHints", "Ctrl+Alt+I", true),
        new("view.saveDocument", "keymap.scope.view", "keymap.action.view.saveDocument", "Ctrl+S", true),
        new("view.nextUnviewedChange", "keymap.scope.view", "keymap.action.view.nextUnviewedChange", "J", true),
        new("view.lspCompletion", "keymap.scope.view", "keymap.action.view.lspCompletion", "Ctrl+Space", true),
        new("view.lspReferences", "keymap.scope.view", "inspector.editorLsp.hover.references", "Shift+F12", true),
        new("view.lspWorkspaceSymbol", "keymap.scope.view", "keymap.action.view.lspWorkspaceSymbol", "Ctrl+T", true),
    ];

    public static string FormatChord(int key, KeyModifiers modifiers)
    {
        var parts = new List<string>(5);
        if (modifiers.HasFlag(KeyModifiers.Ctrl))
        {
            parts.Add("Ctrl");
        }

        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            parts.Add("Shift");
        }

        if (modifiers.HasFlag(KeyModifiers.Alt))
        {
            parts.Add("Alt");
        }

        if (modifiers.HasFlag(KeyModifiers.Meta))
        {
            parts.Add("Meta");
        }

        parts.Add(FormatKey(key));
        return string.Join('+', parts);
    }

    private static string FormatKey(int key) => key switch
    {
        Keys.Backquote => "`",
        Keys.LeftBracket => "[",
        Keys.RightBracket => "]",
        Keys.Period => ".",
        Keys.Comma => ",",
        Keys.Slash => "/",
        Keys.Minus => "-",
        Keys.EqualsSign => "=",
        Keys.Backslash => "\\",
        Keys.Semicolon => ";",
        Keys.Quote => "\"",
        Keys.Enter or Keys.KeypadEnter => "Enter",
        Keys.Space => "Space",
        Keys.Escape => "Escape",
        Keys.Tab => "Tab",
        Keys.Backspace => "Backspace",
        Keys.Delete => "Delete",
        Keys.Insert => "Insert",
        Keys.Home => "Home",
        Keys.End => "End",
        Keys.PageUp => "PageUp",
        Keys.PageDown => "PageDown",
        Keys.Up => "Up",
        Keys.Down => "Down",
        Keys.Left => "Left",
        Keys.Right => "Right",
        Keys.Application or Keys.Menu => "Menu",
        >= Keys.F1 and <= Keys.F12 => Keys.Name(key),
        >= Keys.A and <= Keys.Z => char.ToUpperInvariant((char)key).ToString(),
        >= Keys.D0 and <= Keys.D9 => ((char)key).ToString(),
        _ => key.ToString(CultureInfo.InvariantCulture),
    };
}

/// <summary>
/// The effective keyboard bindings after applying the user's <c>keymapOverrides</c> preference entries
/// (<c>actionId|gesture</c>) on top of <see cref="ForgeKeymapCatalog.Defs"/>.
/// </summary>
public sealed class ForgeKeymap
{
    private readonly Dictionary<string, (int Key, KeyModifiers Modifiers)> _defaults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Key, KeyModifiers Modifiers)> _bindings = new(StringComparer.Ordinal);
    private string[] _appliedOverrides = [];

    public ForgeKeymap()
    {
        foreach (var def in ForgeKeymapCatalog.Defs)
        {
            if (!TryParseGesture(def.DefaultGesture, out var key, out var modifiers))
            {
                continue;
            }

            _defaults[def.ActionId] = (key, modifiers);
            _bindings[def.ActionId] = (key, modifiers);
        }
    }

    public bool ApplyOverrides(string[]? overrides)
    {
        var next = overrides ?? [];
        if (_appliedOverrides.AsSpan().SequenceEqual(next))
        {
            return false;
        }

        _appliedOverrides = [.. next];
        _bindings.Clear();
        foreach (var (actionId, binding) in _defaults)
        {
            _bindings[actionId] = binding;
        }

        for (var i = 0; i < next.Length; i++)
        {
            var entry = next[i];
            var separator = entry.IndexOf('|');
            if (separator <= 0 || separator >= entry.Length - 1)
            {
                continue;
            }

            var actionId = entry[..separator];
            if (!_defaults.ContainsKey(actionId))
            {
                continue;
            }

            if (TryParseGesture(entry[(separator + 1)..], out var key, out var modifiers))
            {
                _bindings[actionId] = (key, modifiers);
            }
        }

        return true;
    }

    public bool TryGet(string actionId, out int key, out KeyModifiers modifiers)
    {
        if (_bindings.TryGetValue(actionId, out var binding))
        {
            key = binding.Key;
            modifiers = binding.Modifiers;
            return true;
        }

        key = 0;
        modifiers = KeyModifiers.None;
        return false;
    }

    public bool TryMatchEditorKey(int key, KeyModifiers modifiers, out string actionId)
    {
        foreach (var def in ForgeKeymapCatalog.Defs)
        {
            if (def.ScopeKey == "keymap.scope.window" || def.ActionId == "view.nextUnviewedChange")
            {
                continue;
            }

            if (_bindings.TryGetValue(def.ActionId, out var binding)
                && binding.Key == key
                && binding.Modifiers == modifiers)
            {
                actionId = def.ActionId;
                return true;
            }
        }

        actionId = string.Empty;
        return false;
    }

    public bool IsDefaultBinding(string actionId) =>
        _defaults.TryGetValue(actionId, out var def)
        && _bindings.TryGetValue(actionId, out var effective)
        && def == effective;

    public bool IsReboundBuiltinDefault(int key, KeyModifiers modifiers)
    {
        foreach (var actionId in (ReadOnlySpan<string>)["editor.cut", "editor.copy", "editor.paste", "editor.selectAll"])
        {
            if (_defaults.TryGetValue(actionId, out var def)
                && def.Key == key
                && def.Modifiers == modifiers
                && _bindings.TryGetValue(actionId, out var effective)
                && effective != def)
            {
                return true;
            }
        }

        return false;
    }

    public string Format(string actionId) =>
        TryGet(actionId, out var key, out var modifiers)
            ? ForgeKeymapCatalog.FormatChord(key, modifiers)
            : string.Empty;

    public static bool TryParseGesture(string? text, out int key, out KeyModifiers modifiers)
    {
        key = 0;
        modifiers = KeyModifiers.None;
        var raw = (text ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return false;
        }

        var parts = raw.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !TryParseKeyToken(parts[^1], out key))
        {
            return false;
        }

        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= KeyModifiers.Ctrl;
                    break;
                case "shift":
                    modifiers |= KeyModifiers.Shift;
                    break;
                case "alt":
                case "option":
                    modifiers |= KeyModifiers.Alt;
                    break;
                case "meta":
                case "cmd":
                case "win":
                case "super":
                    modifiers |= KeyModifiers.Meta;
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private static bool TryParseKeyToken(string token, out int key)
    {
        key = 0;
        if (token.Length == 0)
        {
            return false;
        }

        if (token.Length == 1)
        {
            var ch = token[0];
            if (char.IsAsciiLetter(ch))
            {
                key = char.ToLowerInvariant(ch);
                return true;
            }

            if (char.IsAsciiDigit(ch))
            {
                key = ch;
                return true;
            }
        }

        switch (token.ToLowerInvariant())
        {
            case "`":
            case "~":
            case "oemtilde":
            case "oem3":
            case "backquote":
                key = Keys.Backquote;
                return true;
            case "[":
            case "{":
            case "oemopenbrackets":
            case "oem4":
            case "leftbracket":
                key = Keys.LeftBracket;
                return true;
            case "]":
            case "}":
            case "oemclosebrackets":
            case "oem6":
            case "rightbracket":
                key = Keys.RightBracket;
                return true;
            case ".":
            case ">":
            case "oemperiod":
            case "period":
                key = Keys.Period;
                return true;
            case ",":
            case "<":
            case "oemcomma":
            case "comma":
                key = Keys.Comma;
                return true;
            case "/":
            case "?":
            case "oemquestion":
            case "oem2":
            case "slash":
                key = Keys.Slash;
                return true;
            case "-":
            case "_":
            case "oemminus":
            case "minus":
                key = Keys.Minus;
                return true;
            case "=":
            case "+":
            case "oemplus":
            case "equal":
            case "equals":
            case "equalssign":
                key = Keys.EqualsSign;
                return true;
            case "\\":
            case "|":
            case "oempipe":
            case "oem5":
            case "oembackslash":
            case "oem102":
            case "backslash":
            case "pipe":
                key = Keys.Backslash;
                return true;
            case ";":
            case ":":
            case "oemsemicolon":
            case "oem1":
            case "semicolon":
                key = Keys.Semicolon;
                return true;
            case "'":
            case "\"":
            case "oemquotes":
            case "oem7":
            case "quote":
                key = Keys.Quote;
                return true;
            case "space":
            case "spacebar":
                key = Keys.Space;
                return true;
            case "enter":
            case "return":
            case "keypadenter":
                key = Keys.Enter;
                return true;
            case "escape":
            case "esc":
                key = Keys.Escape;
                return true;
            case "tab":
                key = Keys.Tab;
                return true;
            case "backspace":
            case "back":
                key = Keys.Backspace;
                return true;
            case "delete":
            case "del":
                key = Keys.Delete;
                return true;
            case "insert":
            case "ins":
                key = Keys.Insert;
                return true;
            case "home":
                key = Keys.Home;
                return true;
            case "end":
                key = Keys.End;
                return true;
            case "pageup":
                key = Keys.PageUp;
                return true;
            case "pagedown":
                key = Keys.PageDown;
                return true;
            case "up":
                key = Keys.Up;
                return true;
            case "down":
                key = Keys.Down;
                return true;
            case "left":
                key = Keys.Left;
                return true;
            case "right":
                key = Keys.Right;
                return true;
            case "apps":
            case "application":
            case "menu":
                key = Keys.Application;
                return true;
            case "browserback":
                key = Keys.BrowserBack;
                return true;
            case "browserforward":
                key = Keys.BrowserForward;
                return true;
            case "f1":
                key = Keys.F1;
                return true;
            case "f2":
                key = Keys.F2;
                return true;
            case "f3":
                key = Keys.F3;
                return true;
            case "f4":
                key = Keys.F4;
                return true;
            case "f5":
                key = Keys.F5;
                return true;
            case "f6":
                key = Keys.F6;
                return true;
            case "f7":
                key = Keys.F7;
                return true;
            case "f8":
                key = Keys.F8;
                return true;
            case "f9":
                key = Keys.F9;
                return true;
            case "f10":
                key = Keys.F10;
                return true;
            case "f11":
                key = Keys.F11;
                return true;
            case "f12":
                key = Keys.F12;
                return true;
        }

        if (token.Length == 2 && (token[0] is 'd' or 'D') && char.IsAsciiDigit(token[1]))
        {
            key = token[1];
            return true;
        }

        return false;
    }
}
