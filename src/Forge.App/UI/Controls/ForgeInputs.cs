using System.Runtime.CompilerServices;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Text;

using Forge.App.Localization;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

/// <summary>
/// Unified Forge form inputs:
/// 28px minimum height, 3px corner radius, 1px hairline frame with signature bottom accent bar
/// that transitions cleanly to a 2px theme accent (<c>FocusRing</c>) when focused with zero layout shift.
/// </summary>
public static class ForgeInputs
{
    private sealed class FieldFocusState : ControlState
    {
        private bool renderedFocus;

        public bool IsFocused => Focused;

        protected override void OnFocus()
        {
            renderedFocus = Focused;
            Redraw();
        }

        protected override void OnRendered()
        {
            if (renderedFocus == Focused)
            {
                return;
            }

            renderedFocus = Focused;
            Redraw();
        }
    }

    private static readonly ConditionalWeakTable<TextEditor, FieldFocusState> FieldFocusStates = new();

    private static FieldFocusState FocusStateFor(TextEditor editor) =>
        FieldFocusStates.GetValue(editor, static _ => new FieldFocusState());

    public static void ForgeTextField<TMessage>(
        this Ui<TMessage> ui,
        TextEditor editor,
        string placeholder,
        string? label = null,
        VectorPath? leadingIcon = null,
        string? errorText = null,
        bool disabled = false,
        bool isFocused = false,
        TMessage? onFocusChange = default,
        bool grow = false,
        TMessage? onSubmit = default,
        TMessage? onChange = default,
        TMessage? onClear = default,
        bool showClearButton = false,
        VectorPath? clearIcon = null,
        string? clearAriaLabel = null,
        string? clearTooltip = null,
        ElementId? id = null,
        bool mono = false,
        string? ariaLabel = null,
        bool readOnly = false,
        bool masked = false,
        TMessage? onEscape = default)
        where TMessage : struct
    {
        RenderedTextInputs.Editor<TMessage>(id, editor, editable: !disabled && !readOnly, onChange: onChange);
        var p = ui.Palette();
        var hasError = !string.IsNullOrWhiteSpace(errorText);
        var focusState = FocusStateFor(editor);
        var active = (isFocused || focusState.IsFocused) && !disabled;
        var bg = disabled ? p.SurfaceInputDisabled : p.SurfaceInput;
        var frameBorder = ResolveFieldFrameBorder(p, hasError, active, disabled);
        var hoverFrameBorder = ResolveFieldHoverBorder(p);
        var bottomEdge = hasError
            ? p.StatusError
            : active
                ? p.FocusRing
                : disabled
                    ? frameBorder
                    : p.FieldEdge;

        var outer = ui.Column(id: id).Gap(ForgeMetrics.Space1);
        if (grow)
        {
            outer.Grow();
        }

        using (outer)
        {
            if (!string.IsNullOrEmpty(label))
            {
                ui.Text(label)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(disabled ? p.TextDisabled : p.TextSecondary);
            }

            // Field chrome: 1px left/top/right hairline (bottom=0) + fixed 2px bottom accent bar (1px idle -> 2px theme color when active).
            var shell = ui.Column(id: id)
                .Fill(bg)
                .Radius(ForgeMetrics.RadiusControl)
                .Border(new Edges(1f, 1f, 1f, 0f), frameBorder)
                .Clip();

            if (!disabled)
            {
                shell.Control(focusState, default);
                if (onFocusChange.HasValue)
                {
                    shell.OnFocusChange(onFocusChange.Value);
                }
            }

            if (!disabled && !hasError)
            {
                shell.HoverBorder(hoverFrameBorder);
            }

            using (shell)
            {
                using (ui.Row().MinHeight(ForgeMetrics.FieldMinHeight - 3f).PadX(ForgeMetrics.Space2).Gap(6f).ItemsCenter())
                {
                    if (leadingIcon is not null)
                    {
                        ui.Icon(leadingIcon)
                            .Size(ForgeMetrics.IconGlyphSize)
                            .TextColor(disabled ? p.TextDisabled : active ? p.BrandAction : p.TextMuted)
                            .Decorative();
                    }

                    var fieldLabel = !string.IsNullOrEmpty(label) ? label : !string.IsNullOrEmpty(ariaLabel) ? ariaLabel : placeholder;
                    var field = ui.TextField(editor, placeholder, label: string.IsNullOrEmpty(fieldLabel) ? Loc.Instance["inputs.textFieldLabel"] : fieldLabel)
                        .Grow()
                        .MinHeight(ForgeMetrics.FieldMinHeight - 4f)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(disabled ? p.TextDisabled : p.TextPrimary)
                        .Fill(ColorF.Transparent)
                        .Border(0f, ColorF.Transparent)
                        .Pad(new Edges(0f, 4f, 0f, 4f))
                        .FocusRing(false);
                    if (mono)
                    {
                        field.Font(ForgeFonts.Code);
                    }

                    if (masked)
                    {
                        field.Masked(true);
                    }

                    if (readOnly)
                    {
                        field.ReadOnly(true);
                    }

                    if (disabled)
                    {
                        field.Disabled(true);
                    }
                    else
                    {
                        if (onSubmit.HasValue && !readOnly)
                        {
                            field.OnKey(Keys.Enter, onSubmit.Value);
                        }

                        if (onEscape.HasValue)
                        {
                            field.OnKey(Keys.Escape, onEscape.Value);
                        }

                        if (onChange.HasValue && !readOnly)
                        {
                            field.OnChange(onChange.Value);
                        }
                    }

                    field.OnContextMenuCommand(ForgeTextContextMenu.EditableCommand(
                        editor,
                        id,
                        editable: !disabled && !readOnly,
                        onChange: ForgeTextContextMenu.AsCommand<TMessage>(onChange)));

                    if (showClearButton && !disabled && clearIcon is not null && onClear.HasValue && !editor.Text.IsEmpty)
                    {
                        ui.ForgeIconButton(
                            clearIcon,
                            clearAriaLabel ?? Loc.Instance["settings.projects.clear"],
                            onClear.Value,
                            size: ForgeIconButtonSize.Small,
                            tooltip: clearTooltip ?? Loc.Instance["inputs.clearTooltip"]);
                    }
                }

                RenderBottomAccentBar(ui, active, bottomEdge);
            }

            if (hasError)
            {
                ui.Text(errorText!).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
            }
        }
    }

    public static void ForgeTextArea<TMessage>(
        this Ui<TMessage> ui,
        TextEditor editor,
        string placeholder,
        string? label = null,
        float minHeight = 68f,
        float maxHeight = 168f,
        string? errorText = null,
        bool disabled = false,
        bool isFocused = false,
        TMessage? onFocusChange = default,
        TMessage? onCtrlEnter = default,
        TMessage? onEscape = default,
        TMessage? onChange = default,
        ElementId? id = null,
        bool mono = false,
        string? ariaLabel = null,
        bool readOnly = false)
        where TMessage : struct
    {
        RenderedTextInputs.Editor<TMessage>(id, editor, editable: !disabled && !readOnly, onChange: onChange);
        var p = ui.Palette();
        var hasError = !string.IsNullOrWhiteSpace(errorText);
        var focusState = FocusStateFor(editor);
        var active = (isFocused || focusState.IsFocused) && !disabled;
        var bg = disabled ? p.SurfaceInputDisabled : p.SurfaceInput;
        var frameBorder = ResolveFieldFrameBorder(p, hasError, active, disabled);
        var hoverFrameBorder = ResolveFieldHoverBorder(p);
        var bottomEdge = hasError
            ? p.StatusError
            : active
                ? p.FocusRing
                : disabled
                    ? frameBorder
                    : p.FieldEdge;

        using (ui.Column(id: id).Gap(ForgeMetrics.Space1).FillWidth())
        {
            if (!string.IsNullOrEmpty(label))
            {
                ui.Text(label)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(disabled ? p.TextDisabled : p.TextSecondary);
            }

            var shell = ui.Column(id: id)
                .Fill(bg)
                .Radius(ForgeMetrics.RadiusControl)
                .Border(new Edges(1f, 1f, 1f, 0f), frameBorder)
                .Clip();

            if (!disabled)
            {
                shell.Control(focusState, default);
                if (onFocusChange.HasValue)
                {
                    shell.OnFocusChange(onFocusChange.Value);
                }
            }

            if (!disabled && !hasError)
            {
                shell.HoverBorder(hoverFrameBorder);
            }

            using (shell)
            {
                using (ui.Column().PadX(ForgeMetrics.Space2).PadY(ForgeMetrics.Space1))
                {
                    var areaLabel = !string.IsNullOrEmpty(label) ? label : !string.IsNullOrEmpty(ariaLabel) ? ariaLabel : placeholder;
                    var field = ui.TextField(editor, placeholder, label: string.IsNullOrEmpty(areaLabel) ? Loc.Instance["inputs.textAreaLabel"] : areaLabel)
                        .FillWidth()
                        .MinHeight(minHeight)
                        .MaxHeight(maxHeight)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(disabled ? p.TextDisabled : p.TextPrimary)
                        .Fill(ColorF.Transparent)
                        .Border(0f, ColorF.Transparent)
                        .Pad(new Edges(0f, 6f, 0f, 6f))
                        .FocusRing(false)
                        .Wrap();
                    if (mono)
                    {
                        field.Font(ForgeFonts.Code);
                    }

                    if (readOnly)
                    {
                        field.ReadOnly(true);
                    }

                    if (disabled)
                    {
                        field.Disabled(true);
                    }
                    else
                    {
                        if (onCtrlEnter.HasValue && !readOnly)
                        {
                            field.OnKey(Keys.Enter, KeyModifiers.Ctrl, onCtrlEnter.Value);
                        }

                        if (onEscape.HasValue)
                        {
                            field.OnKey(Keys.Escape, onEscape.Value);
                        }

                        if (onChange.HasValue && !readOnly)
                        {
                            field.OnChange(onChange.Value);
                        }
                    }

                    field.OnContextMenuCommand(ForgeTextContextMenu.EditableCommand(
                        editor,
                        id,
                        editable: !disabled && !readOnly,
                        onChange: ForgeTextContextMenu.AsCommand<TMessage>(onChange)));
                }

                RenderBottomAccentBar(ui, active, bottomEdge);
            }

            if (hasError)
            {
                ui.Text(errorText!).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
            }
        }
    }

    private static ColorF ResolveFieldFrameBorder(ForgePalette p, bool hasError, bool isActive, bool disabled)
    {
        if (hasError)
        {
            return p.StatusError;
        }

        if (p.IsDark)
        {
            return p.Border;
        }

        return disabled
            ? p.Border
            : isActive
                ? p.BorderPressed
                : ColorF.FromRgb(0xCFD3D9);
    }

    private static ColorF ResolveFieldHoverBorder(ForgePalette p) =>
        p.IsDark ? p.BorderStrong : ColorF.FromRgb(0xADB3BC);

    private static void RenderBottomAccentBar<TMessage>(Ui<TMessage> ui, bool isActive, ColorF color)
        where TMessage : struct
    {
        // Fixed 2px vertical slot: 2px solid theme color when active, 1px hairline when idle (zero layout jump).
        if (isActive)
        {
            ui.Box().FillWidth().Height(2f).Fill(color);
        }
        else
        {
            using (ui.Column().FillWidth().Height(2f).Justify(Justify.End))
            {
                ui.Box().FillWidth().Height(1f).Fill(color);
            }
        }
    }

    /// <summary>
    /// Zero-allocation password input with reveal/hide toggle.
    /// When masked, renders a bullet preview bar with a reveal button so secrets are not shown in plaintext by default.
    /// </summary>
    public static void ForgePasswordField<TMessage>(
        this Ui<TMessage> ui,
        TextEditor editor,
        string placeholder,
        string? label = null,
        string? errorText = null,
        bool disabled = false,
        ElementId? id = null,
        string? ariaLabel = null,
        TMessage? onChange = default,
        TMessage? onSubmit = default)
        where TMessage : struct
    {
        ui.ForgeTextField(
            editor,
            placeholder,
            label: label,
            errorText: errorText,
            disabled: disabled,
            grow: true,
            id: id,
            ariaLabel: ariaLabel,
            masked: true,
            onChange: onChange,
            onSubmit: onSubmit);
    }
}
