using System.Collections.Concurrent;
using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.Localization;
using Forge.App.UI.Theme;
using Forge.Core.Prompts.Templates;

namespace Forge.App.UI.Controls;

/// <summary>
/// Active flyout popup anchored to the Forge Composer.
/// </summary>
public enum ForgeComposerPopupKind
{
    None,
    ModelPicker,
    ModePicker,
    AtMention,
    SlashCommand,
    UsageSummary,
    PromptHistory,
}

/// <summary>
/// Removable context/file attachment chip (or thumbnail) displayed above the composer input.
/// </summary>
public readonly record struct ForgeComposerAttachment(
    string Id,
    string Name,
    string KindHint,
    VectorPath Icon,
    bool IsImage = false,
    ImageSource? Thumbnail = null,
    string? Caption = null,
    string? Tooltip = null,
    Forge.Abstractions.ContentBlock? Block = null,
    string? MediaType = null,
    string? SourcePath = null,
    long Bytes = 0);

/// <summary>
/// One waiting queued/interjected message chip displayed in the strip above the input.
/// </summary>
public sealed class ForgeComposerQueuedChip
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required string Preview { get; init; }
    public required string Tooltip { get; init; }
    public bool IsInterjection { get; init; }
    public bool CanWithdraw { get; init; }
    public IReadOnlyList<ForgeComposerAttachment>? Attachments { get; init; }
}

/// <summary>
/// One selectable suggestion in the <c>@</c> mention or <c>/</c> slash command flyout.
/// </summary>
public readonly record struct ForgeComposerSuggestion(
    string Id,
    string Label,
    string? Detail = null,
    string? Badge = null,
    bool IsAvailable = true,
    string? UnavailableReason = null);

/// <summary>
/// Immutable option descriptor for the Model/Effort, Orchestration Mode, or Usage pickers.
/// </summary>
public readonly record struct ForgeComposerOption(
    string Id,
    string Label,
    string? Meta = null,
    string? Group = null,
    bool IsPinned = false);

public enum ForgeComposerModelRowKind
{
    Section,
    Group,
    Model,
}

/// <summary>One prebuilt row of the model picker (pinned caption, provider band, or model).</summary>
public readonly record struct ForgeComposerModelRow(
    ForgeComposerModelRowKind Kind,
    string Key,
    string Label,
    string? Meta,
    int ModelIndex,
    bool IsSelected,
    bool IsPinned,
    bool IsExpanded,
    int Count)
{
    public string SeparatorKey { get; init; } = string.Empty;
}

/// <summary>
/// One distinct user turn entry in the current session's searchable message history flyout.
/// </summary>
public readonly record struct ForgeComposerHistoryEntry(
    string Id,
    string UserText,
    string ReplyPreview,
    string TimestampLabel,
    int MessageIndex,
    string? FullUserText = null);

/// <summary>
/// Cached/static message factories for <see cref="ForgeComposer"/> (zero per-frame closure allocations).
/// </summary>
public readonly record struct ForgeComposerCallbacks<TMessage>(
    TMessage OnFocusChange,
    TMessage OnTextChanged,
    TMessage OnSend,
    TMessage OnStop,
    TMessage OnAttachClick,
    TMessage OnHistoryClick,
    TMessage OnResourcesClick,
    TMessage OnToggleSubAgents,
    TMessage OnToggleModelPicker,
    TMessage OnToggleModePicker,
    TMessage OnDismissPopup,
    Func<int, TMessage> OnRemoveAttachment,
    Func<int, TMessage> OnSelectModel,
    Func<int, TMessage> OnSelectEffort,
    Func<int, TMessage> OnSelectMode,
    Func<int, TMessage> OnSelectSuggestion,
    TMessage? OnToggleUsageSummary = default,
    TMessage? OnCompactContext = default,
    TMessage? OnRefreshModels = default,
    Func<int, TMessage>? OnCopyModelId = null,
    Func<int, TMessage>? OnSelectPromptHistory = null,
    TMessage? OnQueueSend = default,
    TMessage? OnSteerSend = default,
    Func<int, TMessage>? OnTogglePinModel = null,
    Func<string, TMessage>? OnToggleProviderGroup = null,
    Func<int, TMessage>? OnSaveHistoryAsInstruction = null,
    Func<int, TMessage>? OnLocateHistoryMessage = null,
    Func<int, TMessage>? OnOpenAttachment = null,
    Func<int, TMessage>? OnWithdrawQueued = null,
    TMessage? OnDismissAttachmentError = null,
    TMessage? OnStepSlot = default,
    Func<int, TMessage>? OnOpenQueuedAttachment = null,
    TMessage? OnEditorEscape = default,
    TMessage? OnSuggestionMoveDown = default,
    TMessage? OnSuggestionMoveUp = default,
    TMessage? OnSuggestionAccept = default,
    TMessage? OnSlotNext = default,
    TMessage? OnSlotPrev = default,
    TMessage? OnListContinue = default,
    TMessage? OnPaste = default,
    TMessage? OnFileDrop = default,
    TMessage? OnModelSearchChanged = default,
    TMessage? OnHistorySearchChanged = default,
    TMessage? OnOpenContextMenu = default,
    TMessage? OnDismissContextMenu = default,
    TMessage? OnCut = default,
    TMessage? OnCopy = default) where TMessage : struct;

/// <summary>
/// State snapshot passed to <see cref="ForgeComposer.RenderForgeComposer{TMessage}"/>.
/// Composer layout matching the workbench session view.
/// </summary>
public readonly record struct ForgeComposerModel(
    ElementId ShellId,
    ElementId EditorId,
    ForgeComposerDocument Editor,
    string Placeholder,
    bool IsFocused,
    bool IsRunning,
    string ResourcesLabel,
    string SubAgentLabel,
    int RunningSubAgentCount,
    bool IsSubAgentsOpen,
    string SelectedModelLabel,
    int SelectedModelIndex,
    string SelectedEffortLabel,
    int SelectedEffortIndex,
    string SelectedModeLabel,
    int SelectedModeIndex,
    string ContextUsageLabel,
    float ContextUsageRatio,
    ForgeComposerPopupKind ActivePopup,
    IReadOnlyList<ForgeComposerAttachment> Attachments,
    IReadOnlyList<ForgeComposerOption> Models,
    IReadOnlyList<ForgeComposerOption> Efforts,
    IReadOnlyList<ForgeComposerOption> Modes,
    IReadOnlyList<ForgeComposerSuggestion> Suggestions,
    string CacheTtlLabel = "",
    string SessionUsageLabel = "",
    IReadOnlyList<ForgeComposerOption>? UsageDetailRows = null,
    TextEditor? ModelSearchEditor = null,
    IReadOnlyList<string>? PromptHistoryItems = null,
    bool IsResourcesOpen = false,
    bool HasMcpFailure = false,
    int RunningAutomationCount = 0,
    bool HasStalePrompts = false,
    bool HasSessionUsage = false,
    TextEditor? HistorySearchEditor = null,
    IReadOnlyList<ForgeComposerHistoryEntry>? HistoryEntries = null,
    IReadOnlyList<ForgeComposerModelRow>? ModelRows = null,
    IReadOnlyList<ForgeComposerQueuedChip>? QueuedChips = null,
    bool QueuePaused = false,
    bool ShowsSubAgentToggle = true,
    bool CanStop = false,
    string SubAgentCountText = "",
    string SubAgentAccessibleName = "",
    string? ResourcesTooltip = null,
    string? SubAgentTooltip = null,
    string CacheTtlTooltip = "",
    bool HasQuota = false,
    string QuotaLabel = "",
    bool IsQuotaWarning = false,
    bool IsQuotaRejected = false,
    string QuotaTooltip = "",
    ForgeContextLevel ContextLevel = ForgeContextLevel.Normal,
    string ContextTooltip = "",
    string UsageTooltip = "",
    string? UsageSummaryTitle = null,
    string? UsageSummaryHint = null,
    bool IsUsageSummaryEmpty = false,
    string? UsageSummaryEmptyText = null,
    int SelectedSuggestionIndex = -1,
    string SlotHintText = "",
    bool HasSlotSession = false,
    string PickedMentionHint = "",
    bool HasPickedMentions = false,
    bool AttachmentsBlocked = false,
    string AttachmentsBlockedHint = "",
    string? AttachmentError = null,
    bool AcceptsImages = true,
    string ImageGateHint = "",
    bool HasModel = true,
    string ModelStatus = "",
    RectF PopupAnchor = default,
    ControlState? EditorControl = null,
    IReadOnlyList<TemplateSlotSegment>? SlotSegments = null,
    bool IsContextMenuOpen = false,
    bool CanPaste = false);

/// <summary>
/// Unified Forge Composer control matching the workbench session view:
/// - Shared 10px rounded 1px outline (idle <c>Border</c>, focused <c>FocusRing</c>) — NO 2px bottom bar.
/// - Top <c>InstrumentStrip</c> (<c>SidebarBg</c>) with Resources modal button, Background Tasks dock toggle,
///   session usage readout + flyout, and 4x supersampled anti-aliased 5-parallelogram context gauge.
/// - Bottom <c>ComposerBody</c> (<c>CardBg</c>) with attachments, multiline <c>TextField</c> (with scrollbar),
///   left pickers (grouped Model+Effort, Orchestration Mode), and right actions (Attach, Session History, Send/Stop).
/// </summary>
public static class ForgeComposer
{
    // Instrument readings row: five 13x8 parallelograms, 2px apart (73x8 total).
    internal const float GaugeLogicalWidth = 73f;
    internal const float GaugeLogicalHeight = 8f;
    private const int GaugeDensity = 4;
    private const int GaugePixelWidth = 73 * GaugeDensity;
    private const int GaugePixelHeight = 8 * GaugeDensity;
    private const float GaugeSegmentStride = 15f;

    private readonly record struct GaugeCacheKey(int FilledBlocks, uint FillRgba, uint OutlineRgba);
    private static readonly ConcurrentDictionary<GaugeCacheKey, ImageSource> ContextGaugeCache = new();

    internal static void ClearContextGaugeCache()
    {
        foreach (var kv in ContextGaugeCache)
        {
            if (ContextGaugeCache.TryRemove(kv.Key, out var image))
            {
                image.Dispose();
            }
        }
    }

    private static string? _cachedAttachTooltipPrefix;
    private static string? _cachedAttachTooltipHint;
    private static string? _cachedAttachTooltipValue;

    private static string GetAttachTooltip(bool acceptsImages, string? imageGateHint)
    {
        if (acceptsImages || string.IsNullOrEmpty(imageGateHint))
        {
            return Loc.Instance["session.attachments.attach.tooltip"];
        }

        var prefix = Loc.Instance["composer.attachTooltip"];
        var cached = Volatile.Read(ref _cachedAttachTooltipValue);
        if (cached is not null
            && ReferenceEquals(Volatile.Read(ref _cachedAttachTooltipPrefix), prefix)
            && ReferenceEquals(Volatile.Read(ref _cachedAttachTooltipHint), imageGateHint))
        {
            return cached;
        }

        var combined = prefix + imageGateHint;
        Volatile.Write(ref _cachedAttachTooltipPrefix, prefix);
        Volatile.Write(ref _cachedAttachTooltipHint, imageGateHint);
        Volatile.Write(ref _cachedAttachTooltipValue, combined);
        return combined;
    }

    public static void RenderForgeComposer<TMessage>(
        this Ui<TMessage> ui,
        in ForgeComposerModel model,
        in ForgeComposerCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        var p = ui.Palette();
        var outlineColor = model.IsFocused ? p.FocusRing : p.Border;

        var composerRoot = ui.Column()
            .FillWidth()
            .Pad(new Edges(ForgeMetrics.ChatComposerMargin, ForgeMetrics.ChatComposerMargin, ForgeMetrics.ChatComposerMargin, ForgeMetrics.ChatComposerMargin))
            .Fill(p.CardBg);
        if (callbacks.OnFileDrop.HasValue)
        {
            composerRoot.OnFileDrop(callbacks.OnFileDrop.Value);
        }

        if (callbacks.OnPaste.HasValue)
        {
            composerRoot.OnKey(Keys.V, KeyModifiers.Ctrl, callbacks.OnPaste.Value);
        }

        using (composerRoot)
        {
            using (ui.Column(id: model.ShellId)
                .FillWidth()
                .Gap(0f)
                .OnFocusChange(callbacks.OnFocusChange))
            {
                // Layer A: Top-only 10px rounded InstrumentStrip backdrop extending 10px behind ComposerBody
                using (ui.Column()
                    .Absolute(0f, 0f)
                    .FillWidth()
                    .Height(44f)
                    .Clip())
                {
                    ui.Box()
                        .FillWidth()
                        .Height(54f)
                        .Fill(p.SidebarBg)
                        .Radius(10f)
                        .Border(new Edges(1f, 1f, 1f, 0f), outlineColor);
                }

                // Live @ mention or / slash command flyout anchored cleanly above the composer
                if (model.ActivePopup is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand)
                {
                    var isMention = model.ActivePopup == ForgeComposerPopupKind.AtMention;
                    using (ui.ForgeFlyout(
                        callbacks.OnDismissPopup,
                        placement: PopupPlacement.Above,
                        minWidth: 320f,
                        maxWidth: 560f,
                        maxHeight: ForgeMetrics.MenuMaxHeight,
                        id: isMention ? "composer_mention_flyout" : "composer_slash_flyout",
                        passThrough: true))
                    {
                        for (var i = 0; i < model.Suggestions.Count; i++)
                        {
                            var sug = model.Suggestions[i];
                            var selected = i == model.SelectedSuggestionIndex;
                            var available = sug.IsAvailable;
                            var row = ui.Row(id: sug.Id, role: Role.MenuItem, label: sug.Label)
                                .FillWidth()
                                .MinHeight(ForgeMetrics.MenuRowMinHeight)
                                .Pad(new Edges(8f, 3f, 8f, 3f))
                                .Gap(10f)
                                .Radius(ForgeMetrics.RadiusSm)
                                .Fill(selected ? p.SurfaceSelected : ColorF.Transparent)
                                .KeepsFocus()
                                .ItemsCenter();
                            if (available)
                            {
                                row.HoverFill(selected ? p.SurfaceSelectedStrong : p.SurfaceHover)
                                    .PressedFill(p.IconButtonHover)
                                    .Cursor(PointerCursor.Pointer)
                                    .OnClick(callbacks.OnSelectSuggestion(i));
                            }
                            else
                            {
                                row.Opacity(0.45f)
                                    .Cursor(PointerCursor.Default)
                                    .Tooltip(string.IsNullOrEmpty(sug.UnavailableReason) ? null : sug.UnavailableReason);
                            }

                            using (row)
                            {
                                ui.Text(sug.Label)
                                    .FontSize(ForgeMetrics.FontSizeBase)
                                    .TextColor(available ? p.TextPrimary : p.TextDisabled);
                                if (!string.IsNullOrEmpty(sug.Detail))
                                {
                                    ui.Text(sug.Detail)
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.TextMuted)
                                        .Ellipsis()
                                        .Grow();
                                }
                                else
                                {
                                    ui.Spacer();
                                }

                                if (!string.IsNullOrEmpty(sug.Badge))
                                {
                                    using (ui.Row()
                                        .Pad(new Edges(5f, 1f, 5f, 1f))
                                        .Radius(ForgeMetrics.RadiusSm)
                                        .Fill(p.SurfaceSubtle)
                                        .ItemsCenter())
                                    {
                                        ui.Text(sug.Badge)
                                            .FontSize(10f)
                                            .TextColor(p.TextMuted);
                                    }
                                }
                            }
                        }
                    }
                }

                // Layer B: Top 34px visible Instrument Strip content
                using (ui.Row()
                    .FillWidth()
                    .Height(34f)
                    .PadX(11f)
                    .Gap(8f)
                    .ItemsCenter())
                {
                    // Resources chip -> opens ResourceInspector modal dialog (no flyout)
                    var resOpen = model.IsResourcesOpen;
                    using (ui.Row(id: "composer_strip_resources", role: Role.Button, label: model.ResourcesLabel)
                        .Height(24f)
                        .MinHeight(24f)
                        .PadX(7f)
                        .Gap(5f)
                        .Radius(ForgeMetrics.RadiusSm)
                        .Fill(resOpen ? p.SurfaceSelected : ColorF.Transparent)
                        .HoverFill(p.IconButtonHover)
                        .Cursor(PointerCursor.Pointer)
                        .Focusable(true)
                        .FocusRing(true)
                        .ItemsCenter()
                        .OnClick(callbacks.OnResourcesClick)
                        .Tooltip(model.ResourcesTooltip ?? Loc.Instance["resources.button.tooltip"]))
                    {
                        ui.Icon(ForgeIcons.Layers).Size(14f).TextColor(resOpen ? p.BrandAction : p.TextMuted).Decorative();
                        ui.Text(model.ResourcesLabel).FontSize(ForgeMetrics.FontSizeSm).TextColor(resOpen ? p.BrandAction : p.TextMuted);

                        // Status dot priority matching SessionInstrumentsViewModel: Red (MCP failure) > Green + count (running automation) > Amber (stale prompts)
                        if (model.HasMcpFailure)
                        {
                            ui.Box().Size(7f).Radius(4f).Fill(p.StatusError);
                        }

                        if (model.RunningAutomationCount > 0)
                        {
                            ui.Box().Size(7f).Radius(4f).Fill(p.StatusSuccess);
                            ui.Text(FormatSmallCount(model.RunningAutomationCount))
                                .FontSize(ForgeMetrics.FontSizeSm)
                                .TextColor(resOpen ? p.BrandAction : p.TextMuted);
                        }
                        else if (!model.HasMcpFailure && model.HasStalePrompts)
                        {
                            ui.Box().Size(7f).Radius(4f).Fill(p.StatusWarning);
                        }
                    }

                    // Background Jobs / Tasks chip -> toggles bottom dock panel open/close (no flyout)
                    if (model.ShowsSubAgentToggle)
                    {
                        var jobsOpen = model.IsSubAgentsOpen;
                        var subAgentAccessibleName = string.IsNullOrEmpty(model.SubAgentAccessibleName)
                            ? model.SubAgentLabel
                            : model.SubAgentAccessibleName;
                        var subAgentCountText = string.IsNullOrEmpty(model.SubAgentCountText)
                            ? FormatSmallCount(model.RunningSubAgentCount)
                            : model.SubAgentCountText;
                        using (ui.Row(id: "composer_strip_subagents", role: Role.Button, label: subAgentAccessibleName)
                            .Height(24f)
                            .MinHeight(24f)
                            .PadX(7f)
                            .Gap(5f)
                            .Radius(ForgeMetrics.RadiusSm)
                            .Fill(jobsOpen ? p.SurfaceSelected : ColorF.Transparent)
                            .HoverFill(p.IconButtonHover)
                            .Cursor(PointerCursor.Pointer)
                            .Focusable(true)
                            .FocusRing(true)
                            .ItemsCenter()
                            .OnClick(callbacks.OnToggleSubAgents)
                            .Tooltip(model.SubAgentTooltip ?? Loc.Instance["subagent.toggleTooltip"]))
                        {
                            ui.Icon(ForgeIcons.Sparkle)
                                .Size(14f)
                                .TextColor(jobsOpen ? p.BrandAction : p.TextMuted)
                                .Decorative();
                            ui.Text(model.SubAgentLabel)
                                .FontSize(ForgeMetrics.FontSizeSm)
                                .TextColor(jobsOpen ? p.BrandAction : p.TextMuted);

                            if (model.RunningSubAgentCount > 0)
                            {
                                using (ui.Row()
                                    .MinWidth(16f)
                                    .Height(16f)
                                    .PadX(4f)
                                    .Radius(8f)
                                    .Fill(p.BrandAction)
                                    .ItemsCenter()
                                    .Justify(Justify.Center))
                                {
                                    ui.Text(subAgentCountText)
                                        .FontSize(10f)
                                        .TextColor(p.TextOnBrand);
                                }
                            }
                        }
                    }

                    ui.Spacer();

                    // Right-aligned 1:1 InstrumentReadingsView: Quota + Cache TTL + Session Usage + 5-segment Context Gauge
                    if (model.HasQuota && !string.IsNullOrEmpty(model.QuotaLabel))
                    {
                        var quotaColor = model.IsQuotaRejected
                            ? p.StatusError
                            : model.IsQuotaWarning
                                ? p.StatusWarning
                                : p.TextMuted;
                        ui.Text(model.QuotaLabel)
                            .FontSize(10f)
                            .TextColor(quotaColor)
                            .Tooltip(string.IsNullOrEmpty(model.QuotaTooltip) ? null : model.QuotaTooltip);
                    }

                    if (!string.IsNullOrEmpty(model.CacheTtlLabel))
                    {
                        ui.Text(model.CacheTtlLabel)
                            .FontSize(10f)
                            .TextColor(p.TextMuted)
                            .Tooltip(string.IsNullOrEmpty(model.CacheTtlTooltip) ? null : model.CacheTtlTooltip);
                    }

                    // Always render session usage chip (even at 0) matching Forge.App InstrumentReadingsView
                    var usageChipLabel = string.IsNullOrEmpty(model.SessionUsageLabel)
                        ? "↑0 ↓0 · RC 0.0%"
                        : model.SessionUsageLabel;
                    using (ui.Row(id: "composer_usage_anchor"))
                    {
                        var usageOpen = model.ActivePopup == ForgeComposerPopupKind.UsageSummary;
                        var usageSummaryTitle = model.UsageSummaryTitle ?? Loc.Instance["usage.summary.title"];
                        var usageSummaryHint = model.UsageSummaryHint ?? Loc.Instance["usage.summary.hint"];
                        var usageSummaryEmptyText = model.UsageSummaryEmptyText ?? Loc.Instance["usage.summary.empty"];
                        var usageChip = ui.Row(id: "composer_usage_chip", role: Role.Button, label: usageSummaryTitle)
                            .Height(24f)
                            .MinHeight(24f)
                            .PadX(7f)
                            .Gap(5f)
                            .Radius(ForgeMetrics.RadiusSm)
                            .Fill(ColorF.Transparent)
                            .HoverFill(p.IconButtonHover)
                            .Cursor(PointerCursor.Pointer)
                            .Focusable(true)
                            .FocusRing(true)
                            .ItemsCenter()
                            .Tooltip(string.IsNullOrEmpty(model.UsageTooltip) ? Loc.Instance["composer.usageTooltip"] : model.UsageTooltip);
                        if (callbacks.OnToggleUsageSummary.HasValue)
                        {
                            usageChip.OnClick(callbacks.OnToggleUsageSummary.Value);
                        }

                        using (usageChip)
                        {
                            ui.Icon(ForgeIcons.Layers).Size(13f).TextColor(p.TextMuted).Decorative();
                            ui.Text(usageChipLabel)
                                .FontSize(ForgeMetrics.FontSizeSm)
                                .TextColor(p.TextMuted);
                            ui.Icon(ForgeIcons.ChevronDown).Size(11f).TextColor(p.TextMuted).Decorative();
                        }

                        if (usageOpen)
                        {
                            using (ui.ForgeFlyout(
                                callbacks.OnDismissPopup,
                                placement: PopupPlacement.BelowEnd,
                                minWidth: 248f,
                                maxWidth: 328f,
                                maxHeight: 420f,
                                scrollableItems: false,
                                id: "composer_usage_flyout",
                                anchorBounds: model.PopupAnchor))
                            {
                                using (ui.Column().FillWidth().Pad(8f).Gap(6f))
                                {
                                    ui.Text(usageSummaryTitle).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary);
                                    if (model.IsUsageSummaryEmpty)
                                    {
                                        ui.Text(usageSummaryEmptyText)
                                            .FontSize(10f)
                                            .TextColor(p.TextMuted)
                                            .Wrap();
                                    }

                                    if (model.UsageDetailRows is { Count: > 0 })
                                    {
                                        for (var i = 0; i < model.UsageDetailRows.Count; i++)
                                        {
                                            var row = model.UsageDetailRows[i];
                                            using (ui.Row(id: row.Id).FillWidth().Pad(new Edges(0f, 1f, 0f, 1f)).Gap(10f).ItemsCenter())
                                            {
                                                ui.Text(row.Label).FontSize(10f).TextColor(p.TextSecondary).Grow();
                                                ui.Text(row.Meta ?? string.Empty).Font(ForgeFonts.Code).FontSize(10f).TextColor(p.TextPrimary);
                                            }
                                        }
                                    }

                                    ui.Text(usageSummaryHint)
                                        .FontSize(10f)
                                        .TextColor(p.TextMuted)
                                        .Wrap()
                                        .Pad(new Edges(0f, 4f, 0f, 0f));
                                }
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(model.ContextUsageLabel))
                    {
                        var clamped = Math.Clamp(model.ContextUsageRatio, 0f, 1f);
                        var filledBlocks = Math.Clamp((int)MathF.Round(clamped * 5f, MidpointRounding.AwayFromZero), 0, 5);
                        var levelColor = model.ContextLevel switch
                        {
                            ForgeContextLevel.Over => p.StatusError,
                            ForgeContextLevel.Warning => p.StatusWarning,
                            _ => p.BrandAction,
                        };
                        var outlineGaugeColor = model.ContextLevel == ForgeContextLevel.Normal
                            ? p.BrandInteractive
                            : levelColor;
                        var labelColor = model.ContextLevel switch
                        {
                            ForgeContextLevel.Over => p.StatusError,
                            ForgeContextLevel.Warning => p.StatusWarning,
                            _ => p.TextMuted,
                        };
                        var gaugeTip = string.IsNullOrEmpty(model.ContextTooltip)
                            ? Loc.Instance["session.strip.context.compactHint"]
                            : model.ContextTooltip;

                        var gaugeBtn = ui.Row(id: "composer_context_gauge", role: Role.Button, label: Loc.Instance["compaction.command.description"])
                            .Height(24f)
                            .MinHeight(24f)
                            .Pad(new Edges(4f, 0f, 4f, 0f))
                            .Gap(8f)
                            .Radius(ForgeMetrics.RadiusSm)
                            .Fill(ColorF.Transparent)
                            .HoverFill(p.IconButtonHover)
                            .Cursor(PointerCursor.Pointer)
                            .Focusable(true)
                            .FocusRing(true)
                            .ItemsCenter()
                            .Tooltip(gaugeTip);
                        if (callbacks.OnCompactContext.HasValue)
                        {
                            gaugeBtn.OnClick(callbacks.OnCompactContext.Value);
                        }

                        using (gaugeBtn)
                        {
                            var gaugeImg = GetContextGaugeImage(filledBlocks, levelColor, outlineGaugeColor);
                            ui.Image(gaugeImg)
                                .Size(GaugeLogicalWidth, GaugeLogicalHeight)
                                .Decorative();

                            ui.Text(model.ContextUsageLabel)
                                .FontSize(10f)
                                .TextColor(labelColor);
                        }
                    }
                }

                // Layer C: Bottom Composer Body with ALL FOUR 10px rounded corners + full 1px border
                using (ui.Column()
                    .FillWidth()
                    .Radius(10f)
                    .Fill(p.CardBg)
                    .Border(1f, outlineColor)
                    .Clip())
                {
                    // Waiting queued/interjected messages strip (hugs the card's top edge).
                    if (model.QueuedChips is { Count: > 0 } || model.QueuePaused)
                    {
                        using (ui.Column().FillWidth().Pad(new Edges(8f, 2f, 8f, 0f)).Gap(2f))
                        {
                            if (model.QueuedChips is { Count: > 0 } queuedChips)
                            {
                                var queuedAttachmentCursor = 0;
                                using (ui.Row().FillWidth().Gap(4f).WrapItems().ItemsCenter())
                                {
                                    for (var i = 0; i < queuedChips.Count; i++)
                                    {
                                        var chip = queuedChips[i];
                                        using (ui.Row(id: chip.Id)
                                            .MinHeight(24f)
                                            .Pad(new Edges(7f, 2f, chip.IsInterjection ? 7f : 3f, 2f))
                                            .Gap(6f)
                                            .Radius(ForgeMetrics.RadiusSm)
                                            .Fill(chip.IsInterjection ? p.BrandTint : p.SurfaceSubtle)
                                            .Border(1f, p.Border)
                                            .ItemsCenter()
                                            .Tooltip(chip.Tooltip))
                                        {
                                            ui.Text(chip.Label)
                                                .FontSize(10f)
                                                .TextColor(p.TextMuted);

                                            if (chip.Attachments is { Count: > 0 } chipAttachments)
                                            {
                                                for (var a = 0; a < chipAttachments.Count; a++)
                                                {
                                                    var att = chipAttachments[a];
                                                    var flatIndex = queuedAttachmentCursor++;
                                                    if (att.IsImage)
                                                    {
                                                        var imageTile = ui.Row(id: att.Id, role: Role.Button, label: Loc.Instance["session.attachments.openImage"])
                                                            .Size(18f)
                                                            .Radius(3f)
                                                            .Fill(p.SurfaceSubtle)
                                                            .Border(1f, p.Border)
                                                            .Clip()
                                                            .ItemsCenter()
                                                            .Justify(Justify.Center)
                                                            .Tooltip(string.IsNullOrEmpty(att.Caption) ? att.Name : att.Caption);
                                                        if (callbacks.OnOpenQueuedAttachment is not null)
                                                        {
                                                            imageTile.Cursor(PointerCursor.Pointer).OnClick(callbacks.OnOpenQueuedAttachment(flatIndex));
                                                        }

                                                        using (imageTile)
                                                        {
                                                            if (att.Thumbnail is not null)
                                                            {
                                                                ui.Image(att.Thumbnail)
                                                                    .Size(18f, 18f)
                                                                    .Fit(ImageFit.Cover)
                                                                    .Radius(3f)
                                                                    .Border(1f, p.Border)
                                                                    .Decorative();
                                                            }
                                                            else
                                                            {
                                                                ui.Icon(att.Icon).Size(10f).TextColor(p.TextSecondary).Decorative();
                                                            }
                                                        }
                                                    }
                                                    else
                                                    {
                                                        var fileTile = ui.Row(id: att.Id, role: Role.Button, label: Loc.Instance["session.attachments.open"])
                                                            .Height(18f)
                                                            .Pad(new Edges(3f, 0f, 3f, 0f))
                                                            .Gap(3f)
                                                            .Radius(3f)
                                                            .Fill(p.CardBg)
                                                            .Border(1f, p.Border)
                                                            .ItemsCenter()
                                                            .Tooltip(att.Name);
                                                        if (callbacks.OnOpenQueuedAttachment is not null)
                                                        {
                                                            fileTile.Cursor(PointerCursor.Pointer).OnClick(callbacks.OnOpenQueuedAttachment(flatIndex));
                                                        }

                                                        using (fileTile)
                                                        {
                                                            ui.Icon(ForgeIcons.Document).Size(11f).TextColor(p.TextSecondary).Decorative();
                                                            ui.Text(att.Name)
                                                                .FontSize(10f)
                                                                .TextColor(p.TextPrimary)
                                                                .MaxWidth(90f)
                                                                .Ellipsis();
                                                        }
                                                    }
                                                }
                                            }

                                            ui.Text(chip.Preview)
                                                .FontSize(ForgeMetrics.FontSizeBase)
                                                .TextColor(p.TextPrimary)
                                                .MaxWidth(260f)
                                                .Ellipsis();

                                            if (chip.CanWithdraw && callbacks.OnWithdrawQueued is not null)
                                            {
                                                ui.ForgeIconButton(
                                                    ForgeIcons.EditArrowBack,
                                                    Loc.Instance["session.composer.withdrawQueued"],
                                                    callbacks.OnWithdrawQueued(i),
                                                    size: ForgeIconButtonSize.Medium,
                                                    tooltip: Loc.Instance["session.composer.withdrawQueued"]);
                                            }
                                        }
                                    }
                                }
                            }

                            if (model.QueuePaused)
                            {
                                ui.Text(Loc.Instance["session.composer.queuePaused"])
                                    .FontSize(10f)
                                    .TextColor(p.TextMuted);
                            }
                        }
                    }

                    using (ui.Column().FillWidth().PadTop(model.QueuedChips is { Count: > 0 } || model.QueuePaused ? 0f : 10f))
                    {
                        // Slot hint + attachments + hints (old Row 1 stack, spacing 4, margins per item).
                        if (model.HasSlotSession ||
                            model.Attachments.Count > 0 ||
                            model.HasPickedMentions ||
                            model.AttachmentsBlocked ||
                            !string.IsNullOrEmpty(model.AttachmentError))
                        {
                            using (ui.Column().FillWidth().Gap(4f))
                            {
                                if (model.HasSlotSession)
                                {
                                    using (ui.Row().FillWidth().Pad(new Edges(10f, 0f, 8f, 0f)))
                                    {
                                        var slotBtn = ui.Row(id: "composer_slot_hint", role: Role.Button, label: model.SlotHintText)
                                            .MinHeight(22f)
                                            .Pad(new Edges(8f, 2f, 8f, 2f))
                                            .Radius(ForgeMetrics.RadiusSm)
                                            .Fill(p.SurfaceSubtle)
                                            .Border(1f, p.Border)
                                            .HoverFill(p.SurfaceHover)
                                            .Cursor(PointerCursor.Pointer)
                                            .ItemsCenter()
                                            .Tooltip(model.SlotHintText);
                                        if (callbacks.OnStepSlot.HasValue)
                                        {
                                            slotBtn.OnClick(callbacks.OnStepSlot.Value);
                                        }

                                        using (slotBtn)
                                        {
                                            ui.Text(model.SlotHintText).FontSize(10f).TextColor(p.TextSecondary);
                                        }
                                    }
                                }

                                if (model.Attachments.Count > 0)
                                {
                                    var hasImages = false;
                                    var hasFiles = false;
                                    for (var i = 0; i < model.Attachments.Count; i++)
                                    {
                                        if (model.Attachments[i].IsImage)
                                        {
                                            hasImages = true;
                                        }
                                        else
                                        {
                                            hasFiles = true;
                                        }
                                    }

                                    if (hasImages)
                                    {
                                        using (ui.Row()
                                            .FillWidth()
                                            .Pad(new Edges(8f, 8f, 8f, 2f))
                                            .Gap(6f)
                                            .WrapItems()
                                            .ItemsStart())
                                        {
                                            for (var i = 0; i < model.Attachments.Count; i++)
                                            {
                                                var att = model.Attachments[i];
                                                if (!att.IsImage)
                                                {
                                                    continue;
                                                }

                                                using (ui.Column(id: att.Id).Size(56f, 56f))
                                                {
                                                    var tile = ui.Row(role: Role.Button, label: Loc.Instance["session.attachments.openImage"])
                                                        .Absolute(0f, 0f)
                                                        .Size(56f, 56f)
                                                        .Radius(6f)
                                                        .Border(1f, p.Border)
                                                        .Fill(p.SurfaceSubtle)
                                                        .Clip()
                                                        .ItemsCenter()
                                                        .Justify(Justify.Center)
                                                        .Tooltip(string.IsNullOrEmpty(att.Caption) ? att.Name : att.Caption);
                                                    if (callbacks.OnOpenAttachment is not null)
                                                    {
                                                        tile.Cursor(PointerCursor.Pointer).OnClick(callbacks.OnOpenAttachment(i));
                                                    }

                                                    using (tile)
                                                    {
                                                        if (att.Thumbnail is not null)
                                                        {
                                                            ui.Image(att.Thumbnail)
                                                                .Size(56f, 56f)
                                                                .Fit(ImageFit.Cover)
                                                                .Radius(6f)
                                                                .Border(1f, p.Border)
                                                                .Decorative();
                                                        }
                                                        else
                                                        {
                                                            ui.Icon(att.Icon).Size(20f).TextColor(p.TextSecondary).Decorative();
                                                        }
                                                    }

                                                    using (ui.Row(role: Role.Button, label: Loc.Instance["session.images.remove"])
                                                        .Absolute(30f, 2f)
                                                        .Size(ForgeMetrics.IconButtonBoxSmall)
                                                        .Radius(ForgeMetrics.RadiusSm)
                                                        .Fill(p.CardBg)
                                                        .HoverFill(p.IconButtonHover)
                                                        .Cursor(PointerCursor.Pointer)
                                                        .ItemsCenter()
                                                        .Justify(Justify.Center)
                                                        .OnClick(callbacks.OnRemoveAttachment(i))
                                                        .Tooltip(Loc.Instance["session.images.remove"]))
                                                    {
                                                        ui.Icon(ForgeIcons.Close).Size(ForgeMetrics.IconButtonGlyphSmall).TextColor(p.TextMuted).Decorative();
                                                    }
                                                }
                                            }
                                        }
                                    }

                                    if (hasFiles)
                                    {
                                        using (ui.Row()
                                            .FillWidth()
                                            .Pad(new Edges(8f, 8f, 8f, 2f))
                                            .Gap(6f, 6f)
                                            .WrapItems()
                                            .ItemsCenter())
                                        {
                                            for (var i = 0; i < model.Attachments.Count; i++)
                                            {
                                                var att = model.Attachments[i];
                                                if (att.IsImage)
                                                {
                                                    continue;
                                                }

                                                using (ui.Row(id: att.Id)
                                                    .MinHeight(24f)
                                                    .Pad(new Edges(7f, 2f, 3f, 2f))
                                                    .Gap(6f)
                                                    .Radius(ForgeMetrics.RadiusSm)
                                                    .Fill(p.SurfaceSubtle)
                                                    .Border(1f, p.Border)
                                                    .ItemsCenter()
                                                    .Tooltip(string.IsNullOrEmpty(att.Tooltip) ? att.Name : att.Tooltip))
                                                {
                                                    var openChip = ui.Row(role: Role.Button, label: Loc.Instance["session.attachments.open"])
                                                        .Gap(6f)
                                                        .ItemsCenter()
                                                        .Tooltip(string.IsNullOrEmpty(att.Tooltip) ? att.Name : att.Tooltip);
                                                    if (callbacks.OnOpenAttachment is not null)
                                                    {
                                                        openChip.Cursor(PointerCursor.Pointer).OnClick(callbacks.OnOpenAttachment(i));
                                                    }

                                                    using (openChip)
                                                    {
                                                        ui.Icon(att.Icon).Size(14f).TextColor(p.TextSecondary).Decorative();
                                                        using (ui.Column().Gap(0f))
                                                        {
                                                            ui.Text(att.Name)
                                                                .FontSize(ForgeMetrics.FontSizeBase)
                                                                .TextColor(p.TextPrimary)
                                                                .MaxWidth(200f)
                                                                .Ellipsis();
                                                            if (!string.IsNullOrEmpty(att.Caption ?? att.KindHint))
                                                            {
                                                                ui.Text(att.Caption ?? att.KindHint)
                                                                    .FontSize(10f)
                                                                    .TextColor(p.TextMuted);
                                                            }
                                                        }
                                                    }

                                                    ui.ForgeIconButton(
                                                        ForgeIcons.Close,
                                                        Loc.Instance["session.attachments.remove"],
                                                        callbacks.OnRemoveAttachment(i),
                                                        size: ForgeIconButtonSize.Small,
                                                        tooltip: Loc.Instance["session.attachments.remove"]);
                                                }
                                            }
                                        }
                                    }
                                }

                                if (model.HasPickedMentions)
                                {
                                    using (ui.Row().FillWidth().Pad(new Edges(10f, 0f, 8f, 0f)))
                                    {
                                        ui.Text(model.PickedMentionHint).FontSize(10f).TextColor(p.TextMuted);
                                    }
                                }

                                if (model.AttachmentsBlocked && !string.IsNullOrEmpty(model.AttachmentsBlockedHint))
                                {
                                    using (ui.Row().FillWidth().Pad(new Edges(10f, 4f, 8f, 0f)))
                                    {
                                        ui.Text(model.AttachmentsBlockedHint)
                                            .FontSize(10f)
                                            .TextColor(p.StatusWarning)
                                            .Wrap();
                                    }
                                }

                                if (!string.IsNullOrEmpty(model.AttachmentError))
                                {
                                    using (ui.Row().FillWidth().Pad(new Edges(10f, 4f, 8f, 0f)).Gap(4f).ItemsCenter())
                                    {
                                        ui.Text(model.AttachmentError)
                                            .FontSize(10f)
                                            .TextColor(p.StatusError)
                                            .Wrap()
                                            .Grow();
                                        if (callbacks.OnDismissAttachmentError.HasValue)
                                        {
                                            ui.ForgeIconButton(
                                                ForgeIcons.Close,
                                                Loc.Instance["session.images.dismiss"],
                                                callbacks.OnDismissAttachmentError.Value,
                                                size: ForgeIconButtonSize.Small,
                                                tooltip: Loc.Instance["session.images.dismiss"]);
                                        }
                                    }
                                }
                            }
                        }

                        // Multiline editor region with Enter / Ctrl+Enter / Ctrl+Shift+Enter keybindings
                        using (ui.Column().FillWidth())
                        {
                            var queueCmd = callbacks.OnQueueSend ?? callbacks.OnSend;
                            var steerCmd = callbacks.OnSteerSend ?? callbacks.OnSend;
                            var suggestionsOpen = model.ActivePopup is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand;

                            RenderedTextInputs.Document<TMessage>(model.EditorId, model.Editor, onChange: callbacks.OnTextChanged);
                            var editorRoot = ui.Box(id: model.EditorId, role: Role.TextField, label: Loc.Instance["session.messageName"])
                                .Direction(Axis.Column)
                                .FillWidth()
                                .Pad(new Edges(10f, 8f, 10f, 4f))
                                .MinHeight(44f)
                                .MaxHeight(180f)
                                .KeepSize()
                                .FontSize(ForgeMetrics.FontSizeBase)
                                .TextColor(p.TextPrimary)
                                .Fill(ColorF.Transparent)
                                .Border(0f, ColorF.Transparent)
                                .FocusRing(false)
                                .ScrollY()
                                .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                                .Edits(model.Editor, callbacks.OnTextChanged)
                                .OnFocusChange(callbacks.OnFocusChange)
                                .OnKey(Keys.Enter, KeyModifiers.Ctrl, queueCmd);
                            if (callbacks.OnOpenContextMenu.HasValue)
                            {
                                editorRoot.OnContextMenu(callbacks.OnOpenContextMenu.Value);
                            }

                            if (model.IsRunning)
                            {
                                // Old SessionView only routed Ctrl+Shift+Enter while a turn is running.
                                editorRoot.OnKey(Keys.Enter, KeyModifiers.Ctrl | KeyModifiers.Shift, steerCmd);
                            }

                            if (model.EditorControl is not null)
                            {
                                editorRoot.Control(model.EditorControl, callbacks.OnTextChanged);
                                editorRoot.ClickPart(0);
                            }

                            if (suggestionsOpen && callbacks.OnSuggestionAccept.HasValue)
                            {
                                editorRoot.OnKey(Keys.Tab, KeyModifiers.None, callbacks.OnSuggestionAccept.Value);
                            }
                            else if (!suggestionsOpen && model.HasSlotSession && callbacks.OnSlotNext.HasValue)
                            {
                                editorRoot.OnKey(Keys.Tab, KeyModifiers.None, callbacks.OnSlotNext.Value);
                            }

                            if (!suggestionsOpen && model.HasSlotSession && callbacks.OnSlotPrev.HasValue)
                            {
                                editorRoot.OnKey(Keys.Tab, KeyModifiers.Shift, callbacks.OnSlotPrev.Value);
                            }

                            var escapeCmd = suggestionsOpen || model.HasSlotSession
                                ? callbacks.OnEditorEscape
                                : callbacks.OnDismissPopup;
                            if (escapeCmd.HasValue)
                            {
                                editorRoot.OnKey(Keys.Escape, escapeCmd.Value);
                            }

                            using (ui.Open(editorRoot))
                            {
                                model.Editor.PrepareHighlight(model.SlotSegments);
                                var text = model.Editor.Text;
                                var showPlaceholder = model.Editor.IsEmpty && model.Editor.Preedit.IsEmpty;
                                var blockCount = model.Editor.BlockCount;
                                for (var block = 0; block < blockCount; block++)
                                {
                                    Container<TMessage> para = ui.Paragraph(id: block + 1);
                                    para.Wrap()
                                        .FillWidth()
                                        .FontSize(ForgeMetrics.FontSizeBase)
                                        .TextColor(p.TextPrimary)
                                        .ShowsBlock(block);
                                    using (para)
                                    {
                                        if (showPlaceholder)
                                        {
                                            para.Placeholder();
                                            ui.Span(model.Placeholder)
                                                .Id(1)
                                                .TextColor(p.TextMuted with { A = 0.6f });
                                        }
                                        else
                                        {
                                            RenderComposerBlockSpans(ui, model.Editor, p, text, block);
                                        }
                                    }
                                }
                            }
                        }

                        // Bottom toolbar: left = Model+Effort & Orchestration chips, right = Attach, History, Send/Stop
                        using (ui.Row()
                            .FillWidth()
                            .Pad(new Edges(6f, 0f, 6f, 6f))
                            .ItemsCenter())
                        {
                            using (ui.Row().Pad(new Edges(4f, 0f, 0f, 0f)).Gap(4f).ItemsCenter())
                            {
                                // Model + Effort picker chip & grouped flyout
                                using (ui.Row(id: "composer_model_anchor"))
                                {
                                    RenderModelPickerChip(
                                        ui,
                                        p,
                                        model.HasModel ? model.SelectedModelLabel : "—",
                                        model.SelectedEffortIndex,
                                        model.Efforts.Count,
                                        model.ActivePopup == ForgeComposerPopupKind.ModelPicker,
                                        callbacks.OnToggleModelPicker,
                                        Loc.Instance["session.composer.modelTooltip"],
                                        "composer_model_picker",
                                        disabled: !model.HasModel);

                                    if (model.ActivePopup == ForgeComposerPopupKind.ModelPicker)
                                    {
                                        RenderModelPickerFlyout(ui, p, in model, in callbacks);
                                    }
                                }

                                // Orchestration mode picker chip & flyout
                                using (ui.Row(id: "composer_mode_anchor"))
                                {
                                    RenderPickerChip(
                                        ui,
                                        p,
                                        ForgeIcons.BranchCompare,
                                        model.SelectedModeLabel,
                                        null,
                                        model.ActivePopup == ForgeComposerPopupKind.ModePicker,
                                        callbacks.OnToggleModePicker,
                                        Loc.Instance["session.composer.orchestrationHint"],
                                        "composer_mode_picker");

                                    if (model.ActivePopup == ForgeComposerPopupKind.ModePicker)
                                    {
                                        RenderOrchestrationFlyout(ui, p, in model, in callbacks);
                                    }
                                }
                            }

                            ui.Spacer();

                            using (ui.Row().Gap(ForgeMetrics.IconButtonGapLarge).ItemsCenter())
                            {
                                // Right-hand tools: Attach (paperclip), Session History, Round Accent Send / Stop
                                var attachTooltip = GetAttachTooltip(model.AcceptsImages, model.ImageGateHint);
                                RenderComposerToolButton(
                                    ui,
                                    p,
                                    ForgeIcons.Attach,
                                    Loc.Instance["session.attachments.attach"],
                                    callbacks.OnAttachClick,
                                    attachTooltip,
                                    "composer_attach_btn");

                                using (ui.Row(id: "composer_history_anchor"))
                                {
                                    RenderComposerToolButton(
                                        ui,
                                        p,
                                        ForgeIcons.ChatHistory,
                                        Loc.Instance["session.history.name"],
                                        callbacks.OnHistoryClick,
                                        Loc.Instance["session.history.name"],
                                        "composer_history_btn");

                                    if (model.ActivePopup == ForgeComposerPopupKind.PromptHistory)
                                    {
                                        RenderSessionHistoryFlyout(ui, p, in model, in callbacks);
                                    }
                                }

                                if (model.IsRunning || model.CanStop)
                                {
                                    using (ui.Row(id: "composer_stop_btn", role: Role.Button, label: Loc.Instance["session.stopTurn"])
                                        .Size(ForgeMetrics.IconButtonBoxLarge)
                                        .Radius(ForgeMetrics.RadiusPill)
                                        .Fill(p.StatusError)
                                        .HoverFill(p.StatusErrorEdge)
                                        .Cursor(PointerCursor.Pointer)
                                        .Focusable(true)
                                        .FocusRing(true)
                                        .ItemsCenter()
                                        .Justify(Justify.Center)
                                        .OnClick(callbacks.OnStop)
                                        .Tooltip(Loc.Instance["session.stopTurn"]))
                                    {
                                        ui.Icon(ForgeIcons.Stop).Size(ForgeMetrics.IconButtonGlyphLarge).TextColor(p.TextOnBrand).Decorative();
                                    }
                                }
                                else
                                {
                                    var hasDraft = !IsBlank(model.Editor.Text) || model.Attachments.Count > 0;
                                    var hasQueued = model.QueuedChips is { Count: > 0 };
                                    var sendDisabled = hasDraft ? model.AttachmentsBlocked : !hasQueued;
                                    var sendBtn = ui.Row(id: "composer_send_btn", role: Role.Button, label: Loc.Instance["session.send"])
                                        .Size(ForgeMetrics.IconButtonBoxLarge)
                                        .Radius(ForgeMetrics.RadiusPill)
                                        .Fill(sendDisabled ? p.BrandSoft : p.BrandAction)
                                        .ItemsCenter()
                                        .Justify(Justify.Center)
                                        .Tooltip(Loc.Instance["session.sendTooltip"]);

                                    if (!sendDisabled)
                                    {
                                        sendBtn.HoverFill(p.BrandHover)
                                            .Cursor(PointerCursor.Pointer)
                                            .Focusable(true)
                                            .FocusRing(true)
                                            .OnClick(callbacks.OnSend);
                                    }

                                    using (sendBtn)
                                    {
                                        ui.Icon(ForgeIcons.Send)
                                            .Size(ForgeMetrics.IconButtonGlyphLarge)
                                            .TextColor(sendDisabled ? p.OnBrandSoft : p.TextOnBrand)
                                            .Decorative();
                                    }
                                }
                            }
                        }
                    }
                }
            }

            if (model.IsContextMenuOpen
                && callbacks.OnDismissContextMenu is { } dismissContext
                && callbacks.OnCut is { } cut
                && callbacks.OnCopy is { } copy
                && callbacks.OnPaste is { } paste)
            {
                using (ui.ForgeContextMenu(dismissContext, minWidth: 168f, maxWidth: 240f, id: "composer_context_menu"))
                {
                    var canEdit = model.Editor.HasSelection;
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.cut"], cut, shortcut: "Ctrl+X", disabled: !canEdit);
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.copy"], copy, shortcut: "Ctrl+C", disabled: !canEdit);
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.paste"], paste, shortcut: "Ctrl+V", disabled: !model.CanPaste);
                }
            }
        }
    }

    private static readonly string ComposerBulletGlyph = "\u2022";

    private static void RenderComposerBlockSpans<TMessage>(
        Ui<TMessage> ui,
        ForgeComposerDocument editor,
        ForgePalette p,
        ReadOnlySpan<char> text,
        int block)
        where TMessage : struct
    {
        var start = editor.BlockStart(block);
        var end = editor.BlockEnd(block);
        var preedit = editor.Preedit;
        var spanId = 0;
        if (!preedit.IsEmpty && editor.BlockOf(editor.Caret) == block)
        {
            var preeditAt = Math.Clamp(editor.Caret - start, 0, end - start);
            RenderComposerBaseRange(ui, editor, p, text, start, start + preeditAt, ref spanId);
            var span = ui.Span(preedit).Id(++spanId);
            ApplyComposerSlotFill(span, p, editor.SlotVisualStateAt(editor.Caret));
            RenderComposerBaseRange(ui, editor, p, text, start + preeditAt, end, ref spanId);
            return;
        }

        RenderComposerBaseRange(ui, editor, p, text, start, end, ref spanId);
    }

    private static void RenderComposerBaseRange<TMessage>(
        Ui<TMessage> ui,
        ForgeComposerDocument editor,
        ForgePalette p,
        ReadOnlySpan<char> text,
        int from,
        int to,
        ref int spanId)
        where TMessage : struct
    {
        var position = from;
        while (position < to)
        {
            var style = editor.StyleAt(position);
            var kind = style & 0x07;
            if (kind == 1)
            {
                var bullet = ui.Span(ComposerBulletGlyph).Id(++spanId).TextColor(p.TextSecondary);
                ApplyComposerSlotFill(bullet, p, style);
                position++;
                continue;
            }

            var runEnd = position + 1;
            while (runEnd < to)
            {
                var next = editor.StyleAt(runEnd);
                if (next != style || (next & 0x07) == 1)
                {
                    break;
                }

                runEnd++;
            }

            var span = ui.Span(text.Slice(position, runEnd - position)).Id(++spanId);
            ApplyComposerSlotFill(span, p, style);
            if (kind == 2 || kind == 4)
            {
                span.TextColor(p.TextSecondary);
            }
            else if (kind == 3)
            {
                span.UiBold();
            }

            position = runEnd;
        }
    }

    private static void ApplyComposerSlotFill<TMessage>(
        Element<TMessage> span,
        ForgePalette p,
        byte style)
        where TMessage : struct
    {
        switch ((style >> 3) & 0x03)
        {
            case 1:
                span.Fill(p.SurfaceSubtle);
                break;
            case 2:
                span.Fill(p.SurfaceSelected);
                break;
            case 3:
                span.Fill(p.SurfaceSelectedStrong);
                break;
        }
    }

    private static void ApplyComposerSlotFill<TMessage>(
        Element<TMessage> span,
        ForgePalette p,
        int state)
        where TMessage : struct
    {
        switch (state)
        {
            case 1:
                span.Fill(p.SurfaceSubtle);
                break;
            case 2:
                span.Fill(p.SurfaceSelected);
                break;
            case 3:
                span.Fill(p.SurfaceSelectedStrong);
                break;
        }
    }

    private static void RenderModelPickerFlyout<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        in ForgeComposerModel model,
        in ForgeComposerCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        using (ui.ForgeFlyout(
            callbacks.OnDismissPopup,
            placement: PopupPlacement.Above,
            minWidth: 418f,
            maxWidth: 418f,
            maxHeight: 480f,
            scrollableItems: false,
            id: "composer_model_flyout",
            anchorBounds: model.PopupAnchor))
        {
            using (ui.Column().FillWidth().Pad(4f).Gap(6f))
            {
                // Top Search (28px height) + Bordered Refresh button (28px height)
                using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                {
                    if (model.ModelSearchEditor is not null)
                    {
                        ui.ForgeTextField(
                            model.ModelSearchEditor,
                            Loc.Instance["session.composer.searchModels"],
                            leadingIcon: ForgeIcons.Search,
                            grow: true,
                            onChange: callbacks.OnModelSearchChanged,
                            id: "composer_model_search");
                    }
                    else
                    {
                        ui.Text(Loc.Instance["session.composer.searchModels"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Grow();
                    }

                    if (callbacks.OnRefreshModels.HasValue)
                    {
                        ui.ForgeButton(
                            Loc.Instance["session.composer.refresh"],
                            callbacks.OnRefreshModels.Value,
                            tier: ForgeButtonTier.Outlined,
                            size: ForgeButtonSize.Small,
                            leadingIcon: ForgeIcons.Refresh,
                            tooltip: Loc.Instance["session.composer.refresh"],
                            id: "composer_model_refresh");
                    }
                }

                // Scrollable model list area (old menu-body max 220px, gutter reserved for row actions).
                using (ui.Column(id: "composer_model_list")
                    .FillWidth()
                    .MaxHeight(ForgeMetrics.MenuMaxHeightCompact)
                    .Gap(0f)
                    .Scroll()
                    .Scrollbars(ForgeMetrics.ScrollBarSize, true))
                {
                    if (model.ModelRows is not { Count: > 0 } rows)
                    {
                        ui.Text(Loc.Instance["session.composer.noModels"])
                            .FontSize(10f)
                            .TextColor(p.TextMuted)
                            .Pad(new Edges(8f, 2f, 8f, 2f));
                    }
                    else
                    {
                        for (var i = 0; i < rows.Count; i++)
                        {
                            var row = rows[i];
                            switch (row.Kind)
                            {
                                case ForgeComposerModelRowKind.Section:
                                    using (ui.Row(id: row.Key).FillWidth().Pad(new Edges(8f, 6f, 8f, 2f)).ItemsCenter())
                                    {
                                        ui.Text(row.Label)
                                            .FontSize(ForgeMetrics.FontSizeBase)
                                            .TextColor(p.TextSecondary);
                                    }
                                    break;

                                case ForgeComposerModelRowKind.Group:
                                {
                                    var headerRow = ui.Row(id: row.Key, role: Role.Button, label: row.Label)
                                        .FillWidth()
                                        .MinHeight(28f)
                                        .Pad(new Edges(8f, 3f, 8f, 3f))
                                        .Gap(8f)
                                        .Radius(ForgeMetrics.RadiusSm)
                                        .Fill(p.SurfaceHover)
                                        .HoverFill(p.IconButtonHover)
                                        .Cursor(PointerCursor.Pointer)
                                        .ItemsCenter();
                                    if (callbacks.OnToggleProviderGroup is not null)
                                    {
                                        headerRow.OnClick(callbacks.OnToggleProviderGroup(row.Key));
                                    }

                                    using (headerRow)
                                    {
                                        ui.Text(row.Label)
                                            .FontSize(ForgeMetrics.FontSizeBase)
                                            .UiBold()
                                            .TextColor(p.TextPrimary)
                                            .Ellipsis()
                                            .Grow();
                                        ui.Text(FormatSmallCount(row.Count))
                                            .FontSize(ForgeMetrics.FontSizeSm)
                                            .TextColor(p.TextMuted);
                                        ui.Icon(row.IsExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                                            .Size(14f)
                                            .TextColor(p.TextMuted)
                                            .Decorative();
                                    }

                                    ui.Box(id: row.SeparatorKey).FillWidth().Height(1f);
                                    break;
                                }

                                case ForgeComposerModelRowKind.Model:
                                    if (row.ModelIndex >= 0 && row.ModelIndex < model.Models.Count)
                                    {
                                        RenderModelOptionRow(
                                            ui,
                                            p,
                                            model.Models[row.ModelIndex],
                                            row.ModelIndex,
                                            row.IsSelected,
                                            in callbacks,
                                            row.Key);
                                    }
                                    break;
                            }
                        }
                    }
                }

                // Divider + dynamic per-model reasoning effort capsule.
                using (ui.Row().FillWidth().Pad(new Edges(8f, 2f, 8f, 2f)))
                {
                    ui.Box().FillWidth().Height(1f).Fill(p.Border);
                }

                using (ui.Column().FillWidth().Gap(5f))
                {
                    ui.Text(Loc.Instance["session.composer.effort"])
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextSecondary);
                    RenderEffortSegmentPicker(
                        ui,
                        p,
                        model.Efforts,
                        model.SelectedEffortIndex,
                        callbacks.OnSelectEffort,
                        disabled: !model.HasModel || model.Efforts.Count == 0);
                }

                if (!string.IsNullOrEmpty(model.ModelStatus))
                {
                    ui.Text(model.ModelStatus)
                        .FontSize(10f)
                        .TextColor(p.TextMuted)
                        .PadX(8f);
                }
            }
        }
    }

    private static void RenderModelOptionRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        in ForgeComposerOption opt,
        int modelIndex,
        bool isSel,
        in ForgeComposerCallbacks<TMessage> callbacks,
        ElementId rowId)
        where TMessage : struct
    {
        using (ui.Row(id: rowId)
            .FillWidth()
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(ColorF.Transparent)
            .HoverFill(p.PanelBand)
            .Pad(new Edges(0f, 0f, 4f, 0f))
            .Gap(0f)
            .ItemsCenter())
        {
            // 2px left mark: brand while selected, hairline otherwise (old model-row-mark).
            ui.Box()
                .Width(2f)
                .Height(32f)
                .Radius(1f)
                .Fill(isSel ? p.BrandAction : p.Border);

            using (ui.Row(role: Role.Button, label: opt.Label)
                .Grow()
                .MinWidth(0f)
                .Pad(new Edges(6f, 4f, 4f, 4f))
                .Gap(0f)
                .Cursor(PointerCursor.Pointer)
                .OnClick(callbacks.OnSelectModel(modelIndex)))
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(1f))
                {
                    ui.Text(opt.Label)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextPrimary)
                        .Ellipsis();
                    if (!string.IsNullOrEmpty(opt.Meta))
                    {
                        ui.Text(opt.Meta)
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .TextColor(p.TextMuted)
                            .Ellipsis();
                    }
                }
            }

            if (callbacks.OnTogglePinModel is not null)
            {
                using (ui.Row(role: Role.Button, label: Loc.Instance["session.composer.pin"])
                    .Size(ForgeMetrics.IconButtonBoxMedium)
                    .Radius(ForgeMetrics.RadiusSm)
                    .Fill(ColorF.Transparent)
                    .HoverFill(p.IconButtonHover)
                    .PressedFill(p.IconButtonPressed)
                    .Cursor(PointerCursor.Pointer)
                    .Focusable(true)
                    .FocusRing(true)
                    .ItemsCenter()
                    .Justify(Justify.Center)
                    .OnClick(callbacks.OnTogglePinModel(modelIndex))
                    .Tooltip(Loc.Instance["session.composer.pin"]))
                {
                    ui.Icon(opt.IsPinned ? ForgeIcons.PinSolid : ForgeIcons.Pin)
                        .Size(ForgeMetrics.IconButtonGlyphMedium)
                        .TextColor(opt.IsPinned ? p.StatusWarning : p.TextMuted)
                        .Opacity(opt.IsPinned ? 1f : 0.6f)
                        .Decorative();
                }
            }

            if (callbacks.OnCopyModelId is not null)
            {
                using (ui.Row(role: Role.Button, label: Loc.Instance["session.composer.copyModelId"])
                    .Size(ForgeMetrics.IconButtonBoxMedium)
                    .Margin(new Edges(callbacks.OnTogglePinModel is not null ? ForgeMetrics.IconButtonGapMedium : 0f, 0f, 0f, 0f))
                    .Radius(ForgeMetrics.RadiusSm)
                    .Fill(ColorF.Transparent)
                    .HoverFill(p.IconButtonHover)
                    .PressedFill(p.IconButtonPressed)
                    .Cursor(PointerCursor.Pointer)
                    .Focusable(true)
                    .FocusRing(true)
                    .ItemsCenter()
                    .Justify(Justify.Center)
                    .OnClick(callbacks.OnCopyModelId(modelIndex))
                    .Tooltip(Loc.Instance["session.composer.copyModelId"]))
                {
                    ui.Icon(ForgeIcons.Copy)
                        .Size(ForgeMetrics.IconButtonGlyphMedium)
                        .TextColor(p.TextMuted)
                        .Decorative();
                }
            }
        }
    }

    private static void RenderOrchestrationFlyout<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        in ForgeComposerModel model,
        in ForgeComposerCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        using (ui.ForgeFlyout(
            callbacks.OnDismissPopup,
            placement: PopupPlacement.Above,
            minWidth: 316f,
            maxWidth: 316f,
            maxHeight: 380f,
            scrollableItems: false,
            id: "composer_mode_flyout",
            anchorBounds: model.PopupAnchor))
        {
            using (ui.Column().FillWidth().Pad(4f).Gap(4f))
            {
                using (ui.Column().FillWidth().Pad(new Edges(2f, 0f, 2f, 2f)).Gap(1f))
                {
                    ui.Text(Loc.Instance["session.composer.orchestration"])
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextSecondary);
                    ui.Text(Loc.Instance["session.composer.orchestrationHint"])
                        .FontSize(10f)
                        .TextColor(p.TextMuted)
                        .Wrap();
                }

                using (ui.Column(id: "composer_orchestration_list")
                    .FillWidth()
                    .MaxHeight(340f)
                    .Gap(0f)
                    .Scroll()
                    .Scrollbars(ForgeMetrics.ScrollBarSize, false))
                {
                    for (var i = 0; i < model.Modes.Count; i++)
                    {
                        var opt = model.Modes[i];
                        var isSel = i == model.SelectedModeIndex;
                        using (ui.Row(id: opt.Id, role: Role.Button, label: opt.Label)
                            .FillWidth()
                            .MinHeight(ForgeMetrics.MenuRowMinHeight)
                            .Pad(new Edges(8f, 3f, 8f, 3f))
                            .Gap(0f)
                            .Radius(ForgeMetrics.RadiusSm)
                            .Fill(ColorF.Transparent)
                            .HoverFill(p.SurfaceHover)
                            .PressedFill(p.IconButtonHover)
                            .Cursor(PointerCursor.Pointer)
                            .Focusable(true)
                            .FocusRing(true)
                            .ItemsCenter()
                            .OnClick(callbacks.OnSelectMode(i)))
                        {
                            using (ui.Row().Width(18f).ItemsCenter())
                            {
                                if (isSel)
                                {
                                    ui.Icon(ForgeIcons.Check).Size(14f).TextColor(p.BrandAction).Decorative();
                                }
                            }

                            using (ui.Column().Grow().MinWidth(0f).Gap(1f))
                            {
                                ui.Text(opt.Label)
                                    .FontSize(ForgeMetrics.FontSizeBase)
                                    .TextColor(p.TextPrimary)
                                    .Ellipsis();
                                if (!string.IsNullOrEmpty(opt.Meta))
                                {
                                    ui.Text(opt.Meta)
                                        .FontSize(ForgeMetrics.FontSizeSm)
                                        .TextColor(p.TextMuted)
                                        .Wrap();
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private static void RenderSessionHistoryFlyout<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        in ForgeComposerModel model,
        in ForgeComposerCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        using (ui.ForgeFlyout(
            callbacks.OnDismissPopup,
            placement: PopupPlacement.Above,
            minWidth: 428f,
            maxWidth: 428f,
            maxHeight: 420f,
            scrollableItems: false,
            id: "composer_history_flyout",
            anchorBounds: model.PopupAnchor))
        {
            using (ui.Column().FillWidth().Pad(4f).Gap(4f))
            {
                // Top search bar (old TextBox.menu-search margin 0,0,0,4).
                if (model.HistorySearchEditor is not null)
                {
                    ui.ForgeTextField(
                        model.HistorySearchEditor,
                        Loc.Instance["session.history.search"],
                        leadingIcon: ForgeIcons.Search,
                        grow: true,
                        onChange: callbacks.OnHistorySearchChanged,
                        id: "composer_history_search");
                }
                else
                {
                    ui.Text(Loc.Instance["session.history.search"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted);
                }

                var filter = model.HistorySearchEditor is not null ? model.HistorySearchEditor.Text : default;
                var entries = model.HistoryEntries;
                var shown = 0;

                using (ui.Column(id: "composer_history_list")
                    .FillWidth()
                    .MaxHeight(ForgeMetrics.MenuMaxHeight)
                    .Gap(0f)
                    .Scroll()
                    .Scrollbars(ForgeMetrics.ScrollBarSize, true))
                {
                    if (entries is { Count: > 0 })
                    {
                        for (var i = 0; i < entries.Count; i++)
                        {
                            var entry = entries[i];
                            var fullUser = entry.FullUserText ?? entry.UserText;
                            if (!filter.IsEmpty &&
                                !fullUser.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                                !entry.ReplyPreview.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            shown++;
                            using (ui.Row(id: entry.Id)
                                .FillWidth()
                                .MinHeight(ForgeMetrics.MenuRowMinHeight)
                                .Pad(new Edges(8f, 3f, 8f, 3f))
                                .Gap(0f)
                                .Radius(ForgeMetrics.RadiusSm)
                                .HoverFill(p.SurfaceHover)
                                .ItemsCenter())
                            {
                                // Clickable message summary: user line + quoted answer line.
                                var contentCol = ui.Column(role: Role.Button, label: entry.UserText)
                                    .Grow()
                                    .MinWidth(0f)
                                    .Gap(1f)
                                    .Pad(new Edges(0f, 2f, 8f, 2f))
                                    .Cursor(PointerCursor.Pointer)
                                    .Tooltip(fullUser);
                                if (callbacks.OnSelectPromptHistory is not null)
                                {
                                    contentCol.OnClick(callbacks.OnSelectPromptHistory(i));
                                }

                                using (contentCol)
                                {
                                    ui.Text(entry.UserText)
                                        .FontSize(ForgeMetrics.FontSizeBase)
                                        .TextColor(p.TextPrimary)
                                        .Ellipsis();

                                    if (!string.IsNullOrEmpty(entry.ReplyPreview))
                                    {
                                        using (ui.Column()
                                            .Pad(new Edges(7f, 1f, 0f, 0f))
                                            .Border(new Edges(2f, 0f, 0f, 0f), p.Border)
                                            .MaxWidth(240f)
                                            .Clip())
                                        {
                                            ui.Text(entry.ReplyPreview)
                                                .FontSize(ForgeMetrics.FontSizeSm)
                                                .TextColor(p.TextMuted)
                                                .LineHeight(1.4f)
                                                .MaxHeight(ForgeMetrics.FontSizeSm * 1.4f * 2f)
                                                .Clip()
                                                .Wrap();
                                        }
                                    }
                                }

                                if (!string.IsNullOrEmpty(entry.TimestampLabel))
                                {
                                    using (ui.Row().Pad(new Edges(4f, 0f, 4f, 0f)).ItemsCenter())
                                    {
                                        ui.Text(entry.TimestampLabel)
                                            .FontSize(10f)
                                            .TextColor(p.TextMuted);
                                    }
                                }

                                if (callbacks.OnSaveHistoryAsInstruction is not null)
                                {
                                    ui.ForgeIconButton(
                                        ForgeIcons.CommentNote,
                                        Loc.Instance["session.history.saveAsInstruction"],
                                        callbacks.OnSaveHistoryAsInstruction(i),
                                        size: ForgeIconButtonSize.Small,
                                        tooltip: Loc.Instance["session.history.saveAsInstruction"]);
                                }

                                if (callbacks.OnLocateHistoryMessage is not null)
                                {
                                    using (ui.Row().Margin(new Edges(callbacks.OnSaveHistoryAsInstruction is not null ? ForgeMetrics.IconButtonGapSmall : 0f, 0f, 0f, 0f)).ItemsCenter())
                                    {
                                        ui.ForgeIconButton(
                                            ForgeIcons.LocationArrowUp,
                                            Loc.Instance["session.history.locate"],
                                            callbacks.OnLocateHistoryMessage(i),
                                            size: ForgeIconButtonSize.Small,
                                            tooltip: Loc.Instance["session.history.locate"]);
                                    }
                                }
                            }
                        }
                    }
                    else if (model.PromptHistoryItems is { Count: > 0 } && callbacks.OnSelectPromptHistory is not null)
                    {
                        for (var i = 0; i < model.PromptHistoryItems.Count; i++)
                        {
                            var text = model.PromptHistoryItems[i];
                            if (!filter.IsEmpty && !text.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            shown++;
                            ui.ForgeMenuRow(
                                text,
                                callbacks.OnSelectPromptHistory(i),
                                icon: ForgeIcons.ChatHistory,
                                id: i);
                        }
                    }

                    if (shown == 0)
                    {
                        using (ui.Row().FillWidth().Justify(Justify.Center).Pad(new Edges(0f, 12f, 0f, 12f)))
                        {
                            ui.Text(entries is null || entries.Count == 0 ? Loc.Instance["session.history.empty"] : Loc.Instance["session.history.noMatch"])
                                .FontSize(10f)
                                .TextColor(p.TextMuted);
                        }
                    }
                }
            }
        }
    }

    private static void RenderModelPickerChip<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        string modelLabel,
        int effortIndex,
        int effortCount,
        bool isOpen,
        TMessage onClick,
        string tooltip,
        ElementId id,
        bool disabled = false)
        where TMessage : struct
    {
        _ = isOpen;
        var chip = ui.Row(id: id, role: Role.Button, label: modelLabel)
            .MinHeight(24f)
            .Pad(new Edges(7f, 2f, 7f, 2f))
            .Gap(6f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(p.SidebarBg)
            .HoverFill(p.SurfaceHover)
            .PressedFill(p.IconButtonHover)
            .ItemsCenter()
            .Tooltip(tooltip);
        if (disabled)
        {
            chip.Disabled(true).Cursor(PointerCursor.Default);
        }
        else
        {
            chip.Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .OnClick(onClick);
        }

        using (chip)
        {
            ui.Text(modelLabel)
                .FontSize(ForgeMetrics.FontSizeSm)
                .TextColor(p.TextSecondary)
                .MaxWidth(220f)
                .Ellipsis();

            // One bar per accepted step, ramping 4..10px; lit up to the chosen step (opacity 1 vs 0.3).
            if (!disabled && effortCount > 0)
            {
                using (ui.Row().Height(10f).Gap(1.5f).ItemsEnd())
                {
                    for (var b = 0; b < effortCount; b++)
                    {
                        var h = effortCount == 1 ? 10f : 4f + (6f * b / (effortCount - 1));
                        var lit = b <= effortIndex;
                        ui.Box(id: b)
                            .Width(2.5f)
                            .Height(h)
                            .Fill(p.TextSecondary)
                            .Opacity(lit ? 1f : 0.3f);
                    }
                }
            }

            ui.Icon(ForgeIcons.ChevronDown).Size(12f).TextColor(p.TextSecondary).Decorative();
        }
    }

    /// <summary>
    /// Non-tabbed capsule effort selector: selected pill sits inside the outer 1px border with an exact 1px gap.
    /// </summary>
    private static void RenderEffortSegmentPicker<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        IReadOnlyList<ForgeComposerOption> efforts,
        int selectedIndex,
        Func<int, TMessage> onSelect,
        bool disabled = false)
        where TMessage : struct
    {
        using (ui.Row(id: "composer_effort_capsule")
            .FillWidth()
            .Pad(2f)
            .Gap(1f)
            .Radius(ForgeMetrics.RadiusPill)
            .Fill(p.BrandTint)
            .Border(1f, p.BrandTintBorder)
            .ItemsCenter())
        {
            for (var i = 0; i < efforts.Count; i++)
            {
                var isSel = i == selectedIndex;
                var seg = ui.Row(id: i, role: Role.Tab, label: efforts[i].Label)
                    .Grow()
                    .MinWidth(0f)
                    .MinHeight(24f)
                    .PadX(6f)
                    .Radius(ForgeMetrics.RadiusPill)
                    .Fill(isSel ? p.BrandAction : ColorF.Transparent)
                    .ItemsCenter()
                    .Justify(Justify.Center);
                if (disabled)
                {
                    seg.Disabled(true).Cursor(PointerCursor.Default);
                }
                else
                {
                    seg.HoverFill(isSel ? p.BrandAction : p.BrandTintHover)
                        .PressedFill(isSel ? p.BrandAction : p.BrandTintHover)
                        .Cursor(PointerCursor.Pointer)
                        .Focusable(true)
                        .FocusRing(true)
                        .OnClick(onSelect(i));
                }

                using (seg)
                {
                    ui.Text(efforts[i].Label)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(disabled ? p.TextDisabled : isSel ? p.TextOnBrand : p.TextSecondary)
                        .Ellipsis();
                }
            }
        }
    }

    private static void RenderPickerChip<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        VectorPath leadingIcon,
        string primaryText,
        string? secondaryText,
        bool isOpen,
        TMessage onClick,
        string tooltip,
        ElementId id)
        where TMessage : struct
    {
        _ = isOpen;

        using (ui.Row(id: id, role: Role.Button, label: primaryText)
            .MinHeight(24f)
            .Pad(new Edges(7f, 2f, 7f, 2f))
            .Gap(5f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(p.SidebarBg)
            .HoverFill(p.SurfaceHover)
            .PressedFill(p.IconButtonHover)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .ItemsCenter()
            .OnClick(onClick)
            .Tooltip(tooltip))
        {
            ui.Icon(leadingIcon)
                .Size(14f)
                .TextColor(p.TextSecondary)
                .Decorative();
            ui.Text(primaryText)
                .FontSize(ForgeMetrics.FontSizeSm)
                .TextColor(p.TextSecondary)
                .MaxWidth(140f)
                .Ellipsis();

            if (!string.IsNullOrEmpty(secondaryText))
            {
                ui.Text("·").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                ui.Text(secondaryText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.BrandAction);
            }

            ui.Icon(ForgeIcons.ChevronDown).Size(12f).TextColor(p.TextSecondary).Decorative();
        }
    }

    private static void RenderComposerToolButton<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        VectorPath icon,
        string label,
        TMessage onClick,
        string tooltip,
        ElementId id)
        where TMessage : struct
    {
        using (ui.Row(id: id, role: Role.Button, label: label)
            .Size(ForgeMetrics.IconButtonBoxLarge)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(p.SidebarBg)
            .HoverFill(p.SurfaceHover)
            .PressedFill(p.IconButtonHover)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .ItemsCenter()
            .Justify(Justify.Center)
            .OnClick(onClick)
            .Tooltip(tooltip))
        {
            ui.Icon(icon).Size(ForgeMetrics.IconButtonGlyphLarge).TextColor(p.TextSecondary).Decorative();
        }
    }

    // ─── 4x Supersampled Anti-Aliased 5-Parallelogram Context Gauge ──────────

    internal static ImageSource GetContextGaugeImage(int filledBlocks, ColorF fillColor, ColorF outlineColor)
    {
        var key = new GaugeCacheKey(filledBlocks, PackRgba(fillColor), PackRgba(outlineColor));
        return ContextGaugeCache.GetOrAdd(key, static k => BuildContextGaugeBitmap(k.FilledBlocks, k.FillRgba, k.OutlineRgba));
    }

    private static uint PackRgba(ColorF c)
    {
        var r = (uint)Math.Clamp((int)MathF.Round(c.R * 255f), 0, 255);
        var g = (uint)Math.Clamp((int)MathF.Round(c.G * 255f), 0, 255);
        var b = (uint)Math.Clamp((int)MathF.Round(c.B * 255f), 0, 255);
        var a = (uint)Math.Clamp((int)MathF.Round(c.A * 255f), 0, 255);
        return (r << 24) | (g << 16) | (b << 8) | a;
    }

    private static ImageSource BuildContextGaugeBitmap(int filledBlocks, uint fillRgba, uint outlineRgba)
    {
        var pixels = new byte[GaugePixelWidth * GaugePixelHeight * 4];
        const int sub = 8;
        const float invSub = 1f / sub;
        const float invSubCount = 1f / (sub * sub);
        const float invDensity = 1f / GaugeDensity;

        byte fillR = (byte)((fillRgba >> 24) & 0xFF);
        byte fillG = (byte)((fillRgba >> 16) & 0xFF);
        byte fillB = (byte)((fillRgba >> 8) & 0xFF);
        float fillA = (fillRgba & 0xFF) / 255f;

        byte outR = (byte)((outlineRgba >> 24) & 0xFF);
        byte outG = (byte)((outlineRgba >> 16) & 0xFF);
        byte outB = (byte)((outlineRgba >> 8) & 0xFF);
        float outA = (outlineRgba & 0xFF) / 255f;

        for (var py = 0; py < GaugePixelHeight; py++)
        {
            for (var px = 0; px < GaugePixelWidth; px++)
            {
                var fillHits = 0;
                var outlineHits = 0;

                for (var sy = 0; sy < sub; sy++)
                {
                    var ly = (py + ((sy + 0.5f) * invSub)) * invDensity;
                    for (var sx = 0; sx < sub; sx++)
                    {
                        var lx = (px + ((sx + 0.5f) * invSub)) * invDensity;
                        for (var seg = 0; seg < 5; seg++)
                        {
                            var x = lx - (seg * GaugeSegmentStride);
                            if (x < -0.5f || x > 13.5f)
                            {
                                continue;
                            }

                            if (seg < filledBlocks)
                            {
                                if (InsideParallelogram(x, ly))
                                {
                                    fillHits++;
                                    break;
                                }
                            }
                            else if (DistanceToParallelogram(x, ly) <= 0.5f)
                            {
                                outlineHits++;
                                break;
                            }
                        }
                    }
                }

                if (fillHits == 0 && outlineHits == 0)
                {
                    continue;
                }

                var idx = ((py * GaugePixelWidth) + px) * 4;
                if (fillHits >= outlineHits)
                {
                    var alpha = Math.Clamp(fillHits * invSubCount * fillA, 0f, 1f);
                    pixels[idx] = fillR;
                    pixels[idx + 1] = fillG;
                    pixels[idx + 2] = fillB;
                    pixels[idx + 3] = (byte)MathF.Round(alpha * 255f);
                }
                else
                {
                    var alpha = Math.Clamp(outlineHits * invSubCount * outA, 0f, 1f);
                    pixels[idx] = outR;
                    pixels[idx + 1] = outG;
                    pixels[idx + 2] = outB;
                    pixels[idx + 3] = (byte)MathF.Round(alpha * 255f);
                }
            }
        }

        return ImageSource.FromPixels(GaugePixelWidth, GaugePixelHeight, pixels, GaugeDensity);
    }

    // Parallelogram points: (3,0) (13,0) (10,8) (0,8).
    private static bool InsideParallelogram(float x, float y)
    {
        if (y < 0f || y > 8f)
        {
            return false;
        }

        var slant = 3f - (3f * y / 8f);
        return x >= slant && x <= slant + 10f;
    }

    private static float DistanceToParallelogram(float x, float y)
    {
        var min = DistanceToSegment(x, y, 3f, 0f, 13f, 0f);
        min = MathF.Min(min, DistanceToSegment(x, y, 13f, 0f, 10f, 8f));
        min = MathF.Min(min, DistanceToSegment(x, y, 10f, 8f, 0f, 8f));
        return MathF.Min(min, DistanceToSegment(x, y, 0f, 8f, 3f, 0f));
    }

    private static float DistanceToSegment(float px, float py, float ax, float ay, float bx, float by)
    {
        var dx = bx - ax;
        var dy = by - ay;
        var lengthSquared = (dx * dx) + (dy * dy);
        var t = lengthSquared <= 0f ? 0f : Math.Clamp((((px - ax) * dx) + ((py - ay) * dy)) / lengthSquared, 0f, 1f);
        var cx = ax + (t * dx);
        var cy = ay + (t * dy);
        var ex = px - cx;
        var ey = py - cy;
        return MathF.Sqrt((ex * ex) + (ey * ey));
    }

    private static readonly string[] SmallCountLabels = CreateSmallCountLabels();

    private static string[] CreateSmallCountLabels()
    {
        var arr = new string[100];
        for (var i = 0; i < 99; i++)
        {
            arr[i] = i.ToString(CultureInfo.InvariantCulture);
        }

        arr[99] = "99+";
        return arr;
    }

    private static string FormatSmallCount(int count) =>
        count <= 0 ? SmallCountLabels[0] : count >= 99 ? SmallCountLabels[99] : SmallCountLabels[count];

    private static bool IsBlank(ReadOnlySpan<char> text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return false;
            }
        }

        return true;
    }
}
