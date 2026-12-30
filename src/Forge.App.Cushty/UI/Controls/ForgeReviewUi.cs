using System.Globalization;
using System.Runtime.CompilerServices;
using CushtyUI;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.App.Cushty.Models;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.UI.Cushty;

/// <summary>
/// The editable state of one review composer card in a code, diff or changes surface. The editor keeps the body across
/// renders; the range and side name the comment's coordinates in the file, not the document.
/// </summary>
public sealed class ForgeReviewComposerState
{
    public bool IsOpen { get; set; }
    public bool IsReadOnly { get; set; }
    public bool IsExistingDraft { get; set; }
    public bool IsBusy { get; set; }
    public long CommentId { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public ReviewCommentSide Side { get; set; }
    public int StartLine { get; set; }
    public int EndLine { get; set; }
    public string StatusText { get; set; } = string.Empty;
    public bool StatusIsError { get; set; }
    public string RangeLabelOverride { get; set; } = string.Empty;
    public string ReadOnlyBody { get; set; } = string.Empty;
    public TextEditor Editor { get; } = new() { Multiline = true };
    private string? cachedRangeLabel;
    private int cachedRangeStart = -1;
    private int cachedRangeEnd = -1;
    private ReviewCommentSide cachedRangeSide = ReviewCommentSide.Worktree;

    public void Close(bool clearBody = true)
    {
        IsOpen = false;
        IsReadOnly = false;
        IsExistingDraft = false;
        IsBusy = false;
        CommentId = 0;
        FilePath = string.Empty;
        Side = ReviewCommentSide.Worktree;
        StartLine = 0;
        EndLine = 0;
        StatusText = string.Empty;
        StatusIsError = false;
        RangeLabelOverride = string.Empty;
        ReadOnlyBody = string.Empty;
        cachedRangeLabel = null;
        cachedRangeStart = -1;
        cachedRangeEnd = -1;
        if (clearBody)
        {
            Editor.SetText(string.Empty);
        }
    }

    public string RangeLabel()
    {
        if (RangeLabelOverride.Length > 0)
        {
            return RangeLabelOverride;
        }

        if (cachedRangeLabel is not null
            && cachedRangeStart == StartLine
            && cachedRangeEnd == EndLine
            && cachedRangeSide == Side)
        {
            return cachedRangeLabel;
        }

        cachedRangeStart = StartLine;
        cachedRangeEnd = EndLine;
        cachedRangeSide = Side;
        cachedRangeLabel = ForgeReviewText.Position(StartLine, EndLine, Side);
        return cachedRangeLabel;
    }
}

public readonly record struct ForgeReviewActionCallbacks<TMessage>(
    TMessage OnSave,
    TMessage OnSend,
    TMessage OnDelete,
    TMessage OnCancel,
    TMessage OnSendFile,
    TMessage OnFocusChanged) where TMessage : struct;

public sealed class ForgeReviewCommentLabels
{
    public ForgeReviewCommentLabels(ReviewComment comment)
    {
        Marker = ForgeReviewText.MarkerLabel(comment);
        Status = ForgeReviewText.StatusText(comment);
        Meta = ForgeReviewText.RowMeta(comment);
        Reply = string.IsNullOrWhiteSpace(comment.ReplyVerdict) ? string.Empty : $"↳ {comment.ReplyText}";
        MarkerTooltip = ForgeReviewText.StatusText(comment) + " · " + comment.Body;
    }

    public string Marker { get; }
    public string Status { get; }
    public string Meta { get; }
    public string Reply { get; }
    public string MarkerTooltip { get; }
}

public static class ForgeReviewText
{
    private static readonly ConditionalWeakTable<ReviewComment, ForgeReviewCommentLabels> LabelCache = new();

    public static ForgeReviewCommentLabels LabelsOf(ReviewComment comment) =>
        LabelCache.GetValue(comment, static item => new ForgeReviewCommentLabels(item));

    public static string ComposerPlaceholder => Loc.Instance["review.editor.placeholder"];
    public static string ComposerAccessibilityLabel => Loc.Instance["review.editor.accessibilityLabel"];
    public static string SaveLabel => Loc.Instance["review.editor.save"];
    public static string SendLabel => Loc.Instance["review.editor.send"];
    public static string CancelLabel => Loc.Instance["automations.banner.cancel"];
    public static string CloseLabel => Loc.Instance["review.editor.close"];
    public static string DeleteLabel => Loc.Instance["files.delete"];

    public static string LineRange(int start, int end) =>
        start == end
            ? "L" + start.ToString(CultureInfo.InvariantCulture)
            : "L" + start.ToString(CultureInfo.InvariantCulture) + "–" + end.ToString(CultureInfo.InvariantCulture);

    public static string Position(int start, int end, ReviewCommentSide side)
    {
        if (start <= 0)
        {
            return side == ReviewCommentSide.Base ? Loc.Instance["review.panel.baseSide"] : string.Empty;
        }

        var range = LineRange(start, end > start ? end : start);
        return side == ReviewCommentSide.Base ? Loc.Instance.Format("review.panel.meta", Loc.Instance["review.panel.baseSide"], range) : range;
    }

    public static string StatusText(ReviewComment comment)
    {
        if (comment.IsDraft)
        {
            return Loc.Instance["review.draft"];
        }

        if (comment.IsResolved)
        {
            return Loc.Instance["review.resolved"];
        }

        return comment.State switch
        {
            ReviewCommentState.Dismissed => Loc.Instance["review.panel.state.dismissed"],
            ReviewCommentState.Disputed => Loc.Instance["review.panel.state.disputed"],
            ReviewCommentState.Awaiting => Loc.Instance["review.panel.state.awaiting"],
            _ => Loc.Instance["review.unresolved"],
        };
    }

    public static string RowMeta(ReviewComment comment)
    {
        var who = Loc.Instance[comment.Author == ReviewAuthor.Reviewer ? "review.panel.author.reviewer" : "review.panel.author.user"];
        var weight = comment.Severity switch
        {
            ReviewSeverity.Minor => Loc.Instance["review.panel.severity.minor"],
            ReviewSeverity.Major => Loc.Instance["review.panel.severity.major"],
            ReviewSeverity.Blocking => Loc.Instance["review.panel.severity.blocking"],
            _ => string.Empty,
        };
        return weight.Length > 0 ? who + " · " + weight : who;
    }

    public static string FullMeta(ReviewComment comment)
    {
        var status = comment.IsResolved
            ? Loc.Instance["review.resolved"]
            : Loc.Instance["review.unresolved"] + " · " + Loc.Instance[comment.Status == ReviewCommentStatus.Sent ? "review.sent" : "review.draft"];
        var parts = RowMeta(comment);
        if (comment.State == ReviewCommentState.Disputed)
        {
            parts += " · " + Loc.Instance["review.panel.state.disputed"];
        }
        else if (comment.State == ReviewCommentState.Awaiting)
        {
            parts += " · " + Loc.Instance["review.panel.state.awaiting"];
        }
        else if (comment.State == ReviewCommentState.Dismissed)
        {
            parts += " · " + Loc.Instance["review.panel.state.dismissed"];
        }

        return status + " · " + parts + " · " + Loc.Instance["review.editor.readOnly"];
    }

    public static string MarkerLabel(ReviewComment comment)
    {
        if (comment.Region is not null)
        {
            return Loc.Instance["review.panel.region"];
        }

        if (comment.IsReviewLevel)
        {
            return Loc.Instance["review.panel.reviewLevel"];
        }

        return Position(comment.NewLineStart, comment.NewLineEnd, comment.Side);
    }

    public static bool HasText(TextEditor editor)
    {
        var text = editor.Text;
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly string?[] SendFileLabelCache = new string?[128];
    private static string SendFileLabelLanguage = string.Empty;

    public static string SendFileLabel(int count)
    {
        var language = Loc.Instance.Language.Tag;
        if (!string.Equals(SendFileLabelLanguage, language, StringComparison.Ordinal))
        {
            Array.Clear(SendFileLabelCache);
            SendFileLabelLanguage = language;
        }

        if ((uint)count < (uint)SendFileLabelCache.Length && SendFileLabelCache[count] is { } cached)
        {
            return cached;
        }

        var label = Loc.Instance.Format("review.editor.sendFile", count.ToString(CultureInfo.InvariantCulture));
        if ((uint)count < (uint)SendFileLabelCache.Length)
        {
            SendFileLabelCache[count] = label;
        }

        return label;
    }

    public static int CountDrafts(IReadOnlyList<ReviewComment> comments)
    {
        var count = 0;
        for (var i = 0; i < comments.Count; i++)
        {
            if (comments[i].IsDraft)
            {
                count++;
            }
        }

        return count;
    }
}

public static class ForgeReviewUi
{
    public static readonly ElementId ComposerCardId = "review_composer_card";
    public static readonly ElementId RegionComposerCardId = "rich_region_composer_card";
    public static readonly ElementId ComposerBodyFieldId = "review_composer_body";
    public static readonly ElementId ComposerSaveButtonId = "review_composer_save";
    public static readonly ElementId ComposerSendButtonId = "review_composer_send";
    public static readonly ElementId ComposerDeleteButtonId = "review_composer_delete";
    public static readonly ElementId ComposerCancelButtonId = "review_composer_cancel";
    public static readonly ElementId SendFileButtonId = "review_send_file";

    /// <summary>
    /// The marker strip: one chip per comment on the file, in line order. Drafts and open comments carry the brand tint;
    /// closed comments stay quiet. A chip opens its comment (draft to edit, stored read-only) and reveals its line.
    /// </summary>
    public static string LostTooltip => Loc.Instance["review.editor.lost"];

    public static void RenderForgeReviewMarkers<TMessage>(
        this Ui<TMessage> ui,
        IReadOnlyList<ReviewComment> comments,
        long activeCommentId,
        Func<long, TMessage> onOpen,
        IReadOnlySet<long>? lostIds = null) where TMessage : struct
    {
        if (comments.Count == 0)
        {
            return;
        }

        var p = ui.Palette();
        using (ui.Row(id: "review_markers_strip", label: Loc.Instance["review.markers.label"])
            .FillWidth()
            .Pad(new Edges(8f, 4f, 8f, 4f))
            .Gap(4f)
            .Fill(p.SurfaceSubtle)
            .BorderBottom(1f, p.Border)
            .Wrap(true)
            .ItemsCenter())
        {
            for (var i = 0; i < comments.Count; i++)
            {
                var comment = comments[i];
                var labels = ForgeReviewText.LabelsOf(comment);
                var label = labels.Marker;
                var isActive = comment.Id == activeCommentId;
                var isDraft = comment.IsDraft;
                var isLost = isDraft && lostIds is not null && lostIds.Contains(comment.Id);
                var isClosed = !isDraft && !comment.IsOpen;
                var dotColor = isLost
                    ? p.StatusError
                    : isClosed
                        ? p.TextMuted
                        : isDraft
                            ? p.BrandAction
                            : p.StatusWarning;
                using (ui.Row(id: (comment.Id * 8) + 1, role: Role.Button, label: label)
                    .Height(24f)
                    .MinWidth(24f)
                    .PadX(6f)
                    .Gap(4f)
                    .Radius(ForgeMetrics.RadiusPill)
                    .Fill(isActive ? p.BrandTintStrong : isDraft ? p.BrandTint : p.SurfaceInput)
                    .Border(1f, isActive || isDraft ? p.BrandTintBorder : p.Border)
                    .HoverFill(p.SurfaceHover)
                    .Cursor(PointerCursor.Pointer)
                    .ItemsCenter()
                    .OnClick(onOpen(comment.Id))
                    .Tooltip(isLost ? LostTooltip : labels.MarkerTooltip))
                {
                    ui.Box().Size(6f).Radius(3f).Fill(dotColor);
                    ui.Text(label)
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(isLost ? p.StatusError : isClosed ? p.TextMuted : isActive ? p.BrandAction : p.TextPrimary);
                    if (isDraft)
                    {
                        ui.Text(Loc.Instance["review.draft"])
                            .FontSize(10f)
                            .TextColor(p.BrandAction);
                    }

                    if (isLost)
                    {
                        ui.Text(Loc.Instance["review.marker.expired"])
                            .FontSize(10f)
                            .TextColor(p.StatusError);
                    }
                }
            }
        }
    }

    /// <summary>
    /// The composer card shared by the code editor, the diff tab and the changes document. In read-only mode (a stored
    /// comment) the body cannot be edited and only 关闭 is offered, matching the desktop overlay's read-only card.
    /// </summary>
    public static void RenderForgeReviewComposer<TMessage>(
        this Ui<TMessage> ui,
        ForgeReviewComposerState composer,
        in ForgeReviewActionCallbacks<TMessage> cb) where TMessage : struct
    {
        if (!composer.IsOpen)
        {
            return;
        }

        var p = ui.Palette();
        using (ui.Column(id: ComposerCardId)
            .FillWidth()
            .Pad(10f)
            .Gap(6f)
            .Fill(p.CardBg)
            .Border(1f, p.BorderStrong)
            .Radius(6f)
            .Shadow(p.ShadowCard)
            .KeepsFocus()
            .OnKey(Keys.Escape, cb.OnCancel)
            .OnFocusChange(cb.OnFocusChanged))
        {
            using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
            {
                ui.Text(composer.RangeLabel())
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(composer.IsReadOnly ? p.TextSecondary : p.BrandAction);
                if (composer.IsExistingDraft && !composer.IsReadOnly)
                {
                    ui.Text(Loc.Instance["review.draft"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted);
                }

                ui.Spacer();
                if (composer.IsBusy)
                {
                    ui.Text(Loc.Instance["review.marker.busy"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted);
                }
            }

            if (composer.IsReadOnly)
            {
                using (ui.Column(id: "review_composer_readonly_body")
                    .FillWidth()
                    .MinHeight(40f)
                    .MaxHeight(160f)
                    .Pad(new Edges(8f, 6f, 8f, 6f))
                    .Radius(ForgeMetrics.RadiusControl)
                    .Fill(p.SurfaceSubtle)
                    .Border(1f, p.Border)
                    .ScrollY()
                    .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                    .Selectable(true))
                {
                    ui.Text(composer.ReadOnlyBody)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextSecondary)
                        .Wrap();
                }
            }
            else
            {
                RenderedTextInputs.Editor<TMessage>(ComposerBodyFieldId, composer.Editor);
                ui.TextField(
                        composer.Editor,
                        ForgeReviewText.ComposerPlaceholder,
                        id: ComposerBodyFieldId,
                        label: ForgeReviewText.ComposerAccessibilityLabel)
                    .FillWidth()
                    .MinHeight(56f)
                    .MaxHeight(160f)
                    .Pad(new Edges(8f, 6f, 8f, 6f))
                    .Radius(ForgeMetrics.RadiusControl)
                    .Fill(p.SurfaceInput)
                    .Border(1f, composer.StatusIsError ? p.StatusErrorEdge : p.Border)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(p.TextPrimary)
                    .OnKey(Keys.Escape, cb.OnCancel);
            }

            if (composer.StatusText.Length > 0)
            {
                ui.Text(composer.StatusText)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(composer.StatusIsError ? p.StatusError : p.TextMuted)
                    .Wrap();
            }

            using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
            {
                ui.Spacer();
                if (composer.IsReadOnly)
                {
                    ui.ForgeButton(
                        ForgeReviewText.CloseLabel,
                        cb.OnCancel,
                        tier: ForgeButtonTier.Outlined,
                        size: ForgeButtonSize.Small,
                        id: ComposerCancelButtonId);
                }
                else
                {
                    if (composer.IsExistingDraft)
                    {
                        ui.ForgeButton(
                            ForgeReviewText.DeleteLabel,
                            cb.OnDelete,
                            tier: ForgeButtonTier.Flat,
                            size: ForgeButtonSize.Small,
                            disabled: composer.IsBusy,
                            id: ComposerDeleteButtonId);
                    }

                    ui.ForgeButton(
                        ForgeReviewText.CancelLabel,
                        cb.OnCancel,
                        tier: ForgeButtonTier.Flat,
                        size: ForgeButtonSize.Small,
                        disabled: composer.IsBusy,
                        id: ComposerCancelButtonId);
                    var hasBody = ForgeReviewText.HasText(composer.Editor);
                    ui.ForgeButton(
                        ForgeReviewText.SaveLabel,
                        cb.OnSave,
                        tier: ForgeButtonTier.Outlined,
                        size: ForgeButtonSize.Small,
                        disabled: composer.IsBusy || !hasBody,
                        id: ComposerSaveButtonId);
                    ui.ForgeButton(
                        ForgeReviewText.SendLabel,
                        cb.OnSend,
                        tier: ForgeButtonTier.Primary,
                        size: ForgeButtonSize.Small,
                        disabled: composer.IsBusy || !hasBody,
                        id: ComposerSendButtonId);
                }
            }
        }
    }

    /// <summary>
    /// The composer a rich preview shows once a region is selected (old RegionCommentView):
    /// title, selection description, body field, save/send with a receipt line.
    /// </summary>
    public static void RenderForgeRegionComposer<TMessage>(
        this Ui<TMessage> ui,
        ForgeReviewComposerState composer,
        in ForgeReviewActionCallbacks<TMessage> cb) where TMessage : struct
    {
        if (!composer.IsOpen)
        {
            return;
        }

        var p = ui.Palette();
        using (ui.Column(id: RegionComposerCardId)
            .FillWidth()
            .Pad(10f)
            .Gap(6f)
            .Fill(p.CardBg)
            .Border(1f, p.BorderStrong)
            .Radius(6f)
            .Shadow(p.ShadowCard)
            .KeepsFocus()
            .OnKey(Keys.Escape, cb.OnCancel)
            .OnFocusChange(cb.OnFocusChanged))
        {
            using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
            {
                ui.Text(Loc.Instance["files.preview.region.title"])
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .UiBold()
                    .TextColor(p.TextPrimary)
                    .Grow()
                    .MinWidth(0f);
                if (composer.IsBusy)
                {
                    ui.Text(Loc.Instance["review.marker.busy"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted);
                }

                ui.ForgeButton(
                    Loc.Instance["files.preview.region.cancel"],
                    cb.OnCancel,
                    tier: ForgeButtonTier.Flat,
                    size: ForgeButtonSize.Compact,
                    disabled: composer.IsBusy,
                    id: "region-cancel");
            }

            ui.Text(composer.RangeLabel())
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted)
                .Ellipsis()
                .Tooltip(composer.RangeLabel());

            RenderedTextInputs.Editor<TMessage>("region-body", composer.Editor, editable: !composer.IsReadOnly);
            ui.TextField(
                    composer.Editor,
                    Loc.Instance["files.preview.region.placeholder"],
                    id: "region-body",
                    label: Loc.Instance["files.preview.region.placeholder"])
                .FillWidth()
                .MinHeight(56f)
                .MaxHeight(160f)
                .Pad(new Edges(8f, 6f, 8f, 6f))
                .Radius(ForgeMetrics.RadiusControl)
                .Fill(p.SurfaceInput)
                .Border(1f, composer.StatusIsError ? p.StatusErrorEdge : p.Border)
                .FontSize(ForgeMetrics.FontSizeBase)
                .TextColor(p.TextPrimary)
                .OnKey(Keys.Escape, cb.OnCancel);

            if (composer.StatusText.Length > 0)
            {
                ui.Text(composer.StatusText)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(composer.StatusIsError ? p.StatusError : p.TextMuted)
                    .Wrap();
            }

            using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
            {
                var hasBody = composer.Editor.Text.Length > 0 && !composer.Editor.Text.IsWhiteSpace();
                ui.ForgeButton(
                    Loc.Instance["files.preview.region.save"],
                    cb.OnSave,
                    tier: ForgeButtonTier.Outlined,
                    size: ForgeButtonSize.Compact,
                    disabled: composer.IsBusy || !hasBody,
                    id: "region-save");
                ui.ForgeButton(
                    Loc.Instance["files.preview.region.send"],
                    cb.OnSend,
                    tier: ForgeButtonTier.Primary,
                    size: ForgeButtonSize.Compact,
                    disabled: composer.IsBusy || !hasBody,
                    id: "region-send");
            }
        }
    }

    /// <summary>
    /// One inline comment card on a diff line or in the changes document. The edit button opens the comment popup;
    /// drafts additionally offer send and delete icon actions.
    /// </summary>
    public static void RenderForgeReviewCard<TMessage>(
        this Ui<TMessage> ui,
        ReviewComment comment,
        long activeCommentId,
        Func<long, TMessage> onOpen,
        Func<long, TMessage> onSend,
        Func<long, TMessage> onDelete,
        bool lost = false,
        ForgeReviewInlineControl<TMessage>? inlineControl = null) where TMessage : struct
    {
        var p = ui.Palette();
        var labels = ForgeReviewText.LabelsOf(comment);
        var isActive = comment.Id == activeCommentId;
        var isDraft = comment.IsDraft;
        var isLost = lost && isDraft;
        var isClosed = !isDraft && !comment.IsOpen;
        var card = ui.Column(id: (comment.Id * 16) + 2)
            .FillWidth()
            .Pad(new Edges(10f, 6f, 10f, 7f))
            .Gap(3f)
            .Fill(isActive ? p.BrandTint : p.CardBg)
            .Border(1f, isDraft || isActive ? p.BrandTintBorder : p.Border)
            .Radius(ForgeMetrics.RadiusSm);
        if (inlineControl is not null)
        {
            card.Control(inlineControl, default).ClickPart(ForgeReviewParts.Background);
        }

        using (card)
        {
            using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
            {
                ui.Text(labels.Marker)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(comment.Side == ReviewCommentSide.Base ? p.StatusInfo : p.BrandAction);
                ui.Text(labels.Status)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(isClosed ? p.TextMuted : isDraft ? p.BrandAction : p.TextSecondary);
                ui.Text(labels.Meta)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextSecondary);
                if (isLost)
                {
                    ui.Text(Loc.Instance["review.marker.lost"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.StatusError)
                        .Tooltip(LostTooltip);
                }
                else if (comment.Stale)
                {
                    ui.Text(Loc.Instance["review.panel.stale"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.StatusWarning)
                        .Tooltip(Loc.Instance["review.panel.staleTitle"]);
                }

                ui.Spacer();
                using (ui.Row().Gap(ForgeMetrics.IconButtonGapSmall).ItemsCenter())
                {
                    var edit = ui.ForgeIconButton(
                        ForgeIcons.Edit,
                        Loc.Instance["review.panel.edit"],
                        onOpen(comment.Id),
                        size: ForgeIconButtonSize.Small,
                        tooltip: Loc.Instance["review.panel.edit"],
                        id: (comment.Id * 16) + 6,
                        keepsFocus: true);
                    if (inlineControl is not null)
                    {
                        edit.ClickPart(ForgeReviewParts.Open);
                    }

                    if (isDraft)
                    {
                        var send = ui.ForgeIconButton(
                            ForgeIcons.Send,
                            Loc.Instance["review.panel.send"],
                            onSend(comment.Id),
                            size: ForgeIconButtonSize.Small,
                            disabled: isLost,
                            tooltip: isLost ? LostTooltip : Loc.Instance["review.panel.send.tip"],
                            id: (comment.Id * 16) + 3,
                            keepsFocus: true);
                        var delete = ui.ForgeIconButton(
                            ForgeIcons.Trash,
                            Loc.Instance["review.panel.delete"],
                            onDelete(comment.Id),
                            size: ForgeIconButtonSize.Small,
                            tooltip: Loc.Instance["review.panel.delete"],
                            id: (comment.Id * 16) + 4,
                            keepsFocus: true);
                        if (inlineControl is not null)
                        {
                            send.ClickPart(ForgeReviewParts.Send);
                            delete.ClickPart(ForgeReviewParts.Delete);
                            if (isLost)
                            {
                                send.HitTest(false);
                            }
                        }
                    }
                }
            }

            using (ui.Row(id: (comment.Id * 16) + 5).FillWidth())
            {
                ui.Text(comment.Body)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(isClosed ? p.TextSecondary : p.TextPrimary)
                    .Wrap()
                    .Grow()
                    .MinWidth(0f);
            }

            if (!string.IsNullOrWhiteSpace(comment.ReplyVerdict))
            {
                ui.Text(labels.Reply)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Wrap();
            }
        }
    }
}
