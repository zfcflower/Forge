using System.Globalization;
using System.Runtime.CompilerServices;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.App.Models;
using Forge.App.UI.Theme;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Controls;

/// <summary>
/// The editable state of one review composer card in a code, diff or changes surface. The editor keeps the body across
/// renders; the range and side name the comment's coordinates in the file, not the document. A composer only ever edits
/// a draft (new or stored): a stored sent comment is read in its inline card under the line, never in a popup.
/// </summary>
public sealed class ForgeReviewComposerState
{
    public bool IsOpen { get; set; }
    public bool IsExistingDraft { get; set; }
    public bool IsBusy { get; set; }
    public long CommentId { get; set; }

    /// <summary>
    /// The comment this surface shows as active: the inline card under its line carries the active tint. A composer that
    /// edits a draft names that draft; a comment revealed from the review panel names itself even while a composer for
    /// another comment stays open. Closing the composer clears it.
    /// </summary>
    public long ActiveCommentId { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public ReviewCommentSide Side { get; set; }
    public int StartLine { get; set; }
    public int EndLine { get; set; }
    public string StatusText { get; set; } = string.Empty;
    public bool StatusIsError { get; set; }
    public string RangeLabelOverride { get; set; } = string.Empty;
    public TextEditor Editor { get; } = new() { Multiline = true };
    private string? cachedRangeLabel;
    private int cachedRangeStart = -1;
    private int cachedRangeEnd = -1;
    private ReviewCommentSide cachedRangeSide = ReviewCommentSide.Worktree;

    public void Close(bool clearBody = true)
    {
        IsOpen = false;
        IsExistingDraft = false;
        IsBusy = false;
        CommentId = 0;
        ActiveCommentId = 0;
        FilePath = string.Empty;
        Side = ReviewCommentSide.Worktree;
        StartLine = 0;
        EndLine = 0;
        StatusText = string.Empty;
        StatusIsError = false;
        RangeLabelOverride = string.Empty;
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

/// <summary>
/// What one inline review card can ask its surface to do, each action naming the comment it applies to. The card shows
/// only the icons that fit the comment's state: a draft edits, sends and deletes, a sent open comment is resolved or
/// dismissed, a disputed one accepts the push back or upholds, an awaiting one hands back, and a closed one offers
/// nothing.
/// </summary>
public readonly record struct ForgeReviewCardActions<TMessage>(
    Func<long, TMessage> OnOpen,
    Func<long, TMessage> OnSend,
    Func<long, TMessage> OnDelete,
    Func<long, TMessage> OnResolve,
    Func<long, TMessage> OnDismiss,
    Func<long, TMessage> OnAcceptPushBack,
    Func<long, TMessage> OnUphold,
    Func<long, TMessage> OnAnswer) where TMessage : struct;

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

    public static string LostTooltip => Loc.Instance["review.editor.lost"];

    /// <summary>
    /// The composer card shared by the code editor, the diff tab and the changes document: the editable box of one
    /// draft comment (new or stored).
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
                    .TextColor(p.BrandAction);
                if (composer.IsExistingDraft)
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
                .OnKey(Keys.Escape, cb.OnCancel)
                .OnContextMenuCommand(ForgeTextContextMenu.EditableCommand(
                    composer.Editor,
                    ComposerBodyFieldId,
                    editable: true));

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

            RenderedTextInputs.Editor<TMessage>("region-body", composer.Editor);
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
                .OnKey(Keys.Escape, cb.OnCancel)
                .OnContextMenuCommand(ForgeTextContextMenu.EditableCommand(
                    composer.Editor,
                    "region-body",
                    editable: true));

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
    /// One inline comment card on a diff line or in the changes document: marker, status, body, reply and the action
    /// icons that fit the comment's state.
    /// </summary>
    public static void RenderForgeReviewCard<TMessage>(
        this Ui<TMessage> ui,
        ReviewComment comment,
        long activeCommentId,
        in ForgeReviewCardActions<TMessage> actions,
        bool lost = false,
        ForgeReviewInlineControl<TMessage>? inlineControl = null) where TMessage : struct
    {
        var p = ui.Palette();
        var labels = ForgeReviewText.LabelsOf(comment);
        var isActive = comment.Id == activeCommentId;
        var isDraft = comment.IsDraft;
        var isLost = lost && isDraft;
        var isClosed = !isDraft && !comment.IsOpen;
        var isPlainOpen = !isDraft && comment.IsOpen && comment.Status == ReviewCommentStatus.Sent && comment.State == ReviewCommentState.None;
        var isDisputed = !isDraft && comment.IsOpen && comment.State == ReviewCommentState.Disputed;
        var isAwaiting = !isDraft && comment.IsOpen && comment.State == ReviewCommentState.Awaiting;
        inlineControl?.ClearParts();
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
                    if (isDraft)
                    {
                        RenderCardAction(
                            ui,
                            ForgeReviewParts.Open,
                            ForgeIcons.Edit,
                            Loc.Instance["review.panel.edit"],
                            Loc.Instance["review.panel.edit"],
                            actions.OnOpen(comment.Id),
                            (comment.Id * 16) + 6,
                            false,
                            inlineControl);
                        RenderCardAction(
                            ui,
                            ForgeReviewParts.Send,
                            ForgeIcons.Send,
                            Loc.Instance["review.panel.send"],
                            isLost ? LostTooltip : Loc.Instance["review.panel.send.tip"],
                            actions.OnSend(comment.Id),
                            (comment.Id * 16) + 3,
                            isLost,
                            inlineControl);
                        RenderCardAction(
                            ui,
                            ForgeReviewParts.Delete,
                            ForgeIcons.Trash,
                            Loc.Instance["review.panel.delete"],
                            Loc.Instance["review.panel.delete"],
                            actions.OnDelete(comment.Id),
                            (comment.Id * 16) + 4,
                            false,
                            inlineControl);
                    }
                    else if (isPlainOpen)
                    {
                        RenderCardAction(
                            ui,
                            ForgeReviewParts.Resolve,
                            ForgeIcons.Check,
                            Loc.Instance["review.panel.resolve"],
                            Loc.Instance["review.panel.resolve"],
                            actions.OnResolve(comment.Id),
                            (comment.Id * 16) + 7,
                            false,
                            inlineControl);
                        RenderCardAction(
                            ui,
                            ForgeReviewParts.Dismiss,
                            ForgeIcons.Close,
                            Loc.Instance["review.panel.dismiss"],
                            Loc.Instance["review.panel.dismiss"],
                            actions.OnDismiss(comment.Id),
                            (comment.Id * 16) + 8,
                            false,
                            inlineControl);
                    }
                    else if (isDisputed)
                    {
                        RenderCardAction(
                            ui,
                            ForgeReviewParts.AcceptPushBack,
                            ForgeIcons.Check,
                            Loc.Instance["review.panel.acceptPushBack"],
                            Loc.Instance["review.panel.acceptPushBack.tip"],
                            actions.OnAcceptPushBack(comment.Id),
                            (comment.Id * 16) + 9,
                            false,
                            inlineControl);
                        RenderCardAction(
                            ui,
                            ForgeReviewParts.Uphold,
                            ForgeIcons.Undo,
                            Loc.Instance["review.panel.uphold"],
                            Loc.Instance["review.panel.uphold.tip"],
                            actions.OnUphold(comment.Id),
                            (comment.Id * 16) + 10,
                            false,
                            inlineControl);
                    }
                    else if (isAwaiting)
                    {
                        RenderCardAction(
                            ui,
                            ForgeReviewParts.Answer,
                            ForgeIcons.Send,
                            Loc.Instance["review.panel.answer"],
                            Loc.Instance["review.panel.answer.tip"],
                            actions.OnAnswer(comment.Id),
                            (comment.Id * 16) + 11,
                            false,
                            inlineControl);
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

    private static void RenderCardAction<TMessage>(
        Ui<TMessage> ui,
        int part,
        VectorPath icon,
        string label,
        string tooltip,
        TMessage message,
        long elementId,
        bool disabled,
        ForgeReviewInlineControl<TMessage>? inlineControl) where TMessage : struct
    {
        if (inlineControl is not null)
        {
            inlineControl.Bind(part, message);
        }

        var button = ui.ForgeIconButton(
            icon,
            label,
            message,
            size: ForgeIconButtonSize.Small,
            disabled: disabled,
            tooltip: tooltip,
            id: elementId,
            keepsFocus: true);
        if (inlineControl is not null)
        {
            button.ClickPart(part);
            if (disabled)
            {
                button.HitTest(false);
            }
        }
    }
}
