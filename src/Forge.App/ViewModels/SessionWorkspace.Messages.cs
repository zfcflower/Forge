using System.Collections.ObjectModel;
using System.Text;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.Core.Agents;

namespace Forge.App.ViewModels;

/// <summary>
/// The session-messaging half of a session tab: the <c>@</c> session mentions that authorize delivery, the revocable marks
/// above the input, running a message another session delivered, and showing the receipt that comes back.
/// <para>A tab is the initiator when the user sends a message carrying a picked session mention, and the target when
/// <c>message_session</c> picks it; both run in their own tabs. A receipt is that session's next task: an idle tab runs it
/// at once, a busy one queues it behind the turn in flight, and only a tab without a live runtime leaves it to the store.</para>
/// </summary>
internal sealed partial class SessionWorkspaceViewModel
{
    /// <summary>Replaced by the shell whenever a session of this tree appears, disappears or is renamed.</summary>
    private IReadOnlyList<SessionMentionTarget> sessionMentionTargets = [];

    /// <summary>Replaces the <c>@</c> picker's session group; a popup already open on a mention token refills at once.</summary>
    internal void SetSessionMentionTargets(IReadOnlyList<SessionMentionTarget> targets)
    {
        sessionMentionTargets = targets ?? [];
        Composer.SetSessionMentions(sessionMentionTargets);
    }

    /// <summary>
    /// Runs one turn of this tab for a message another session delivered (<c>message_session</c>). It goes through the same
    /// automation path every programmatic turn uses: the transcript shows it with its origin, the checkpoint and the metrics
    /// row are this session's own, and the answer is what the caller writes into the receipt. Null when the tab is busy -
    /// the caller keeps waiting, a delivery is queued, never refused.
    /// <para><paramref name="stop"/> is the delivery's own stop token (the root's stop): it has to reach the turn, otherwise the
    /// initiator reads "已停止" while the target keeps working through the answer.</para>
    /// </summary>
    internal Task<SessionTurnOutcome?> RunDeliveredTurnAsync(string message, string fromName, CancellationToken stop = default) =>
        RunDeliveredTurnAsync(message, fromName, null, stop);

    internal async Task<SessionTurnOutcome?> RunDeliveredTurnAsync(
        string message,
        string fromName,
        string? fromSessionId,
        CancellationToken stop = default)
    {
        if (disposed || isReadOnlyView || runtime is null || HasActiveTurn || !IsAutomationIdle)
        {
            return null;
        }

        var previous = Transcript.Current;
        var result = await RunAutomationTurnCoreAsync(
                message,
                AgentSessionStrings.AgentSessionDeliveryFromText(fromName),
                agent: null,
                fromSessionId is { Length: > 0 } ? SessionReplies.OriginNote(fromSessionId) : null,
                stop)
            .ConfigureAwait(true);
        var card = Transcript.Current;
        var ran = !ReferenceEquals(card, previous) && card is not null;
        var report = ran ? LastTextOf(card!) : string.Empty;
        var (status, reason) = result.Status switch
        {
            MailboxStatus.Completed => (SessionReplyStatus.Completed, (string?)null),
            MailboxStatus.TurnFailed => (SessionReplyStatus.Failed, result.Reason),
            // "Withdrawn" is a turn that was stopped or a session that could not take it any more: either way the answer
            // the initiator reads is "stopped", never a silent success.
            _ => (SessionReplyStatus.Stopped, result.Reason),
        };
        return new SessionTurnOutcome(report, status, reason);
    }

    /// <summary>The last prose block of one turn card: what the target's report line carries.</summary>
    private static string LastTextOf(TurnCardViewModel card)
    {
        var builder = new StringBuilder();
        foreach (var block in card.Blocks)
        {
            if (block is TurnTextViewModel text)
            {
                builder.Clear();
                builder.Append(text.CopyText);
            }
        }

        return builder.ToString();
    }

    /// <summary>The session id of this tab's own row; a draft agent session has none, so its receipts wait in the store path.</summary>
    private string SessionInfoId => Info.Id;

    /// <summary>Puts session mentions into the picker of a tab the shell has just built.</summary>
    internal void RefreshSessionMentions()
    {
        if (disposed)
        {
            return;
        }

        SetSessionMentionTargets(sessionMentionSource?.Invoke() ?? []);
    }

    /// <summary>The shell's source of the sessions this tab may mention; null on a read-only view.</summary>
    private Func<IReadOnlyList<SessionMentionTarget>>? sessionMentionSource;

    /// <summary>Wires the sessions this tab may mention (the shell owns the list: open and stored sessions of the root).</summary>
    internal void SetSessionMentionSource(Func<IReadOnlyList<SessionMentionTarget>>? source)
    {
        sessionMentionSource = source;
        RefreshSessionMentions();
    }

    /// <summary>
    /// A receipt that sat in this tab's queue and never ran because the tab is closing: the shell writes the row a later reopen
    /// replays (the payload is the receipt text). It is what keeps the seam's earlier "kept" true. A tab that is only taken
    /// over does not fire it - its queue travels into the rebuilt live view instead.
    /// </summary>
    internal event Action<ChatMessage>? DroppedReceipt;
}

/// <summary>
/// One user interjection with the turn card it belongs to, stamped on the event's own thread as it enters the sink. It travels
/// through the same frame coalescer as every other event, so the turn's card is decided while that turn is the current one instead
/// of when the frame finally runs (by then the next turn can have started), and event order is kept.
/// </summary>
internal sealed record StampedInterjection(AgentInterjected Interjection, TurnCardViewModel? Card) : AgentEvent(Interjection.AgentId);

/// <summary>
/// One compaction lifecycle event with the running card it belonged to at the moment the agent emitted it, or null when
/// the compaction ran between turns. Stamped on the event's own thread so a Background flush that lands after the next
/// turn started cannot move an idle compaction into the next turn's card (the persisted sequence places it between turns).
/// </summary>
internal sealed record StampedCompaction(AgentEvent Event, TurnCardViewModel? Card) : AgentEvent(Event.AgentId);

/// <summary>The stored position of a turn's input, bound to the user bubble that turn opened on the producer's thread.</summary>
internal sealed record StampedUserPersisted(AgentUserMessagePersisted Event, UserMessageViewModel? Message) : AgentEvent(Event.AgentId);

/// <summary>
/// An agent event plus the moment its agent produced it. The coalescer batches events produced over seconds into one
/// Background flush; without the producer's stamp a step that started and ended inside one flush measures zero, which is
/// exactly the case the duration bar exists to show.
/// </summary>
internal sealed record StampedEvent(AgentEvent Event, DateTimeOffset At) : AgentEvent(Event.AgentId);
