using Forge.Abstractions;
using Forge.App.ViewModels;
using System.Globalization;

namespace Forge.App.Localization;

internal static partial class SessionStrings
{
    /// <summary>
    /// The display names of an interjection's attachments, joined in the language of the moment: a file's own name (its
    /// media type when it has none), an inlined text file's name, and the image placeholder for an image.
    /// </summary>
    private sealed class AttachmentNames(IReadOnlyList<ContentBlock> attachments)
    {
        public override string ToString()
        {
            var names = new string[attachments.Count];
            for (var index = 0; index < names.Length; index++)
            {
                names[index] = attachments[index] switch
                {
                    FileBlock file => string.IsNullOrWhiteSpace(file.Name) ? file.MediaType : file.Name,
                    TextBlock block when Forge.Core.Storage.TextAttachment.TryParse(block.Text, out var name, out _) => name,
                    _ => SessionComposerAttachmentImage,
                };
            }

            return string.Join(SessionComposerAttachmentSeparator, names);
        }
    }

    public static string ComposerModelsFetched(int count) =>
        SessionComposerModelsFetched(TextFormat.Number(count));

    /// <summary>How many picked <c>@</c> mentions the composer draft carries.</summary>
    public static string ComposerPickedMentions(int count) =>
        SessionComposerPickedMentions(TextFormat.Number(count));

    /// <summary>The hint pill of an active template placeholder session.</summary>
    public static string ComposerSlotHint(int index, int count) =>
        SessionComposerSlotHint(TextFormat.Number(index), TextFormat.Number(count));

    public static string ComposerEffortName(ThinkingEffort effort) => Loc.Instance[effort switch
    {
        ThinkingEffort.Minimal => Keys.SessionComposerEffortMinimal,
        ThinkingEffort.Low => Keys.SessionComposerEffortLow,
        ThinkingEffort.Medium => Keys.SessionComposerEffortMedium,
        ThinkingEffort.High => Keys.SessionComposerEffortHigh,
        ThinkingEffort.XHigh => Keys.SessionComposerEffortXhigh,
        ThinkingEffort.Max => Keys.SessionComposerEffortMax,
        _ => Keys.SessionComposerEffortOff,
    }];

    /// <summary>
    /// The step's name for a narrow label - the model picker's reasoning capsule, where a seventh of the row is all a segment
    /// gets. Only XHigh differs ("Extra high" does not fit); every roomier surface keeps <see cref="ComposerEffortName"/>.
    /// </summary>
    public static string ComposerEffortTickName(ThinkingEffort effort) => effort == ThinkingEffort.XHigh
        ? SessionComposerEffortXhighCompact
        : ComposerEffortName(effort);

    /// <summary>
    /// The price line on a model picker row: input and output price per million tokens, then the context window, e.g.
    /// "每百万 $0.15 / $0.6 · 1M". Whatever is unknown is left out rather than shown as zero; nothing known gives an empty
    /// string, and the row then shows no line at all.
    /// </summary>
    public static string ComposerModelMeta(ModelMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var price = metadata.Pricing is { } pricing && (pricing.Input > 0 || pricing.Output > 0)
            ? SessionComposerModelPrice(Amount(pricing.Input), Amount(pricing.Output))
            : string.Empty;
        var window = metadata.ContextWindow is { } tokens && tokens > 0 ? Window(tokens) : string.Empty;
        return price.Length == 0 ? window
            : window.Length == 0 ? price
            : price + " · " + window;
    }

    /// <summary>A price with no trailing zeros: 0.15, 0.6, 15.</summary>
    private static string Amount(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>A context window in the compact form the instruments use: 200k, 1M, 1.5M.</summary>
    private static string Window(int tokens) => tokens switch
    {
        >= 1_000_000 => (tokens / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (tokens / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => tokens.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// The notice of a delivered interjection. Text only: "插话：<text>". Attachments only: "插话：2 个附件（a.png、report.pdf）",
    /// an image without a name reading as "图片". Text and attachments: the text plus the attachment count. The names are
    /// resolved when the notice renders, so the placeholder follows a language switch.
    /// </summary>
    public static LocText SessionComposerInterjectedNoticeText(string text, IReadOnlyList<ContentBlock> attachments)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        // The notice is one line on the turn card, not the message's archive: an interjection can be a receipt another
        // session handed back (thousands of characters), so its words are capped the way the steered note caps its
        // instruction. The full text stays on the notice's own hover (the view model carries it) and with the chip's
        // tooltip while it waits - once delivered, the card is where the words live.
        var shown = string.IsNullOrWhiteSpace(text) ? text : ToolRowViewModel.Compact(text, 160);
        if (attachments.Count == 0)
        {
            return SessionComposerInterjectedNoticeText(shown);
        }

        return string.IsNullOrWhiteSpace(text)
            ? SessionComposerInterjectedAttachmentsText(attachments.Count, new AttachmentNames(attachments))
            : SessionComposerInterjectedTextAttachmentsText(attachments.Count, shown);
    }

    /// <summary>
    /// The same notice once the request was tried more than once: the attempts and the waiting are the part a user cannot see
    /// anywhere else (a retried turn and an instant failure look identical on the card).
    /// </summary>
    public static LocText TurnFailedRetried(string message, int retries, TimeSpan wait) =>
        TurnFailedRetriedText(message, retries, (int)Math.Round(wait.TotalSeconds));

    /// <summary>The notice shown after the context was compacted.</summary>
    public static LocText Compacted(int before, int after) => TurnCompactedText(TextFormat.Number(before), TextFormat.Number(after));

    public static LocText CacheRewriteBody(long tokens) => TurnCacheRewriteBodyText(TextFormat.Number(tokens));

    /// <param name="session">The session whose role changed - the one the user acted on.</param>
    /// <param name="becameRoot">True for a promotion, false for a demotion.</param>
    public static LocText RoleChangedToastBody(string session, bool becameRoot) =>
        new(becameRoot ? Keys.SessionRoleChangedRoot : Keys.SessionRoleChangedAgent, [session]);

    /// <summary>
    /// "→ 已投递给「Agent会话」#7" / "→ Delivered to \"Agent session\" #7": the mark the user's bubble wears once the message
    /// it carried was delivered to a session it pointed at. The number is the dispatch number and the receipt opens with it.
    /// </summary>
    public static string MentionDelivered(string target, long dispatch) =>
        SessionMentionsDelivered(LocText.Literal(target), TextFormat.Id(dispatch));

    /// <summary>
    /// "已投递给「Agent会话」#7 · 看一下 build 日志" / "Delivered to \"Agent session\" #7 · look at the build log": a delivery
    /// call's row - the target, the dispatch number the receipt opens with, and the first line of what was sent.
    /// </summary>
    public static string MentionsRow(string target, long dispatch, string digest) =>
        SessionMentionsRow(LocText.Literal(target), TextFormat.Id(dispatch), LocText.Literal(digest));

    /// <summary>
    /// "未投递：本轮没有把消息发给「X」…" / "Not delivered: nothing was sent to \"X\" in this turn…": the line a turn ends with
    /// when the user pointed at a session and the model delivered nothing. Nothing is sent on the model's behalf.
    /// </summary>
    public static LocText MentionsNotDelivered(string target) =>
        SessionMentionsNotDeliveredText(LocText.Literal(target));

    /// <summary>The round marker of the meta line under a main-session user message: <c>第 2 轮</c> / <c>Turn 2</c>.</summary>
    public static string UserTurnRound(int round) =>
        TurnUserRound(TextFormat.Number(round));

    /// <summary>
    /// <c>probe/kimi-k2:high · 运行中 1m 20s</c>: the model line above a sub-agent round's task bubble - the reference the
    /// round-end row prints, then the round's own clock. The clock says "running" while the round runs and how long it took
    /// once it ended; an unknown side reads <see cref="TextFormat.None"/> like every other blank reading.
    /// </summary>
    public static string TurnHeaderLine(string model, string elapsed, bool running) =>
        model + " · " + (running ? TurnHeaderRunning(elapsed) : TurnHeaderElapsed(elapsed));

    /// <summary>One word for how the turn ended, for the divider's line and tooltip.</summary>
    public static string TurnStatusText(TurnEndStatus status) =>
        Loc.Instance[status switch
        {
            TurnEndStatus.Stopped => Keys.TurnStatusStopped,
            TurnEndStatus.Failed => Keys.TurnStatusFailed,
            TurnEndStatus.Limit => Keys.TurnStatusLimit,
            _ => Keys.TurnStatusCompleted,
        }];

    /// <summary><c>SubAgents 历史 (3)</c>: the dropdown button of the finished sub-agents.</summary>
    public static string FinishedAgentsMenu(int count) =>
        SubagentFinishedMenu(TextFormat.Number(count));

    /// <summary>The steered note of a sub-agent; inflects on the number of dropped calls.</summary>
    public static LocText SubAgentSteeredNote(int droppedToolCalls) =>
        SubagentSteeredNoteText(droppedToolCalls);

    /// <summary>The status note of a sub-agent with a follow-up instruction waiting.</summary>
    public static LocText SubAgentFollowUpNote(int pending) =>
        SubagentFollowUpNoteText(TextFormat.Number(pending));

    /// <summary>The heading of one synthetic receipt notice: <c>↳ Shell 完成</c>, <c>! Worker 运行中</c>.</summary>
    public static LocText SyntheticHeading(string mark, LocText actor, LocText status) =>
        SessionSyntheticHeadingText(mark, actor, status);

    public static LocText SyntheticShellActor() => SessionSyntheticActorShellText();

    public static LocText SyntheticScriptActor() => SessionSyntheticActorScriptText();

    public static LocText SyntheticSubagentActor() => SessionSyntheticActorSubagentText();

    public static LocText SyntheticNoticeActor() => SessionSyntheticActorNoticeText();

    public static LocText SyntheticStatusCompleted() => SessionSyntheticStatusCompletedText();

    public static LocText SyntheticStatusFailed() => SessionSyntheticStatusFailedText();

    public static LocText SyntheticStatusCancelled() => SessionSyntheticStatusCancelledText();

    public static LocText SyntheticStatusRunning() => SessionSyntheticStatusRunningText();

    /// <summary><c>↳ 会话回复 #7 · 来自 Agent会话</c>: the heading of one session-to-session reply receipt.</summary>
    public static LocText SyntheticSessionReply(string mark, string dispatch, string from) =>
        SessionSyntheticSessionReplyText(mark, dispatch, LocText.Literal(from));

}