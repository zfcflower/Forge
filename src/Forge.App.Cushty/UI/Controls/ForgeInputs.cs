using System.Runtime.CompilerServices;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using CushtyUI.Text;

using Forge.App.Localization;

namespace Forge.UI.Cushty;

/// <summary>
/// Unified Forge form inputs matching <c>Tokens.axaml</c> and <c>FieldStyles.axaml</c>:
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
                }

                RenderBottomAccentBar(ui, active, bottomEdge);
            }

            if (hasError)
            {
                ui.Text(errorText!).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
            }
        }
    }

    public static void ForgeSelectTrigger<TMessage>(
        this Ui<TMessage> ui,
        string displayText,
        TMessage onClick,
        VectorPath chevronIcon,
        VectorPath? leadingIcon = null,
        string? label = null,
        bool isOpen = false,
        bool isFocused = false,
        TMessage? onFocusChange = default,
        bool disabled = false,
        float? minWidth = null,
        string? tooltip = null,
        ElementId? id = null,
        bool? usable = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var active = (isOpen || isFocused) && !disabled;
        var bg = disabled ? p.SurfaceInputDisabled : p.SurfaceInput;
        var frameBorder = ResolveFieldFrameBorder(p, hasError: false, active, disabled);
        var hoverFrameBorder = ResolveFieldHoverBorder(p);
        var bottomEdge = active ? p.FocusRing : disabled ? frameBorder : p.FieldEdge;

        using (ui.Column().Gap(ForgeMetrics.Space1))
        {
            if (!string.IsNullOrEmpty(label))
            {
                ui.Text(label)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(disabled ? p.TextDisabled : p.TextSecondary);
            }

            var trigger = ui.Column(id: id, role: Role.Button, label: string.IsNullOrEmpty(displayText) ? (string.IsNullOrEmpty(label) ? Loc.Instance["inputs.selectLabel"] : label) : displayText)
                .Fill(bg)
                .Radius(ForgeMetrics.RadiusControl)
                .Border(new Edges(1f, 1f, 1f, 0f), frameBorder)
                .Clip()
                .Focusable(!disabled)
                .FocusRing(false);

            if (minWidth.HasValue)
            {
                trigger.MinWidth(minWidth.Value);
            }

            if (disabled)
            {
                trigger.Disabled(true).Cursor(PointerCursor.Default);
            }
            else
            {
                if (onFocusChange.HasValue)
                {
                    trigger.OnFocusChange(onFocusChange.Value);
                }

                trigger.HoverBorder(hoverFrameBorder)
                    .Cursor(PointerCursor.Pointer)
                    .OnClick(onClick);
            }

            if (!string.IsNullOrEmpty(tooltip))
            {
                trigger.Tooltip(tooltip);
            }

            using (trigger)
            {
                using (ui.Row().MinHeight(ForgeMetrics.ComboMinHeight - 3f).PadX(ForgeMetrics.Space2).Gap(6f).ItemsCenter())
                {
                    if (usable.HasValue)
                    {
                        using (ui.Row().Width(10f).ItemsCenter())
                        {
                            if (usable.Value)
                            {
                                ui.Box().Size(7f).Radius(3.5f).Fill(p.StatusSuccess);
                            }
                        }
                    }

                    if (leadingIcon is not null)
                    {
                        ui.Icon(leadingIcon).Size(ForgeMetrics.IconGlyphSize).TextColor(disabled ? p.TextDisabled : active ? p.BrandAction : p.TextSecondary).Decorative();
                    }

                    ui.Text(displayText)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(disabled ? p.TextDisabled : p.TextPrimary)
                        .Ellipsis()
                        .Grow();

                    ui.Icon(chevronIcon)
                        .Size(ForgeMetrics.FontSizeSm)
                        .TextColor(disabled ? p.TextDisabled : active ? p.BrandAction : p.TextMuted)
                        .Decorative();
                }

                RenderBottomAccentBar(ui, active, bottomEdge);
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
    /// 1:1 mirror of Avalonia <c>SegmentPicker.axaml</c>:
    /// Pill capsule (<c>BrandTint</c> fill, 1px <c>BrandTintBorder</c>, 2px inset: 1px border plus 1px gap, 1px gap between segments),
    /// where the selected segment uses <c>BrandAction</c> fill + <c>TextOnBrand</c> ink (same font weight as unselected).
    /// </summary>
    public static void ForgeSegmentPicker<TMessage>(
        this Ui<TMessage> ui,
        IReadOnlyList<string> labels,
        int selectedIndex,
        Func<int, TMessage> onSelect,
        bool stretch = false,
        bool disabled = false,
        ElementId? id = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var capsule = ui.Row(id: id)
            .Pad(2f)
            .Gap(1f)
            .Radius(ForgeMetrics.RadiusPill)
            .Fill(p.BrandTint)
            .Border(1f, p.BrandTintBorder)
            .ItemsCenter();

        if (stretch)
        {
            capsule.FillWidth();
        }

        using (capsule)
        {
            for (var i = 0; i < labels.Count; i++)
            {
                var isSelected = i == selectedIndex;
                var seg = ui.Row(id: i, role: Role.Tab, label: labels[i])
                    .MinHeight(24f)
                    .PadX(stretch ? 6f : 14f)
                    .Radius(ForgeMetrics.RadiusPill)
                    .Fill(isSelected ? p.BrandAction : ColorF.Transparent)
                    .ItemsCenter()
                    .Justify(Justify.Center);

                if (stretch)
                {
                    seg.Grow().MinWidth(0f);
                }
                else
                {
                    seg.MinWidth(62f);
                }

                if (disabled)
                {
                    seg.Disabled(true).Cursor(PointerCursor.Default);
                }
                else
                {
                    seg.HoverFill(isSelected ? p.BrandAction : p.BrandTintHover)
                        .PressedFill(isSelected ? p.BrandAction : p.BrandTintHover)
                        .Cursor(PointerCursor.Pointer)
                        .Focusable(true)
                        .FocusRing(true)
                        .OnClick(onSelect(i));
                }

                using (seg)
                {
                    ui.Text(labels[i])
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(disabled
                            ? p.TextDisabled
                            : isSelected
                                ? p.TextOnBrand
                                : p.TextSecondary)
                        .Ellipsis();
                }
            }
        }
    }

    /// <summary>
    /// 1:1 mirror of Avalonia <c>ToggleSwitch.settings-switch</c>:
    /// 36×20 pill track with 14px circular thumb, zero per-frame allocations.
    /// </summary>
    public static void ForgeToggleSwitch<TMessage>(
        this Ui<TMessage> ui,
        bool isOn,
        TMessage onToggle,
        string label,
        bool disabled = false,
        ElementId? id = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var trackFill = disabled
            ? p.SurfaceSubtle
            : isOn
                ? p.BrandAction
                : p.SurfaceSubtle;
        var trackBorder = disabled
            ? p.Border
            : isOn
                ? p.BrandAction
                : p.BorderStrong;
        var thumbFill = disabled
            ? p.TextDisabled
            : isOn
                ? p.TextOnBrand
                : p.TextSecondary;

        var sw = ui.Row(id: id, role: Role.Checkbox, label: label)
            .Width(40f)
            .Height(20f)
            .PadX(3f)
            .Radius(10f)
            .Fill(trackFill)
            .Border(1f, trackBorder)
            .ItemsCenter()
            .Justify(isOn ? Justify.End : Justify.Start);

        if (disabled)
        {
            sw.Disabled(true).Cursor(PointerCursor.Default);
        }
        else
        {
            sw.HoverFill(isOn ? p.BrandInteractive : p.SurfaceHover)
                .Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .OnClick(onToggle);
        }

        using (sw)
        {
            ui.Box().Size(12f).Radius(6f).Fill(thumbFill);
        }
    }

    /// <summary>
    /// 1:1 ComboBox / Dropdown combining <see cref="ForgeSelectTrigger{TMessage}"/> with an anchored <c>ForgeFlyout</c> menu.
    /// </summary>
    public static void ForgeDropdown<TMessage>(
        this Ui<TMessage> ui,
        IReadOnlyList<string> options,
        int selectedIndex,
        bool isOpen,
        TMessage onToggleOpen,
        TMessage onDismiss,
        Func<int, TMessage> onSelect,
        VectorPath chevronIcon,
        VectorPath checkIcon,
        float minWidth = 180f,
        bool disabled = false,
        ElementId? id = null,
        string? tooltip = null,
        IReadOnlyList<bool>? usable = null)
        where TMessage : struct
    {
        var display = selectedIndex >= 0 && selectedIndex < options.Count ? options[selectedIndex] : string.Empty;
        var column = ui.Column(id: id);
        if (!string.IsNullOrEmpty(tooltip))
        {
            column.Tooltip(tooltip);
        }

        using (column)
        {
            ui.ForgeSelectTrigger(
                display,
                onToggleOpen,
                chevronIcon,
                isOpen: isOpen,
                disabled: disabled,
                minWidth: minWidth,
                usable: usable is not null && selectedIndex >= 0 && selectedIndex < usable.Count ? usable[selectedIndex] : null);

            if (isOpen && !disabled)
            {
                using (ui.ForgeFlyout(
                    onDismiss,
                    placement: PopupPlacement.Below,
                    minWidth: minWidth,
                    maxWidth: MathF.Max(minWidth + 80f, 280f),
                    maxHeight: ForgeMetrics.MenuMaxHeightCompact))
                {
                    for (var i = 0; i < options.Count; i++)
                    {
                        ui.ForgeMenuRow(
                            options[i],
                            onSelect(i),
                            isSelected: i == selectedIndex,
                            checkIcon: checkIcon,
                            id: i,
                            usable: usable is not null && i < usable.Count ? usable[i] : null);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Zero-allocation 1:1 mirror of Avalonia <c>RadioButton</c> with optional subtitle.
    /// </summary>
    public static void ForgeRadioOption<TMessage>(
        this Ui<TMessage> ui,
        string label,
        string? description,
        bool isSelected,
        TMessage onSelect,
        bool disabled = false,
        ElementId? id = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var row = ui.Row(id: id, role: Role.RadioButton, label: label)
            .FillWidth()
            .Pad(new Edges(8f, 6f, 8f, 6f))
            .Gap(8f)
            .Radius(ForgeMetrics.RadiusSm)
            .ItemsCenter();

        if (disabled)
        {
            row.Disabled(true).Cursor(PointerCursor.Default);
        }
        else
        {
            row.HoverFill(p.SurfaceHover)
                .Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .OnClick(onSelect);
        }

        using (row)
        {
            var ringBorder = disabled
                ? p.Border
                : isSelected
                    ? p.BrandAction
                    : p.BorderStrong;
            using (ui.Row()
                .Size(20f)
                .Radius(10f)
                .Fill(p.SurfaceInput)
                .Border(isSelected ? 2f : 1f, ringBorder)
                .ItemsCenter()
                .Justify(Justify.Center))
            {
                if (isSelected)
                {
                    ui.Box().Size(10f).Radius(5f).Fill(disabled ? p.TextDisabled : p.BrandAction);
                }
            }

            using (ui.Column().Grow().MinWidth(0f).Gap(1f))
            {
                ui.Text(label)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .UiBold(isSelected)
                    .TextColor(disabled ? p.TextDisabled : p.TextPrimary);

                if (!string.IsNullOrEmpty(description))
                {
                    ui.Text(description)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Wrap();
                }
            }
        }
    }

    /// <summary>
    /// Inline radio button matching the old horizontal <c>RadioButton</c> groups (no full-width row fill).
    /// </summary>
    public static void ForgeRadioButton<TMessage>(
        this Ui<TMessage> ui,
        string label,
        bool isSelected,
        TMessage onSelect,
        bool disabled = false,
        ElementId? id = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var row = ui.Row(id: id, role: Role.RadioButton, label: label)
            .MinHeight(24f)
            .PadX(2f)
            .Gap(6f)
            .Radius(ForgeMetrics.RadiusSm)
            .ItemsCenter();

        if (disabled)
        {
            row.Disabled(true).Cursor(PointerCursor.Default);
        }
        else
        {
            row.Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .OnClick(onSelect);
        }

        using (row)
        {
            var ringBorder = disabled
                ? p.Border
                : isSelected
                    ? p.BrandAction
                    : p.BorderStrong;
            using (ui.Row()
                .Size(20f)
                .Radius(10f)
                .Fill(p.SurfaceInput)
                .Border(isSelected ? 2f : 1f, ringBorder)
                .ItemsCenter()
                .Justify(Justify.Center))
            {
                if (isSelected)
                {
                    ui.Box().Size(10f).Radius(5f).Fill(disabled ? p.TextDisabled : p.BrandAction);
                }
            }

            ui.Text(label)
                .FontSize(ForgeMetrics.FontSizeBase)
                .TextColor(disabled ? p.TextDisabled : p.TextPrimary);
        }
    }

    /// <summary>
    /// Zero-allocation 1:1 mirror of Avalonia <c>CheckBox</c>.
    /// </summary>
    public static void ForgeCheckbox<TMessage>(
        this Ui<TMessage> ui,
        string label,
        bool isChecked,
        TMessage onToggle,
        VectorPath checkIcon,
        bool disabled = false,
        ElementId? id = null,
        string? accessibleName = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var row = ui.Row(id: id, role: Role.Checkbox, label: string.IsNullOrEmpty(accessibleName) ? label : accessibleName)
            .Pad(new Edges(4f, 4f, 6f, 4f))
            .Gap(8f)
            .Radius(ForgeMetrics.RadiusSm)
            .ItemsCenter();

        if (disabled)
        {
            row.Disabled(true).Cursor(PointerCursor.Default);
        }
        else
        {
            row.HoverFill(p.SurfaceHover)
                .Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .OnClick(onToggle);
        }

        using (row)
        {
            var boxFill = disabled
                ? p.SurfaceSubtle
                : isChecked
                    ? p.BrandAction
                    : p.SurfaceInput;
            var boxBorder = disabled
                ? p.Border
                : isChecked
                    ? p.BrandAction
                    : p.BorderStrong;
            using (ui.Row()
                .Size(20f)
                .Radius(4f)
                .Fill(boxFill)
                .Border(1f, boxBorder)
                .ItemsCenter()
                .Justify(Justify.Center))
            {
                if (isChecked)
                {
                    ui.Icon(checkIcon).Size(12f).TextColor(disabled ? p.TextDisabled : p.TextOnBrand).Decorative();
                }
            }

            if (label.Length > 0)
            {
                ui.Text(label)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(disabled ? p.TextDisabled : p.TextPrimary);
            }
        }
    }

    /// <summary>
    /// Zero-allocation password input with reveal/hide toggle matching Avalonia <c>TextBox.secret</c>.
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

    /// <summary>
    /// Zero-allocation selectable or removable pill chip matching Avalonia <c>TagField</c> / collection chips.
    /// </summary>
    public static void ForgeChipToggle<TMessage>(
        this Ui<TMessage> ui,
        string label,
        bool isActive,
        TMessage onClick,
        bool disabled = false,
        ElementId? id = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var chip = ui.Row(id: id, role: Role.Checkbox, label: label)
            .MinHeight(24f)
            .PadX(8f)
            .Radius(ForgeMetrics.RadiusButton)
            .Fill(isActive ? p.BrandTint : p.CardBg)
            .Border(1f, isActive ? p.BrandInteractive : p.Border)
            .ItemsCenter();

        if (disabled)
        {
            chip.Disabled(true).Opacity(0.45f).Cursor(PointerCursor.Default);
        }
        else
        {
            chip.HoverFill(isActive ? p.BrandTintHover : p.SurfaceHover)
                .PressedFill(isActive ? p.BrandTintHover : p.IconButtonHover)
                .HoverBorder(1f, isActive ? p.BrandInteractive : p.Border)
                .Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .OnClick(onClick);
        }

        using (chip)
        {
            ui.Text(label)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(isActive ? p.BrandAction : p.TextPrimary);
        }
    }
}
