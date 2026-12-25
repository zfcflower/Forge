using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.App.Changes.Markdown;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Providers;
using Forge.Core.Providers;
using Forge.Core.Storage;
using ZLogger;

namespace Forge.App.ViewModels;

internal abstract class TranscriptItemViewModel : NotifyingObject
{
    /// <summary>
    /// Re-raises the item's text properties in the current UI language. The owning session calls this after a language
    /// switch; the texts themselves are derived in the getters, never cached, so this only notifies.
    /// </summary>
    public virtual void RefreshText()
    {
    }
}

/// <summary>
/// One round of a transcript: an independent container that owns every row of that round — the user message, the turn's
/// blocks, its footnote and the round-end row. The list flattens rounds via <see cref="TranscriptRowCollection"/> while
/// keeping each round's rows grouped in the model.
/// </summary>
internal sealed class TranscriptRoundViewModel : TranscriptItemViewModel
{
    private readonly RangeObservableCollection<object> rows = [];

    public TranscriptRoundViewModel() => Rows = new ReadOnlyObservableCollection<object>(rows);

    /// <summary>The rows of this round, in order.</summary>
    public ReadOnlyObservableCollection<object> Rows { get; }

    /// <summary>The turn this round belongs to, or null for a round that holds only a note.</summary>
    public TurnCardViewModel? Card { get; internal set; }

    /// <summary>The mutable view the transcript edits; only the transcript model touches it.</summary>
    internal RangeObservableCollection<object> RowList => rows;

    public override void RefreshText()
    {
        foreach (var row in rows)
        {
            switch (row)
            {
                case TranscriptItemViewModel item:
                    item.RefreshText();
                    break;
                case TurnBlockViewModel block:
                    block.RefreshText();
                    break;
            }
        }
    }
}

/// <summary>
/// A user message, rendered as an IM-style bubble aligned right: the typed text, image thumbnails, and a chip (icon, name,
/// size) for each other attachment - PDF, audio, video, or a text file inlined into the message.
/// </summary>
internal sealed class UserMessageViewModel : TranscriptItemViewModel
{
    private static readonly TimeSpan CopyFeedbackDuration = TimeSpan.FromSeconds(2);
    private bool isCopied;
    private CancellationTokenSource? copiedReset;
    private AsyncRelayCommand? forkCommand;
    private AsyncRelayCommand? revertCommand;

    public UserMessageViewModel(
        string text,
        DateTimeOffset at,
        IReadOnlyList<ContentBlock>? attachments = null,
        int? round = null,
        TimeSpan? gapSincePrevious = null,
        string? workspace = null,
        long seq = 0,
        IReadOnlyList<ContentBlock>? mentions = null)
    {
        Text = text;
        At = at;
        Time = TextFormat.Clock(at);
        Round = round;
        GapSincePrevious = gapSincePrevious;
        Seq = seq;
        Attachments = attachments?.ToArray() ?? [];
        Mentions = mentions?.ToArray() ?? [];
        (Images, Files) = MessageAttachmentTiles.Build(attachments, workspace);
    }

    public string Text { get; }

    public bool HasText => Text.Length > 0;

    /// <summary>The attachments the message carried, in the composer's own form, so a fork or a rewind can put them back.</summary>
    public IReadOnlyList<ContentBlock> Attachments { get; }

    /// <summary>The structured <c>@</c> mention blocks the message carried, so a fork or a rewind can restore picked state.</summary>
    public IReadOnlyList<ContentBlock> Mentions { get; }

    /// <summary>The images the message carried, as thumbnails; empty for a text-only message.</summary>
    public IReadOnlyList<MessageImageViewModel> Images { get; }

    public bool HasImages => Images.Count > 0;

    /// <summary>The other attachments the message carried, as chips.</summary>
    public IReadOnlyList<MessageFileViewModel> Files { get; }

    public bool HasFiles => Files.Count > 0;

    public string Time { get; }

    /// <summary>The stored sequence number of this prompt (0 while a live turn has not persisted it yet).</summary>
    internal long Seq { get; private set; }

    /// <summary>The transcript that shows this message; null for a row built outside one (tests, attachments).</summary>
    internal TranscriptViewModel? Transcript { get; set; }

    internal void SetSeq(long seq)
    {
        if (Seq == seq)
        {
            return;
        }

        Seq = seq;
        RefreshActions();
    }

    public bool ShowsActions => Transcript?.SupportsUserActions == true;

    public bool CanCopy => HasText;

    public bool CanFork => ShowsActions && Seq > 0 && Transcript?.CanForkMessage?.Invoke(this) == true;

    public bool CanRevert => ShowsActions && Seq > 0 && Transcript?.CanRevertMessage?.Invoke(this) == true;

    public bool HasActions => ShowsActions && (CanCopy || CanFork || CanRevert);

    public bool IsLatestPrompt => Transcript?.IsLatestUserMessage(this) == true;

    public string CopyLabel => isCopied ? SessionStrings.SessionMessageCopied : SessionStrings.SessionMessageCopy;

    public string ForkLabel => SessionStrings.SessionMessageFork;

    public string RevertLabel => IsLatestPrompt ? SessionStrings.SessionMessageUndo : SessionStrings.SessionMessageRevert;

    public bool IsCopied => isCopied;

    public AsyncRelayCommand ForkCommand => forkCommand ??= new AsyncRelayCommand(
        _ => Transcript?.ForkMessage?.Invoke(this) ?? Task.CompletedTask,
        () => CanFork);

    public AsyncRelayCommand RevertCommand => revertCommand ??= new AsyncRelayCommand(
        _ => Transcript?.RevertMessage?.Invoke(this) ?? Task.CompletedTask,
        () => CanRevert);

    internal void RefreshActions()
    {
        OnPropertyChanged(nameof(ShowsActions));
        OnPropertyChanged(nameof(CanCopy));
        OnPropertyChanged(nameof(CanFork));
        OnPropertyChanged(nameof(CanRevert));
        OnPropertyChanged(nameof(HasActions));
        OnPropertyChanged(nameof(IsLatestPrompt));
        OnPropertyChanged(nameof(RevertLabel));
        forkCommand?.NotifyCanExecuteChanged();
        revertCommand?.NotifyCanExecuteChanged();
    }

    internal void MarkCopied()
    {
        copiedReset?.Cancel();
        var reset = new CancellationTokenSource();
        copiedReset = reset;
        if (!isCopied)
        {
            isCopied = true;
            OnPropertyChanged(nameof(IsCopied));
            OnPropertyChanged(nameof(CopyLabel));
        }

        _ = ResetCopiedAsync(reset);
    }

    private async Task ResetCopiedAsync(CancellationTokenSource reset)
    {
        try
        {
            await Task.Delay(CopyFeedbackDuration, reset.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(copiedReset, reset))
            {
                copiedReset = null;
                if (isCopied)
                {
                    isCopied = false;
                    OnPropertyChanged(nameof(IsCopied));
                    OnPropertyChanged(nameof(CopyLabel));
                }
            }

            reset.Dispose();
        }
    }

    /// <summary>When the message was written: the history flyout reads it for the row's relative age.</summary>
    public DateTimeOffset At { get; }

    /// <summary>
    /// "→ 已投递给「X」#7" once this message delivered to a session it pointed at: the dispatch number is the one the receipt
    /// opens with, so the two are matched at a glance. Null until then, and for a message that pointed at nothing.
    /// </summary>
    public string? DeliveryMark => deliveryMark;

    public bool HasDeliveryMark => deliveryMark is { Length: > 0 };

    private string? deliveryMark;

    /// <summary>Records the delivery this row made; the initiator's own mark, never the target's.</summary>
    internal void SetDeliveryMark(string mark) =>
        SetAndNotify(ref deliveryMark, mark, nameof(HasDeliveryMark), nameof(DeliveryMark));

    /// <summary>
    /// The round this message starts, peeked from the transcript's counter when the message arrived. The card the next
    /// <c>BeginTurn</c> opens carries the same number, so the subtitle names the round the reply below belongs to.
    /// Null for a transcript that never numbers rounds (sub-agent transcripts have no user turns). A replay moves the whole
    /// page by one amount when its metrics rows agree on where the page began (see <see cref="Renumber"/> and
    /// <c>TranscriptViewModel.ShiftRoundNumbers</c>); it never renumbers a round on its own.
    /// </summary>
    public int? Round { get; private set; }

    /// <summary>Moves this message's round by the page's one shift; a page's rounds keep their order and spacing.</summary>
    internal void Renumber(int round)
    {
        if (Round == round)
        {
            return;
        }

        Round = round;
        OnPropertyChanged(nameof(RoundText));
    }

    /// <summary>How long after the previous user message this one arrived; null for the first round of the transcript.</summary>
    public TimeSpan? GapSincePrevious { get; }

    /// <summary>Whether the message carries a round marker: only transcripts that number rounds do.</summary>
    public bool HasRound => Round.HasValue;

    /// <summary>
    /// The round marker on the meta line under the message: <c>第 8 轮</c>. Rendered in the accent ink; null on a
    /// transcript that never numbers rounds (a sub-agent tab), where the meta line is just the clock.
    /// </summary>
    public string? RoundText => Round is { } round ? SessionStrings.UserTurnRound(round) : null;

    public override void RefreshText()
    {
        OnPropertyChanged(nameof(RoundText));
        OnPropertyChanged(nameof(CopyLabel));
        OnPropertyChanged(nameof(ForkLabel));
        OnPropertyChanged(nameof(RevertLabel));
        foreach (var file in Files)
        {
            file.RefreshText();
        }
    }
}

/// <summary>A one-line system note inside a transcript (compaction, denied call, stopped turn).</summary>
internal sealed class NoticeViewModel(LocText text, bool isError = false, TimelineNodeKind kind = TimelineNodeKind.Notice)
    : TranscriptItemViewModel
{
    /// <summary>The note in the current language, resolved when the note is rendered.</summary>
    public string Text => text.Resolve();

    public bool IsError { get; } = isError;

    /// <summary>Which timeline node the note wears; a denied approval is <see cref="TimelineNodeKind.Approval"/>.</summary>
    public TimelineNodeKind Kind { get; } = kind;

    public override void RefreshText() => OnPropertyChanged(nameof(Text));
}

/// <summary>
/// The turns a rewind took off the tail of a transcript, the round that preceded them (identity, so a prepended older page
/// cannot move them) and where they sat as a fallback, so an undone rewind can put them back in place.
/// </summary>
internal sealed record RemovedTranscriptRounds(
    int RoundIndex,
    TranscriptRoundViewModel? PreviousRound,
    IReadOnlyList<TranscriptRoundViewModel> Rounds);

/// <summary>
/// The ordered transcript of one agent (the main session or one sub-agent). Streaming text is merged on the worker thread
/// into a pending buffer; the session's frame coalescer drains it on the UI thread.
/// </summary>
internal sealed class TranscriptViewModel : ObservableObject
{
    private readonly List<TranscriptItemViewModel> items = [];

    /// <summary>The list the view shows: one round per user message (or per turn, for a sub-agent), in order.</summary>
    private readonly RangeObservableCollection<TranscriptRoundViewModel> rounds = [];
    private readonly Lock pendingGate = new();
    private readonly StringBuilder pending = new();
    private readonly StringBuilder pendingThinking = new();

    /// <summary>When the first chunk of each pending buffer was produced (agent thread), for the step boundaries.</summary>
    private DateTimeOffset pendingTextAt;
    private DateTimeOffset pendingThinkingAt;
    private bool pendingTextStamped;
    private bool pendingThinkingStamped;
    private TurnCardViewModel? current;

    /// <summary>
    /// The round card the status row names once the round is over: <see cref="EndIsolatedTurn"/> forgets <see cref="current"/>
    /// so the next content begins a fresh card, while the model line keeps the round the panel last ran.
    /// </summary>
    private TurnCardViewModel? lastRound;

    /// <summary>
    /// Set while <see cref="TranscriptReplay.Apply"/> draws a stored page: the card it opens then knows it is a replay, so the
    /// reasoning views the messages produce stay reachable by the segment the metrics row puts them in. Cleared before the
    /// live turns that follow the restore, which never track them.
    /// </summary>
    private bool replaying;

    /// <summary>Marks every card the following <see cref="BeginTurn"/> opens as replayed; see <see cref="TranscriptReplay.Apply"/>.</summary>
    internal void BeginReplay() => replaying = true;

    /// <summary>
    /// Ends a replay. The pairing and closing that follow the stored messages open no card, so the flag only has to cover the
    /// message loop; a live turn after the restore must not collect reasoning views nothing will ever read.
    /// </summary>
    internal void EndReplay() => replaying = false;

    private TranscriptRowCollection? rowView;
    private int round;

    /// <summary>The number the last <see cref="SeedRoundCounter"/> set, before any round of the page opened.</summary>
    private int roundSeed;

    /// <summary>The round the last user message opened and the next <c>BeginTurn</c> claims; null once claimed.</summary>
    private TranscriptRoundViewModel? pendingRound;

    /// <summary>
    /// The row a stored message became when it drew as something other than a prompt bubble or a turn card's message — a
    /// synthetic notice, a shell or working-directory notice, a steering interjection. The retain boundary lands above it
    /// like above any other message. Filled while a page replays; only those messages record one.
    /// </summary>
    private readonly Dictionary<long, object> messageRows = [];

    /// <summary>When the latest user message arrived, for the next message's gap segment; reset with the transcript.</summary>
    private DateTimeOffset? lastUserAt;

    /// <summary>The latest user message not yet claimed by a turn; the next <c>BeginTurn</c> anchors its blocks after it.</summary>
    private UserMessageViewModel? pendingUserMessage;

    /// <summary>
    /// Reads stored messages for the rows that keep only their facts (the drawer loads the selected step's text on demand);
    /// null when this transcript has no session store (tests, a store-less host) - rows then keep their text inline.
    /// </summary>
    internal TranscriptMessageSource? MessageSource { get; set; }

    /// <summary>
    /// Numbers the rounds that follow this call. A transcript read backwards from the end of a session starts part-way in: the
    /// page's first round is number <paramref name="playedRounds"/> + 1, so "第 N 轮" stays the session's own number instead of
    /// restarting at 1 on every restore. The seed is kept, because a page's metrics rows can move the whole sequence (see
    /// <see cref="ShiftRoundNumbers"/>).
    /// </summary>
    internal void SeedRoundCounter(long playedRounds)
    {
        round = (int)Math.Clamp(playedRounds, 0, int.MaxValue);
        roundSeed = round;
    }

    /// <summary>The number the page was seeded with: what a replay compares a metrics row's turn number against.</summary>
    internal int RoundSeed => roundSeed;

    /// <summary>
    /// Moves every round of the page by one amount, and the counter that continues after it with them: the replay's own
    /// numbering is one ordered sequence, so a page either starts where its metrics rows say all of its rounds began or
    /// keeps the count - never a number per card.
    /// </summary>
    internal void ShiftRoundNumbers(int shift)
    {
        if (shift == 0)
        {
            return;
        }

        round += shift;
        foreach (var host in rounds)
        {
            if (host.Card is not { } card)
            {
                continue;
            }

            card.Round += shift;
            card.UserMessage?.Renumber(card.Round);
        }
    }

    /// <summary>
    /// Puts an older page in front of what is already here. The page comes from a transcript of its own (numbered by
    /// <see cref="SeedRoundCounter"/>), so its rounds keep the numbers they were built with and nothing already read is renumbered.
    /// </summary>
    /// <summary>
    /// Raised after an older page landed in front of the transcript. A prepend is a collection of rounds whose first row is
    /// a user message - the same shape as the user sending one - so the scroll behaviour must be told which it was instead
    /// of guessing from the items.
    /// </summary>
    public event EventHandler? Prepended;

    /// <summary>True while <see cref="PrependRounds"/> is inserting older pages at the front of the transcript.</summary>
    internal bool IsPrepending { get; private set; }

    internal void PrependRounds(TranscriptViewModel older)
    {
        ArgumentNullException.ThrowIfNull(older);
        IsPrepending = true;
        try
        {
            rounds.InsertRange(0, older.rounds);
            items.InsertRange(0, older.items);
            OnPropertyChanged(nameof(IsEmpty));
            foreach (var (seq, row) in older.messageRows)
            {
                messageRows[seq] = row;
            }

            // The page may have brought in the compaction boundary's message (or the boundary row itself): derive the
            // boundary again from the rows now on screen, so a boundary whose message finally landed is placed.
            NormalizeCompactionBoundary();
            Prepended?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsPrepending = false;
        }
    }

    public TranscriptViewModel(bool collapseOlderTurns)
    {
        CollapseOlderTurns = collapseOlderTurns;
        Rounds = new ReadOnlyObservableCollection<TranscriptRoundViewModel>(rounds);
    }

    /// <summary>
    /// The workspace this transcript belongs to: the folder a message's attachments are copied into, so the file behind a chip
    /// is one the user can also find. Null where the transcript is built without a session (a replay), which keeps the temp
    /// copy instead.
    /// </summary>
    internal string? Workspace { get; set; }

    /// <summary>
    /// The transcript's rounds, in order: one per user message (or per turn, for a sub-agent). Every row of a round lives
    /// inside that round, so rows of different rounds are never siblings and the axis of one round cannot be crossed by another.
    /// </summary>
    public ReadOnlyObservableCollection<TranscriptRoundViewModel> Rounds { get; }

    /// <summary>
    /// What the transcript list binds to: the rounds flattened into a single observable list of rows, so <c>TranscriptPanel</c>
    /// realizes and recycles one row at a time. Built on first use, so a page that only lands in front of another transcript
    /// never builds it.
    /// <para>The collection names its transcript, so the view displaying it follows that transcript's own signals - an older
    /// page landing in front of the reader is not a message they sent (see <c>TranscriptFollower</c>).</para>
    /// </summary>
    public TranscriptRowCollection Rows => rowView ??= TranscriptRowCollection.For(this, Rounds);

    /// <summary>
    /// Every row of every round in order, as a snapshot. The list binds to <see cref="Rows"/>; this flattened view exists for
    /// callers that reason about individual rows (the tests and the bench).
    /// </summary>
    internal List<object> FlatRows() => Rounds.SelectMany(round => round.Rows).ToList();

    /// <summary>The background tool step a call opened, searching the newest card first.</summary>
    internal TurnStepViewModel? FindStep(string callId)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return null;
        }

        for (var index = rounds.Count - 1; index >= 0; index--)
        {
            if (rounds[index].Card?.FindStep(callId) is { } step)
            {
                return step;
            }
        }

        return null;
    }

    public bool CollapseOlderTurns { get; }

    public bool IsEmpty => items.Count == 0;

    public TurnCardViewModel? Current => current;

    /// <summary>
    /// The retry of a failed turn, installed by whoever owns this transcript's turns: the gate answers from that session's
    /// live state (writable, quiet, no resume already waiting) and the runner replays the turn through that session's own
    /// entry point. A transcript therefore never names a session kind — a root session, a hand-created agent session driven
    /// another way, and a model-spawned sub-agent (which installs neither) are told apart by what is installed, not by a
    /// condition on the session.
    /// </summary>
    internal Func<TurnCardViewModel, bool>? CanRetryTurn { get; set; }

    /// <summary>Runs the retry; owns its own failures, so the transcript never observes a fault of it.</summary>
    internal Func<TurnCardViewModel, Task>? RetryTurn { get; set; }

    /// <summary>Whether the newest turn may be continued (a failed turn that already ran a tool); the session's live gate.</summary>
    internal Func<TurnCardViewModel, bool>? CanResumeTurn { get; set; }

    /// <summary>Runs the continue; owns its own failures like <see cref="RetryTurn"/>.</summary>
    internal Func<TurnCardViewModel, Task>? ResumeTurn { get; set; }

    /// <summary>
    /// Whether user bubbles in this transcript offer the hover actions. Main-session tabs do; a sub-agent transcript has
    /// neither fork nor rewind to offer.
    /// </summary>
    internal bool SupportsUserActions { get; set; }

    /// <summary>Whether this user message may be forked from in its current session.</summary>
    internal Func<UserMessageViewModel, bool>? CanForkMessage { get; set; }

    /// <summary>Whether this user message may be rewound to in its current session.</summary>
    internal Func<UserMessageViewModel, bool>? CanRevertMessage { get; set; }

    /// <summary>Forks the session before this message; owns its own failures.</summary>
    internal Func<UserMessageViewModel, Task>? ForkMessage { get; set; }

    /// <summary>Rewinds the session to this message; owns its own failures.</summary>
    internal Func<UserMessageViewModel, Task>? RevertMessage { get; set; }

    /// <summary>Whether <paramref name="message"/> is the newest visible user message: its rewind reads Undo rather than Revert to here.</summary>
    internal bool IsLatestUserMessage(UserMessageViewModel message)
    {
        for (var roundIndex = rounds.Count - 1; roundIndex >= 0; roundIndex--)
        {
            var rows = rounds[roundIndex].Rows;
            for (var rowIndex = rows.Count - 1; rowIndex >= 0; rowIndex--)
            {
                if (rows[rowIndex] is UserMessageViewModel candidate)
                {
                    return ReferenceEquals(candidate, message);
                }
            }
        }

        return false;
    }

    /// <summary>Re-raises every user bubble's action state after the session or the list changed.</summary>
    internal void RefreshUserActions()
    {
        if (!SupportsUserActions)
        {
            return;
        }

        foreach (var round in rounds)
        {
            foreach (var row in round.Rows)
            {
                if (row is UserMessageViewModel message)
                {
                    message.RefreshActions();
                }
            }
        }
    }

    /// <summary>Whether <paramref name="message"/> is one of the rows currently in the transcript.</summary>
    internal bool ContainsUserMessage(UserMessageViewModel message)
    {
        foreach (var round in rounds)
        {
            if (round.Rows.Contains(message))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Takes the message's round and every later round off the transcript, answering what was removed.</summary>
    internal RemovedTranscriptRounds? TakeRoundsFrom(UserMessageViewModel message)
    {
        var index = -1;
        for (var roundIndex = 0; roundIndex < rounds.Count; roundIndex++)
        {
            if (rounds[roundIndex].Rows.Contains(message))
            {
                index = roundIndex;
                break;
            }
        }

        if (index < 0)
        {
            return null;
        }

        var removed = rounds.Skip(index).ToArray();
        var previous = index > 0 ? rounds[index - 1] : null;
        rounds.RemoveRange(index, removed.Length);
        RebuildItems();
        RefreshAfterRoundMutation();
        // The suffix took completed compaction rows (and possibly the boundary itself) away: the boundary is derived again
        // from the rows that remain, so an orphaned retain boundary goes and an older checkpoint takes the boundary back.
        NormalizeCompactionBoundary();
        return new RemovedTranscriptRounds(index, previous, removed);
    }

    /// <summary>Puts back rounds removed by <see cref="TakeRoundsFrom"/>, in their original place.</summary>
    internal void RestoreRounds(RemovedTranscriptRounds removed)
    {
        if (removed.Rounds.Count == 0)
        {
            return;
        }

        int index;
        if (removed.PreviousRound is { } previous)
        {
            var at = rounds.IndexOf(previous);
            index = at >= 0 ? at + 1 : Math.Clamp(removed.RoundIndex, 0, rounds.Count);
        }
        else
        {
            index = 0;
        }

        rounds.InsertRange(index, removed.Rounds);
        RebuildItems();
        RefreshAfterRoundMutation();
        NormalizeCompactionBoundary();
    }

    private void RebuildItems()
    {
        // Keep the same top-level shape the incremental builders keep: the round's own rows that are not blocks of its
        // turn card, then the card itself (its blocks live in the round and reach the list through the card).
        items.Clear();
        foreach (var round in rounds)
        {
            foreach (var row in round.Rows)
            {
                if (row is TranscriptItemViewModel item && row is not TurnBlockViewModel)
                {
                    items.Add(item);
                }
            }

            if (round.Card is { } card)
            {
                items.Add(card);
            }
        }
    }

    private void RefreshAfterRoundMutation()
    {
        TurnCardViewModel? lastCard = null;
        UserMessageViewModel? lastUser = null;
        for (var roundIndex = rounds.Count - 1; roundIndex >= 0; roundIndex--)
        {
            var round = rounds[roundIndex];
            lastCard ??= round.Card;
            if (lastUser is null)
            {
                foreach (var row in round.Rows)
                {
                    if (row is UserMessageViewModel message)
                    {
                        lastUser = message;
                    }
                }
            }

            if (lastCard is not null && lastUser is not null)
            {
                break;
            }
        }

        current = lastCard;
        lastRound = lastCard;
        if (CollapseOlderTurns)
        {
            // A round change in a collapsing transcript leaves no closed card as the current turn either: the child's
            // next run opens its own turn under the task bubble it is handed, the way a replayed page leaves it.
            ForgetClosedTurn();
        }

        round = lastCard?.Round ?? lastUser?.Round ?? 0;
        lastUserAt = lastUser?.At;
        pendingRound = null;
        pendingUserMessage = null;
        OnPropertyChanged(nameof(IsEmpty));
        RoundHeaderChanged();
        RefreshUserActions();
    }

    /// <summary>Only the newest turn is retryable: once a later turn exists the user has already moved on past it.</summary>
    internal bool CanRetry(TurnCardViewModel card) =>
        ReferenceEquals(card, current) && CanRetryTurn?.Invoke(card) == true;

    internal Task RetryAsync(TurnCardViewModel card) =>
        RetryTurn is { } run && CanRetry(card) ? run(card) : Task.CompletedTask;

    /// <summary>The same newest-turn rule for continuing a turn that already had its side effects.</summary>
    internal bool CanResume(TurnCardViewModel card) =>
        ReferenceEquals(card, current) && CanResumeTurn?.Invoke(card) == true;

    internal Task ResumeAsync(TurnCardViewModel card) =>
        ResumeTurn is { } run && CanResume(card) ? run(card) : Task.CompletedTask;

    /// <summary>Re-reads the retry gate of the newest turn after the session's state moved (running, read-only, a resume run).</summary>
    internal void RefreshRetry() => current?.RefreshRetry();

    /// <summary>
    /// Advances the model line of the running round - the one above a sub-agent's task bubble. The session's one-second
    /// clock drives it, the same one that moves its own elapsed readings; a transcript that draws no such line just has
    /// nothing to re-read.
    /// </summary>
    internal void TickTurnClock() => current?.TickTurnClock();

    /// <summary>
    /// Closes every segment drawer of the transcript except <paramref name="except"/>: the open panel is one surface whatever
    /// kind of step opened it, so opening another one moves it instead of stacking a second.
    /// </summary>
    internal void CloseDrawers(TurnBarViewModel? except)
    {
        foreach (var round in Rounds)
        {
            round.Card?.CloseDrawers(except);
        }
    }

    /// <summary>
    /// <c>probe/kimi-k2:high · 运行中 1m 20s</c>: the model running the round this transcript is on, and that round's own clock.
    /// It is the line a sub-agent round used to draw above its task bubble; the sub-agent panel now draws it in the floating
    /// status row instead, so the transcript owns the text and the panel only shows it. Empty until a round exists; once the
    /// round closed (<see cref="EndIsolatedTurn"/> forgets it) the line keeps that last round and its frozen clock, so the
    /// panel still names it after the run ends and when its tab is reopened.
    /// </summary>
    internal string RoundHeader => (current ?? lastRound) is { } card
        ? SessionStrings.TurnHeaderLine(
            card.DividerModelText,
            card.TurnClock is { } clock ? TextFormat.Elapsed(clock) : TextFormat.None,
            card.IsRunning)
        : string.Empty;

    /// <summary>True once a round exists, so the status row knows whether the left half of it has anything to say.</summary>
    internal bool HasRoundHeader => (current ?? lastRound) is not null;

    /// <summary>Lets the status row re-read the model line: a round began or ended, the model arrived, or the clock ticked.</summary>
    internal void RoundHeaderChanged()
    {
        OnPropertyChanged(nameof(RoundHeader));
        OnPropertyChanged(nameof(HasRoundHeader));
    }

    /// <summary>
    /// Formats a turn's cost for the divider tooltip, or null when it cannot be priced. The transcript owns no pricing:
    /// the session plugs its model-metadata lookup in when it opens the session, and a transcript without one shows "—".
    /// </summary>
    public Func<TokenUsage, string?, string?, string?>? ResolveCost { get; set; }

    public UserMessageViewModel AddUserMessage(
        string text,
        DateTimeOffset at,
        IReadOnlyList<ContentBlock>? attachments = null,
        long seq = 0,
        IReadOnlyList<ContentBlock>? mentions = null)
    {
        // Only main-session transcripts number rounds: a sub-agent transcript has no user-turn concept and its user
        // messages (a replayed stored task) stay exactly as before. The round number is peeked, not issued: the card
        // the next BeginTurn opens issues the same number, so the subtitle names the round the reply below belongs to.
        // Every user message is immediately followed by its turn's BeginTurn (live and replay alike); a stray BeginTurn
        // without a message simply claims nothing.
        UserMessageViewModel message;
        if (CollapseOlderTurns)
        {
            message = new UserMessageViewModel(text, at, attachments, workspace: Workspace, seq: seq, mentions: mentions);
        }
        else
        {
            TimeSpan? gap = null;
            if (lastUserAt is { } previous)
            {
                if (at > previous)
                {
                    gap = at - previous;
                    lastUserAt = at;
                }

                // A rolled-back clock leaves both the gap and the watermark alone: advancing to the earlier time
                // would inflate the next message's interval.
            }
            else
            {
                lastUserAt = at;
            }

            message = new UserMessageViewModel(text, at, attachments, round + 1, gap, Workspace, seq, mentions);
        }

        message.Transcript = this;

        // Kept as the turn's opener in both transcript shapes: the card the next BeginTurn opens hangs itself on it (a
        // sub-agent's model line reads it, and the turn's block rows are anchored after it).
        pendingUserMessage = message;

        // A user message opens its own round; the turn that follows joins it, so the round is the unit the list hosts.
        items.Add(message);
        var host = new TranscriptRoundViewModel();
        host.RowList.Add(message);
        rounds.Add(host);

        // A user message opens the round its turn joins, in both transcript shapes: a sub-agent round then holds the task row
        // and the turn below it, so the axis between them is continuous instead of being cut between two rounds.
        pendingRound = host;

        OnPropertyChanged(nameof(IsEmpty));
        RefreshUserActions();
        return message;
    }

    /// <summary>Adds one standalone one-line notice as a round of its own.</summary>
    public NoticeViewModel AddNotice(LocText text, bool isError = false, TimelineNodeKind kind = TimelineNodeKind.Notice)
    {
        var notice = new NoticeViewModel(text, isError, kind);
        items.Add(notice);
        var host = new TranscriptRoundViewModel();
        host.RowList.Add(notice);
        rounds.Add(host);
        OnPropertyChanged(nameof(IsEmpty));
        return notice;
    }

    /// <summary>
    /// Adds one synthetic completion notice (background job result, sub-agent report or session reply receipt) as its own
    /// compact round, matching how OpenCode's transcript shows synthetic messages instead of user bubbles.
    /// </summary>
    public SyntheticNoticeViewModel AddSyntheticNotice(SyntheticNoticeContent content)
    {
        var notice = new SyntheticNoticeViewModel(content);
        items.Add(notice);
        var host = new TranscriptRoundViewModel();
        host.RowList.Add(notice);
        rounds.Add(host);
        OnPropertyChanged(nameof(IsEmpty));
        return notice;
    }

    /// <summary>Adds a standalone compaction row, a round of its own between turns or before the first one.</summary>
    internal CompactionItemViewModel AddCompaction(CompactionViewModel content)
    {
        var item = new CompactionItemViewModel(content);
        items.Add(item);
        var host = new TranscriptRoundViewModel();
        host.RowList.Add(item);
        rounds.Add(host);
        OnPropertyChanged(nameof(IsEmpty));
        return item;
    }

    /// <summary>
    /// Derives the transcript's compaction boundary from the rows it holds: the newest completed compaction row is the
    /// divider, every earlier one a superseded line, and the retain boundary sits above the stored message the divider's
    /// <see cref="CompactionViewModel.KeepSeq"/> names. Run whenever which completed rows are on screen changes — a
    /// compaction settling, a revert cutting rounds away, an undo putting them back, an older page landing. A sequence
    /// this transcript holds no row for draws no retain boundary — one is never placed on a guess.
    /// </summary>
    internal void NormalizeCompactionBoundary()
    {
        CompactionViewModel? boundary = null;
        List<TranscriptRoundViewModel>? emptied = null;
        List<TurnKeepBoundaryViewModel>? markers = null;
        foreach (var round in rounds)
        {
            foreach (var row in round.Rows)
            {
                switch (row)
                {
                    case CompactionItemViewModel item when item.Content.IsCompleted:
                        boundary?.MarkSuperseded();
                        boundary = item.Content;
                        break;
                    case KeepBoundaryItemViewModel:
                        (emptied ??= []).Add(round);
                        break;
                }
            }

            // The card's blocks, not its rows: a folded turn keeps its blocks and shows no rows, and a compaction row
            // inside it still counts as the boundary.
            if (round.Card is not { } card)
            {
                continue;
            }

            foreach (var block in card.Blocks)
            {
                switch (block)
                {
                    case TurnCompactionViewModel folded when folded.Content.IsCompleted:
                        boundary?.MarkSuperseded();
                        boundary = folded.Content;
                        break;
                    case TurnKeepBoundaryViewModel marker:
                        (markers ??= []).Add(marker);
                        break;
                }
            }
        }

        if (emptied is not null)
        {
            foreach (var round in emptied)
            {
                RemoveRound(round);
            }
        }

        if (markers is not null)
        {
            foreach (var marker in markers)
            {
                marker.Turn?.RemoveBlock(marker);
            }
        }

        boundary?.MarkDivider();
        if (boundary?.KeepSeq is { } seq)
        {
            InsertKeepBoundary(seq);
        }
    }

    /// <summary>
    /// Puts the retain boundary above the rows the stored message <paramref name="seq"/> produced: above the round its
    /// prompt opened, above the notice row it became (a synthetic message, a shell or working-directory notice, a steering
    /// interjection), else above the block it opened inside its turn card. A message the transcript holds no row for (an
    /// unloaded older page, a message nothing was drawn for) draws no retain boundary — one is never placed on a guess.
    /// </summary>
    private void InsertKeepBoundary(long seq)
    {
        if (messageRows.TryGetValue(seq, out var noted))
        {
            if (noted is TurnBlockViewModel block
                && block.Turn is { Host: { } host } owner
                && rounds.Contains(host)
                && owner.Blocks.IndexOf(block) is var at and >= 0)
            {
                owner.InsertBlock(at, new TurnKeepBoundaryViewModel());
                return;
            }

            for (var index = 0; index < rounds.Count; index++)
            {
                if (rounds[index].Rows.Contains(noted))
                {
                    InsertKeepBoundaryRound(index);
                    return;
                }
            }
        }

        for (var index = 0; index < rounds.Count; index++)
        {
            var round = rounds[index];
            if (round.Rows.Count > 0 && round.Rows[0] is UserMessageViewModel prompt && prompt.Seq == seq)
            {
                InsertKeepBoundaryRound(index);
                return;
            }

            if (round.Card is { } card && card.BlockStartOfMessage(seq) is var at and >= 0)
            {
                card.InsertBlock(at, new TurnKeepBoundaryViewModel());
                return;
            }
        }
    }

    /// <summary>Remembers the row the stored message <paramref name="seq"/> became, for a retain boundary to land above it.</summary>
    internal void NoteMessageRow(long seq, object row) => messageRows[seq] = row;

    /// <summary>Inserts the retain boundary as a round of its own before the round at <paramref name="index"/>.</summary>
    private void InsertKeepBoundaryRound(int index)
    {
        var item = new KeepBoundaryItemViewModel();
        var host = new TranscriptRoundViewModel();
        host.RowList.Add(item);
        items.Add(item);
        rounds.Insert(Math.Clamp(index, 0, rounds.Count), host);
    }

    /// <summary>Takes a round back out: only a retain boundary ever leaves this way, when a newer compaction replaces it.</summary>
    private void RemoveRound(TranscriptRoundViewModel round)
    {
        if (!rounds.Remove(round))
        {
            return;
        }

        foreach (var row in round.Rows)
        {
            if (row is TranscriptItemViewModel item)
            {
                items.Remove(item);
            }
        }
    }

    /// <summary>
    /// Starts the next turn card and collapses the previous one when this transcript only expands the newest. A stored
    /// conversation is replayed with <paramref name="closePrevious"/>, because a replayed card has no live turn that
    /// would close it and the next user message always starts a new one.
    /// </summary>
    public TurnCardViewModel BeginTurn(DateTimeOffset at, bool closePrevious = false)
    {
        if (closePrevious)
        {
            // A replayed page closes its previous turn at this message, not at the reader's now.
            current?.Finish(null, null, at, replayed: true);
        }

        if (current is { IsRunning: true })
        {
            return current;
        }

        round++;
        var card = new TurnCardViewModel(round, at) { IsReplay = replaying };
        // A sub-agent's card can be begun anywhere - by a tool row, by the first streamed delta, by a usage flush - so
        // the model that runs the turn is stamped here, through the one hook every creation path shares. The root sets
        // none: its own turn flow names the composer's choice at the moment it began.
        StampTurnModel?.Invoke(card);
        var wasCurrent = current;
        if (CollapseOlderTurns)
        {
            foreach (var item in items)
            {
                if (item is TurnCardViewModel previous)
                {
                    previous.IsExpanded = false;
                }
            }
        }

        current = card;
        lastRound = card;
        card.Owner = this;
        // A new round is what the panel's status row names: its model and its clock start here.
        RoundHeaderChanged();

        // The turn that was current until now stopped being retryable the moment a newer one started; its button and
        // retained prompt payload go with it, and nothing else will touch that row again.
        if (wasCurrent is not null)
        {
            wasCurrent.Prompt = null;
            wasCurrent.RefreshRetry();
        }
        var claimed = pendingRound is { };
        var host = claimed ? pendingRound! : new TranscriptRoundViewModel();
        pendingRound = null;
        host.Card = card;
        card.Host = host;
        if (!claimed)
        {
            rounds.Add(host);
        }

        if (pendingUserMessage is { } user)
        {
            pendingUserMessage = null;
            card.UserMessage = user;
        }

        items.Add(card);
        OnPropertyChanged(nameof(IsEmpty));

        // The meta line opens the process block, before any narration the turn produces: it is the one row that says what
        // this turn is and what it has cost so far, and it is a block so a folded turn hides it with the rest.
        card.AddMetaRow();

        // A fresh turn has nothing in flight yet: its working row says so from the first frame.
        WorkingChanged(card);
        return card;
    }

    /// <summary>
    /// The card's blocks changed shape without a single block being added (a replay collapsed two bars into one): the rows are
    /// rebuilt in place so the list shows what the card holds.
    /// </summary>
    internal void BlocksRebuilt(TurnCardViewModel card)
    {
        if (card.Host?.RowList is not { } rows || !card.IsExpanded)
        {
            return;
        }

        RemoveTurnBlocks(rows, card);

        var at = EndOfBlocks(card);
        if (at < 0)
        {
            return;
        }

        if (card.Blocks.Count > 0)
        {
            rows.InsertRange(at, card.Blocks);
        }
    }

    /// <summary>A block joined a card: it takes its place after the card's last block row, unless the card is collapsed.</summary>
    internal void BlockAdded(TurnCardViewModel card, TurnBlockViewModel block)
    {
        if (!card.IsExpanded || card.Host?.RowList is not { } rows)
        {
            return;
        }

        var at = EndOfBlocks(card);
        if (at >= 0)
        {
            rows.Insert(at, block);
        }
    }

    /// <summary>
    /// A block landed in the middle of a card's blocks (the retain boundary above an older message): its row takes the
    /// place the block after it holds.
    /// </summary>
    internal void BlockInserted(TurnCardViewModel card, TurnBlockViewModel block)
    {
        if (!card.IsExpanded || card.Host?.RowList is not { } rows)
        {
            return;
        }

        var next = card.Blocks.IndexOf(block) + 1;
        var at = next < card.Blocks.Count ? IndexOf(rows, card.Blocks[next]) : -1;
        if (at < 0)
        {
            at = EndOfBlocks(card);
        }

        if (at >= 0)
        {
            rows.Insert(at, block);
        }
    }

    /// <summary>A block left its card (the retain boundary a newer compaction replaced): its row goes with it.</summary>
    internal void BlockRemoved(TurnCardViewModel card, TurnBlockViewModel block)
    {
        if (card.Host?.RowList is { } rows && IndexOf(rows, block) is var at and >= 0)
        {
            rows.RemoveAt(at);
        }
    }

    /// <summary>
    /// A card was expanded or collapsed from its round-end row: its block rows appear after the round's user message or go
    /// away. No transcript keeps a header row of its own, so the card itself is never in the list — only its blocks are.
    /// </summary>
    internal void ExpandedChanged(TurnCardViewModel card)
    {
        if (card.Host?.RowList is not { } rows)
        {
            return;
        }

        // The round-end row's chevron reads the flag it just changed.
        card.NotifyExpanded();
        if (card.IsExpanded)
        {
            var at = EndOfBlocks(card);
            if (at < 0)
            {
                return;
            }

            if (card.Blocks.Count > 0)
            {
                rows.InsertRange(at, card.Blocks);
            }
        }
        else
        {
            RemoveTurnBlocks(rows, card);
        }
    }

    private static void RemoveTurnBlocks(RangeObservableCollection<object> rows, TurnCardViewModel card)
    {
        var runEnd = -1;
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            if (rows[index] is TurnBlockViewModel block && ReferenceEquals(block.Turn, card))
            {
                if (runEnd < 0)
                {
                    runEnd = index;
                }
            }
            else if (runEnd >= 0)
            {
                rows.RemoveRange(index + 1, runEnd - index);
                runEnd = -1;
            }
        }

        if (runEnd >= 0)
        {
            rows.RemoveRange(0, runEnd + 1);
        }
    }

    /// <summary>
    /// A card started or stopped waiting: the "what happens next" row is the last row of the turn's blocks while nothing is in
    /// flight, and leaves as soon as something is (or the turn ends).
    /// </summary>
    internal void WorkingChanged(TurnCardViewModel card)
    {
        if (card.Host?.RowList is not { } rows)
        {
            return;
        }

        var row = card.WorkingRow;
        var at = IndexOf(rows, row);
        // From the first bar on, the running state lives in that bar's header instead of a row of its own.
        if (card.IsWorking && !card.HasBars)
        {
            if (at < 0 && EndOfBlocks(card) is var insert && insert >= 0)
            {
                rows.Insert(insert, row);
            }
        }
        else if (at >= 0)
        {
            rows.RemoveAt(at);
        }
    }

    /// <summary>A card gained or lost its footnote: the footnote row follows the card's block rows.</summary>
    internal void FootnoteChanged(TurnCardViewModel card)
    {
        if (card.Host?.RowList is not { } rows)
        {
            return;
        }

        var row = card.FootnoteRow;
        var at = IndexOf(rows, row);
        if (card.HasFootnote)
        {
            if (at < 0 && EndOfBlocks(card) is var insertAt && insertAt >= 0)
            {
                rows.Insert(insertAt, row);
            }

            row.RefreshText();
        }
        else if (at >= 0)
        {
            rows.RemoveAt(at);
        }
    }

    /// <summary>
    /// A card finished: its end row lands after the footnote (or after the blocks when there is none) and becomes the last row
    /// of the round, where the axis ends on the round's closing node. Re-entrant like the finish itself — a replayed turn
    /// finishes once per tool message.
    /// </summary>
    internal void DividerChanged(TurnCardViewModel card)
    {
        if (card.Host?.RowList is not { } rows)
        {
            return;
        }

        var row = card.DividerRow;
        var at = IndexOf(rows, row);
        if (card.HasDivider)
        {
            if (at < 0)
            {
                var insert = card.HasFootnote && IndexOf(rows, card.FootnoteRow) is var footnoteAt && footnoteAt >= 0
                    ? footnoteAt + 1
                    : EndOfBlocks(card);
                if (insert >= 0)
                {
                    rows.Insert(insert, row);
                }
            }

            row.RefreshText();
        }
        else if (at >= 0)
        {
            rows.RemoveAt(at);
        }
    }

    /// <summary>The index just past the card's header and block rows inside its own round, or -1 when it has no round.</summary>
    private static int EndOfBlocks(TurnCardViewModel card)
    {
        if (card.Host?.RowList is not { } rows)
        {
            return -1;
        }

        var at = IndexOf(rows, card);
        if (at >= 0)
        {
            at++;
            while (at < rows.Count && rows[at] is TurnBlockViewModel block && ReferenceEquals(block.Turn, card))
            {
                at++;
            }

            return at;
        }

        // A main-session turn has no header row: its blocks follow the user message directly. Find the end of the
        // blocks this card already has; with none yet, anchor after the user message that opened the turn.
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            if (rows[index] is TurnBlockViewModel existing && ReferenceEquals(existing.Turn, card))
            {
                return index + 1;
            }
        }

        if (card.UserMessage is { } user)
        {
            var userAt = IndexOf(rows, user);
            if (userAt >= 0)
            {
                return userAt + 1;
            }
        }

        // Nothing of the turn is in the list yet: its blocks belong above the rows that close it.
        if (card.HasFootnote && IndexOf(rows, card.FootnoteRow) is var footnoteAt && footnoteAt >= 0)
        {
            return footnoteAt;
        }

        if (card.HasDivider && IndexOf(rows, card.DividerRow) is var dividerAt && dividerAt >= 0)
        {
            return dividerAt;
        }

        return rows.Count;
    }

    /// <summary>Searches from the end: the rows being changed are almost always the newest.</summary>
    private static int IndexOf(System.Collections.IList rows, object row)
    {
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            if (ReferenceEquals(rows[index], row))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>
    /// Names the model on every turn card this transcript begins; a sub-agent sets it once and every turn's divider then
    /// says what ran it, exactly the way the root's dividers do. Null on the root's own transcript.
    /// </summary>
    internal Action<TurnCardViewModel>? StampTurnModel;

    /// <summary>Merges a worker-thread delta into the pending buffer; the owner schedules the UI-thread flush.</summary>
    public void QueueDelta(string chunk)
    {
        lock (pendingGate)
        {
            if (pending.Length == 0)
            {
                pendingTextAt = DateTimeOffset.Now;
                pendingTextStamped = true;
            }

            pending.Append(chunk);
        }
    }

    /// <summary>Merges worker-thread reasoning into its own pending buffer, flushed by the same frame as the reply text.</summary>
    public void QueueThinkingDelta(string chunk)
    {
        lock (pendingGate)
        {
            if (pendingThinking.Length == 0)
            {
                pendingThinkingAt = DateTimeOffset.Now;
                pendingThinkingStamped = true;
            }

            pendingThinking.Append(chunk);
        }
    }

    /// <summary>
    /// Drains both pending buffers in arrival order: reasoning first, because a provider that reasons always sends the
    /// thinking of one request before the answer of that request, and both land in the same card in the order they came.
    /// </summary>
    public void FlushPending()
    {
        string thinking;
        string chunk;
        DateTimeOffset thinkingAt;
        DateTimeOffset textAt;
        bool hasThinking;
        bool hasText;
        lock (pendingGate)
        {
            thinking = pendingThinking.ToString();
            pendingThinking.Clear();
            hasThinking = pendingThinkingStamped;
            thinkingAt = pendingThinkingAt;
            pendingThinkingStamped = false;
            chunk = pending.ToString();
            pending.Clear();
            hasText = pendingTextStamped;
            textAt = pendingTextAt;
            pendingTextStamped = false;
        }

        if (thinking.Length > 0)
        {
            (current ?? BeginTurn(DateTimeOffset.Now)).AppendThinking(thinking, hasThinking ? thinkingAt : null);
        }

        if (chunk.Length > 0)
        {
            (current ?? BeginTurn(DateTimeOffset.Now)).AppendText(chunk, hasText ? textAt : null);
        }
    }

    /// <summary>
    /// Drains whatever the session still holds queued for this transcript (its frame coalescer); set by the session that
    /// owns the queue and null for a transcript without one (a replayed page, a sub-agent tab, a bare test transcript).
    /// </summary>
    internal Action? DrainQueued { get; set; }

    /// <summary>Called when the event stream ends, on success, failure or cancellation.</summary>
    public void EndTurn(TimeSpan? elapsed, LocText? error, DateTimeOffset? at = null, bool replayed = false)
    {
        if (!replayed)
        {
            // The run's events outlive it in the queue: its end reaches the tab on the run's normal-priority continuation,
            // ahead of the background pass the last text delta was posted to. Draining here applies everything the turn
            // produced - its text, its usage, its tool rows - to the card that closes below; a delta left queued would
            // land on the sealed card and open a second answer block for the rest of the same sentence.
            DrainQueued?.Invoke();
        }

        FlushPending();
        current?.Finish(elapsed, error, at, replayed);
    }

    /// <summary>
    /// The turn boundary a sub-agent's own event stream reports: closes the turn like <see cref="EndTurn"/> - which already
    /// applied whatever that turn still had queued - and then forgets the card, so a resumed child's next task opens a fresh
    /// card instead of piling into the closed one. A child's boundary arrives as <c>AgentTurnCompleted</c>, behind that
    /// turn's own text in the coalescer's order; the root leaves its card as <see cref="Current"/> instead, since the next
    /// root turn begins a card of its own.
    /// </summary>
    public void EndIsolatedTurn(TimeSpan? elapsed, LocText? error, DateTimeOffset? at = null)
    {
        EndTurn(elapsed, error, at);
        current = null;
    }

    /// <summary>
    /// Forgets the card a replayed page closed, without finishing it again: the page's own <see cref="EndTurn"/> already
    /// did, and re-closing would drop the elapsed time and outcome the replay seeded from its metrics row. A transcript
    /// that isolates its turns - a sub-agent's - names no card after the page: the next task's bubble opens a round of its
    /// own, and the run that follows it must begin a card in that round instead of appending to the closed card the page
    /// left as <see cref="Current"/> (that card sits above the previous round's divider, which is what put a resumed
    /// child's stage bar above its task bubble). A turn still running is kept.
    /// </summary>
    internal void ForgetClosedTurn()
    {
        if (current is not { IsRunning: false })
        {
            return;
        }

        current = null;
        // The panel's status row reads the card the transcript names: the model line falls back to the last round, and
        // this notification keeps that read in step with every other place that lets go of the current turn.
        RoundHeaderChanged();
    }

    /// <summary>
    /// Closes the current turn card before a standalone notice that opens no turn of its own: a following assistant message
    /// begins a fresh card, and a notice that is the page's last row leaves no empty card behind.
    /// </summary>
    internal void CloseCurrentForNotice(DateTimeOffset at)
    {
        current?.Finish(null, null, at, replayed: true);
        current = null;
    }

    /// <summary>Re-raises every item's text after a language switch; the items derive their texts from their state.</summary>
    public void RefreshText()
    {
        foreach (var item in items)
        {
            item.RefreshText();
        }
    }

    public void Clear()
    {
        ReleaseImages();
        lock (pendingGate)
        {
            pendingTextStamped = false;
            pendingThinkingStamped = false;
        }

        items.Clear();
        rounds.Clear();
        current = null;
        lastRound = null;
        round = 0;
        lastUserAt = null;
        pendingRound = null;
        pendingUserMessage = null;
        messageRows.Clear();
        OnPropertyChanged(nameof(IsEmpty));
        // The model line reads the card too: a cleared transcript keeps none, so a bound status row must re-read it.
        RoundHeaderChanged();
    }

    /// <summary>
    /// Frees the pictures the rows decoded. A transcript that is cleared, or whose session is closing, owns those bitmaps and
    /// nothing else disposes them: left to the garbage collector, the pixels of a closed session stay resident until Skia's
    /// finalizer runs. The rows stay where they are (a bound view sees an empty slot instead of a rebuilt list) and the images
    /// still in the composer are not touched — they are not transcript rows.
    /// </summary>
    internal void ReleaseImages()
    {
        foreach (var host in rounds)
        {
            foreach (var row in host.Rows)
            {
                ReleaseImages(row);
            }

            // A collapsed round's block rows are gone from the list, but its card still holds every block it ever had — and the
            // card itself is never a row (only its blocks are). Without this, a sub-agent transcript, which collapses each turn
            // when the next begins, would keep every tool image of every finished turn decoded.
            if (host.Card is { } card)
            {
                ReleaseImages(card);
            }
        }
    }

    private static void ReleaseImages(object row)
    {
        switch (row)
        {
            case UserMessageViewModel message:
                foreach (var image in message.Images)
                {
                    image.Release();
                }

                break;
            case ToolRowViewModel tool:
                foreach (var image in tool.Images)
                {
                    image.Release();
                }

                break;
            case TurnBarViewModel bar:
                foreach (var step in bar.Steps)
                {
                    if (step.Tool is { } stepTool)
                    {
                        ReleaseImages(stepTool);
                    }
                }

                break;
            case TurnCardViewModel card:
                foreach (var block in card.Blocks)
                {
                    ReleaseImages(block);
                }

                break;
        }
    }
}
