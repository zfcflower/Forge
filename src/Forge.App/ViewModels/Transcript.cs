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

/// <summary>What one compaction row reads as; the state decides its shape, never a second flag beside it.</summary>
internal enum CompactionRowKind
{
    /// <summary>A compaction still writing its summary: the notice box with the summary streaming inline.</summary>
    Running,

    /// <summary>The newest completed compaction: the divider the transcript's context was cut at.</summary>
    Divider,

    /// <summary>An older completed compaction a later one replaced: a quiet secondary row, no boundary of its own.</summary>
    Superseded,

    /// <summary>A compaction that failed: nothing was compacted.</summary>
    Failed,

    /// <summary>A compaction an interruption settled: nothing was compacted.</summary>
    Interrupted,
}

/// <summary>
/// One compaction row's own content: a boundary divider (collapsed behind the row's own summary), a superseded secondary
/// row, the running/failed notice box, and the spend and summary all of them read from.
/// </summary>
internal sealed class CompactionViewModel : NotifyingObject
{
    private readonly StringBuilder summary = new();
    private string? rendered;
    private bool dirty;
    private TokenUsage? usage;
    private CompactionRowKind kind;
    private bool isExpanded;
    private RelayCommand? toggleCommand;

    public CompactionRowKind Kind => kind;

    /// <summary>The transcript's current boundary: drawn as the divider the context was cut at.</summary>
    public bool IsDivider => kind == CompactionRowKind.Divider;

    /// <summary>A checkpoint a later compaction replaced: one quiet line that still opens its summary.</summary>
    public bool IsSuperseded => kind == CompactionRowKind.Superseded;

    /// <summary>Failed or interrupted: the row has to say nothing was compacted, not that this is a boundary.</summary>
    public bool IsError => kind is CompactionRowKind.Failed or CompactionRowKind.Interrupted;

    /// <summary>Running, failed or interrupted: the notice box shape, with the summary printed inline.</summary>
    public bool IsNotice => kind is CompactionRowKind.Running or CompactionRowKind.Failed or CompactionRowKind.Interrupted;

    /// <summary>
    /// Whether the row holds a completed checkpoint: the divider, or the superseded line it becomes once a later
    /// compaction replaces it.
    /// </summary>
    internal bool IsCompleted => kind is CompactionRowKind.Divider or CompactionRowKind.Superseded;

    /// <summary>
    /// The stored message this checkpoint's retained tail starts at, when it kept one: where the retain boundary goes. Null
    /// for a checkpoint that kept no stored message (a provider-native window).
    /// </summary>
    internal long? KeepSeq { get; private set; }

    public string Title => kind switch
    {
        CompactionRowKind.Divider => CompactionStrings.MarkerTitle(),
        CompactionRowKind.Superseded => CompactionStrings.SupersededTitle(),
        CompactionRowKind.Failed => CompactionStrings.FailedTitle(),
        CompactionRowKind.Interrupted => CompactionStrings.InterruptedTitle(),
        _ => CompactionStrings.RowTitle(),
    };

    public string Summary => rendered ??= summary.ToString();

    /// <summary>
    /// Whether the row has anything to open: a boundary row with an empty summary (a provider-native window carries no
    /// text of its own) shows no chevron and takes no click.
    /// </summary>
    public bool CanExpand => summary.Length > 0;

    /// <summary>The notice box prints its summary under the title; the boundary rows fold it instead.</summary>
    public bool ShowInlineSummary => IsNotice && summary.Length > 0;

    /// <summary>The folded summary panel under the divider or the superseded row, open once the reader asks for it.</summary>
    public bool ShowSummaryPanel => (IsDivider || IsSuperseded) && isExpanded && summary.Length > 0;

    /// <summary>
    /// The panel's meta line: the divider names what is folded and what the compaction spent. The superseded row carries
    /// its spend on the line itself, so its panel is the summary alone.
    /// </summary>
    public bool ShowSummaryMeta => IsDivider && isExpanded;

    public string SummaryHeading => CompactionStrings.SummaryHeading();

    public string UsageText => usage is { } spent && (spent.InputTokens > 0 || spent.OutputTokens > 0)
        ? CompactionStrings.RowUsage(
            SessionInstrumentsViewModel.Scale(spent.InputTokens),
            SessionInstrumentsViewModel.Scale(spent.OutputTokens))
        : string.Empty;

    public bool HasUsage => usage is { } spent && (spent.InputTokens > 0 || spent.OutputTokens > 0);

    /// <summary>Whether a boundary row's summary is open; a notice row has nothing to fold.</summary>
    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (Set(ref isExpanded, value))
            {
                OnPropertyChanged(nameof(ShowSummaryPanel));
                OnPropertyChanged(nameof(ShowSummaryMeta));
            }
        }
    }

    public RelayCommand ToggleCommand => toggleCommand ??= new RelayCommand(() => IsExpanded = !IsExpanded);

    /// <summary>
    /// Buffers one streamed delta; the owner flushes a batch once per UI frame so a binding reading
    /// <see cref="Summary"/> does not copy the whole text for every delta.
    /// </summary>
    internal void Append(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        summary.Append(text);
        dirty = true;
    }

    /// <summary>Raises the summary properties for the deltas buffered since the previous flush.</summary>
    internal void Flush()
    {
        if (!dirty)
        {
            return;
        }

        dirty = false;
        rendered = null;
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ShowInlineSummary));
        OnPropertyChanged(nameof(CanExpand));
    }

    /// <summary>
    /// Settles the row on the summary it wrote: the transcript's boundary divider, or (with <paramref name="superseded"/>)
    /// the quiet row of a checkpoint a later compaction replaced. Both open folded.
    /// </summary>
    internal void Complete(string text, TokenUsage? spent, bool superseded, long? keepSeq)
    {
        summary.Clear();
        summary.Append(text);
        usage = spent;
        KeepSeq = keepSeq;
        kind = superseded ? CompactionRowKind.Superseded : CompactionRowKind.Divider;
        isExpanded = false;
        dirty = false;
        rendered = null;
        NotifyAll();
    }

    /// <summary>Demotes a boundary the moment a newer compaction replaces it: the same row, now a superseded one.</summary>
    internal void MarkSuperseded()
    {
        if (kind != CompactionRowKind.Divider)
        {
            return;
        }

        kind = CompactionRowKind.Superseded;
        isExpanded = false;
        NotifyAll();
    }

    /// <summary>
    /// Promotes a superseded line back to the boundary: the compaction that replaced it left the transcript again (a revert
    /// cut it away), so this row is the newest checkpoint once more.
    /// </summary>
    internal void MarkDivider()
    {
        if (kind != CompactionRowKind.Superseded)
        {
            return;
        }

        kind = CompactionRowKind.Divider;
        NotifyAll();
    }

    internal void Fail(string error, TokenUsage? spent, bool interrupted)
    {
        summary.Clear();
        summary.Append(error);
        usage = spent;
        kind = interrupted ? CompactionRowKind.Interrupted : CompactionRowKind.Failed;
        isExpanded = false;
        dirty = false;
        rendered = null;
        NotifyAll();
    }

    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(UsageText));
        OnPropertyChanged(nameof(SummaryHeading));
    }

    private void NotifyAll()
    {
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(CanExpand));
        OnPropertyChanged(nameof(ShowInlineSummary));
        OnPropertyChanged(nameof(ShowSummaryPanel));
        OnPropertyChanged(nameof(ShowSummaryMeta));
        OnPropertyChanged(nameof(UsageText));
        OnPropertyChanged(nameof(HasUsage));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsDivider));
        OnPropertyChanged(nameof(IsSuperseded));
        OnPropertyChanged(nameof(IsNotice));
        OnPropertyChanged(nameof(IsExpanded));
    }
}

/// <summary>A standalone compaction row between turns.</summary>
internal sealed class CompactionItemViewModel(CompactionViewModel content) : TranscriptItemViewModel
{
    public CompactionViewModel Content { get; } = content;

    public override void RefreshText() => Content.RefreshText();
}

/// <summary>A compaction row inside the running turn card, before the request it made room for.</summary>
internal sealed class TurnCompactionViewModel(CompactionViewModel content) : TurnBlockViewModel
{
    public CompactionViewModel Content { get; } = content;

    public override void RefreshText() => Content.RefreshText();
}

/// <summary>
/// The retain boundary as a turn of its own: the row above the stored message a compaction's retained tail starts at, so
/// the transcript says from where down the history is still sent. It carries no state of its own.
/// </summary>
internal sealed class KeepBoundaryItemViewModel : TranscriptItemViewModel
{
    public string Text => CompactionStrings.KeepBoundary();

    public override void RefreshText() => OnPropertyChanged(nameof(Text));
}

/// <summary>The same retain boundary as a block inside the turn card whose message opens the retained tail.</summary>
internal sealed class TurnKeepBoundaryViewModel : TurnBlockViewModel
{
    public string Text => CompactionStrings.KeepBoundary();

    public override void RefreshText() => OnPropertyChanged(nameof(Text));
}


/// <summary>The question stub/receipt row at an <c>ask_user_question</c> call's place in the transcript.</summary>
internal sealed class TurnQuestionViewModel(ToolRowViewModel row) : TurnBlockViewModel
{
    public ToolRowViewModel Row { get; } = row;

    public override void RefreshText() => Row.RefreshText();
}

/// <summary>Base of the blocks inside a turn card: reply text, tool rows and notes, in arrival order.</summary>
internal abstract class TurnBlockViewModel : ObservableObject
{
    /// <summary>The card this block belongs to; set when the card adds it. The flat transcript row needs it to find its turn.</summary>
    public TurnCardViewModel? Turn { get; internal set; }

    /// <summary>Re-raises the block's text properties in the current UI language; see <see cref="TranscriptItemViewModel.RefreshText"/>.</summary>
    public virtual void RefreshText()
    {
    }
}

/// <summary>
/// One run of reply text. The text streams into a <see cref="StreamingMarkdown" /> document that commits block boundaries as
/// they close, so a flush hands the view only the new blocks and the unfinished tail instead of re-laying out the whole reply.
/// </summary>
internal sealed class TurnTextViewModel : TurnBlockViewModel
{
    private readonly StreamingMarkdown document = new();
    private LocText placeholder;
    private bool isStreaming = true;

    /// <summary>Raised on the UI thread after <see cref="Append"/> or <see cref="Complete"/> changed the document.</summary>
    public event EventHandler? ContentChanged;

    /// <summary>The incremental document the chat view renders.</summary>
    public StreamingMarkdown Document => document;

    public bool IsStreaming
    {
        get => isStreaming;
        private set => Set(ref isStreaming, value);
    }

    /// <summary>
    /// True for the stretches of reply text that were cut by a later step: they are the turn's narration, shown muted and
    /// clamped. A streaming stretch is the answer until a step cuts it off - the card sets this when it seals the text.
    /// </summary>
    public bool IsIntermediate
    {
        get => isIntermediate;
        internal set
        {
            if (Set(ref isIntermediate, value))
            {
                OnPropertyChanged(nameof(IsFinal));
                OnPropertyChanged(nameof(ToggleLabel));
            }
        }
    }

    private bool isIntermediate;
    private bool isExpanded;
    private bool wasLong;
    private RelayCommand? toggleCommand;

    public bool IsFinal => !isIntermediate;

    /// <summary>A narration longer than this opens clamped with a "show all" toggle; a short one has nothing to clamp.</summary>
    public bool IsLong => document.SourceLength > 240;

    /// <summary>Clamped and long enough to be clipped: the fade and the toggle hang off this one answer.</summary>
    public bool IsClamped => IsLong && !isExpanded;

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (Set(ref isExpanded, value))
            {
                OnPropertyChanged(nameof(ToggleLabel));
                OnPropertyChanged(nameof(ClampMaxHeight));
                OnPropertyChanged(nameof(IsClamped));
            }
        }
    }


    public string ToggleLabel => isExpanded ? TurnBarText.CollapseAll : TurnBarText.ExpandAll;

    /// <summary>The narration's ceiling: three lines while clamped, none once the user asks for all of it.</summary>
    public double ClampMaxHeight => isExpanded ? double.PositiveInfinity : 57;

    /// <summary>The badge above a narration: what this text is, so it is never read as the turn's answer.</summary>
    public string Badge => TurnBarText.Narration;

    /// <summary>How far into the turn this text arrived: the narration's `+3.4s`, set by the card when it opens the block.</summary>
    public TimeSpan Offset { get; init; }

    public string BadgeTime => "+" + TextFormat.Duration(Offset);

    public RelayCommand ToggleCommand => toggleCommand ??= new RelayCommand(() => IsExpanded = !IsExpanded);


    /// <summary>Whether to show the "the model returned no text" placeholder instead of content.</summary>
    public bool HasPlaceholder => !placeholder.IsEmpty;

    /// <summary>The placeholder in the current language; empty unless the reply arrived empty.</summary>
    public string PlaceholderText => placeholder.Resolve();

    /// <summary>The reply's whole text, exactly as it arrived; the placeholder of a reply that never arrived is not text.</summary>
    public string CopyText => document.Source;

    public void Append(string chunk)
    {
        if (chunk.Length == 0)
        {
            return;
        }

        document.Append(chunk);
        var longNow = document.SourceLength > 240;
        if (longNow != wasLong)
        {
            wasLong = longNow;
            OnPropertyChanged(nameof(IsLong));
            OnPropertyChanged(nameof(IsClamped));
        }

        RaiseContentChanged();
    }

    /// <summary>Closes the reply; idempotent, so a text block cut off by a tool row can be sealed and finished alike.</summary>
    public void Complete()
    {
        if (!isStreaming)
        {
            return;
        }

        IsStreaming = false;
        document.Complete();
        if (document.IsEmpty)
        {
            placeholder = SessionStrings.TurnNoTextText();
            OnPropertyChanged(nameof(PlaceholderText));
            OnPropertyChanged(nameof(HasPlaceholder));
        }

        var longNow = document.SourceLength > 240;
        if (longNow != wasLong)
        {
            wasLong = longNow;
            OnPropertyChanged(nameof(IsLong));
            OnPropertyChanged(nameof(IsClamped));
        }

        RaiseContentChanged();
    }

    /// <summary>The turn ended on this text: it is the answer, not narration, and it is closed for good.</summary>
    internal void MarkFinal()
    {
        IsIntermediate = false;
        Complete();
    }

    public override void RefreshText()
    {
        OnPropertyChanged(nameof(PlaceholderText));
        OnPropertyChanged(nameof(ToggleLabel));
    }

    private void RaiseContentChanged() => ContentChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// One stretch of the model's reasoning, in its turn card's own place in the block order. It streams like reply text but
/// carries no Markdown: collapsed (the default) the row shows the first line, opened it shows the whole text, so a long chain
/// of thought never pushes the answer out of sight. The row keeps only the gist once the stored message is known
/// (<see cref="TurnThinkingViewModel.FromStored"/> / <see cref="TurnThinkingViewModel.AttachSource"/>); the drawer reads
/// the text back from the store when the stretch is selected.
/// </summary>
internal sealed class TurnThinkingViewModel : TurnBlockViewModel
{
    private string? raw;
    private StringBuilder? text;
    private string? materialized;
    private string? gist;
    private string? loadedText;
    private TranscriptMessageSource? source;
    private long sourceSeq;
    private int sourceBlock;
    private Task textVerification = Task.CompletedTask;
    private bool isStreaming = true;
    /// <summary>True while the model is still reasoning: the timeline node wears the running state until it stops.</summary>
    public bool IsStreaming
    {
        get => isStreaming;
        private set => Set(ref isStreaming, value);
    }


    /// <summary>
    /// The reasoning as it arrived, with runs of blank lines collapsed to one: providers separate paragraphs with one or two
    /// empty lines, and three or more read as a hole in the block rather than as spacing.
    /// </summary>
    public string Text
    {
        get
        {
            if (loadedText is not null)
            {
                return loadedText;
            }

            if (materialized is not null)
            {
                return materialized;
            }

            if (text is { } buffer)
            {
                materialized = Collapse(buffer.ToString());
                return materialized;
            }

            if (raw is { } value)
            {
                materialized = Collapse(value);
                raw = materialized;
                return materialized;
            }

            return string.Empty;
        }
    }

    /// <summary>
    /// A reasoning stretch rebuilt from a stored message: only its gist and stored position are kept; the text itself is
    /// read back by the drawer when the step is selected (<see cref="LoadDrawerTextAsync"/>).
    /// </summary>
    internal static TurnThinkingViewModel FromStored(string storedText, TranscriptMessageSource messageSource, long seq, int blockIndex)
    {
        return new TurnThinkingViewModel
        {
            source = messageSource,
            sourceSeq = seq,
            sourceBlock = blockIndex,
            gist = FirstLine(storedText.AsSpan()),
        };
    }

    /// <summary>Whether the drawer needs the store to show this stretch's text.</summary>
    internal bool NeedsDrawerText =>
        source is not null && sourceSeq > 0 && loadedText is null && raw is null && text is null && materialized is null;

    /// <summary>The store check that verifies the stored block before the streamed text is dropped (tests await it).</summary>
    internal Task TextVerification => textVerification;

    /// <summary>
    /// Reads the stored block this stretch was written as (the drawer's one selected step). A block that is not found
    /// leaves the text unread rather than settling it empty, so a later attempt can still read it.
    /// </summary>
    internal async Task LoadDrawerTextAsync(CancellationToken ct)
    {
        if (source is null || sourceSeq <= 0)
        {
            return;
        }

        var stored = await source.ReadThinkingAsync(sourceSeq, sourceBlock, ct).ConfigureAwait(true);
        ct.ThrowIfCancellationRequested();
        if (stored is null)
        {
            return;
        }

        loadedText = Collapse(stored);
        OnPropertyChanged(nameof(Text));
    }

    /// <summary>Drops what the drawer loaded for this stretch (the selection moved or the drawer closed).</summary>
    internal void ReleaseDrawerText()
    {
        if (loadedText is null)
        {
            return;
        }

        loadedText = null;
        OnPropertyChanged(nameof(Text));
    }

    /// <summary>
    /// Binds a live stretch to the stored message it became and, once the store hands the block back, drops the text it
    /// streamed keeping only its gist: the drawer reads the text back by the stored position from now on. A missing block or
    /// a store failure keeps the streamed text and logs a line, so the drawer is never left empty.
    /// </summary>
    internal void AttachSource(TranscriptMessageSource messageSource, long seq, int blockIndex)
    {
        if (sourceSeq > 0)
        {
            return;
        }

        source = messageSource;
        sourceSeq = seq;
        sourceBlock = blockIndex;
        gist = ComputeGist();
        textVerification = VerifyAndDropTextAsync(seq, blockIndex);
    }

    private async Task VerifyAndDropTextAsync(long seq, int blockIndex)
    {
        string? stored;
        try
        {
            stored = await source!.ReadThinkingAsync(seq, blockIndex, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException
            or ObjectDisposedException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Session.ZLogWarning($"drawer text read failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        if (stored is null)
        {
            AppLogs.Session.ZLogWarning($"drawer text read failed: the thinking block {blockIndex} was not found at seq {seq}");
            return;
        }

        raw = null;
        text = null;
        materialized = null;
        OnPropertyChanged(nameof(Text));
    }

    private static string Collapse(string raw)
    {
        if (raw.IndexOf("\n\n", StringComparison.Ordinal) < 0)
        {
            return raw;
        }

        // One line break between paragraphs: the text block's own line height (1.6x the font size) is the spacing, so a
        // literal blank line would double it and read as a hole in the block.
        var builder = new StringBuilder(raw.Length);
        var newlines = 0;
        foreach (var character in raw)
        {
            if (character == '\n')
            {
                if (++newlines <= 1)
                {
                    builder.Append(character);
                }

                continue;
            }

            newlines = 0;
            builder.Append(character);
        }

        return builder.ToString();
    }

    public void Append(string chunk)
    {
        if (chunk.Length == 0)
        {
            return;
        }

        if (text is null && raw is null)
        {
            raw = chunk;
        }
        else
        {
            if (text is null)
            {
                text = new StringBuilder(raw!.Length + chunk.Length);
                text.Append(raw);
                raw = null;
            }

            text.Append(chunk);
        }

        materialized = null;
        OnPropertyChanged(nameof(Text));
    }

    /// <summary>
    /// The reasoning's first line, capped: what a list row can say about a reasoning step without materializing the whole text.
    /// Only the head of the buffer is read, so a step still streaming costs one small copy, and an already-read stretch reuses
    /// the string it materialized.
    /// </summary>
    internal string Gist => gist ?? ComputeGist();

    private string ComputeGist()
    {
        if (materialized is { } whole)
        {
            return FirstLine(whole.AsSpan());
        }

        var head = raw is { } value
            ? value.AsSpan(0, Math.Min(value.Length, GistScan))
            : text is { } buffer ? buffer.ToString(0, Math.Min(buffer.Length, GistScan)).AsSpan() : [];

        // A scan that ended mid-line cannot tell whether the line goes on: the cap is what marks it as cut.
        var cut = head.Length == GistScan && head.IndexOfAny('\r', '\n') < 0;
        var line = FirstLine(head);
        return cut ? line + "…" : line;
    }

    /// <summary>How much of a reasoning stretch the one-line gist reads; a row shows ~120 characters at 11px in the drawer.</summary>
    private const int GistScan = 240;

    /// <summary>The first non-empty line of <paramref name="text"/>, trimmed and capped for a list row.</summary>
    private static string FirstLine(ReadOnlySpan<char> text)
    {
        var remaining = text.TrimStart();
        while (!remaining.IsEmpty)
        {
            var end = remaining.IndexOfAny('\r', '\n');
            var line = end < 0 ? remaining : remaining[..end];
            if (!line.IsWhiteSpace())
            {
                var trimmed = line.Trim();
                return trimmed.Length <= GistLimit ? trimmed.ToString() : string.Concat(trimmed[..GistLimit], "…");
            }

            if (end < 0)
            {
                break;
            }

            remaining = remaining[(end + 1)..].TrimStart();
        }

        return string.Empty;
    }

    /// <summary>How much of that line the row keeps; the rest is the drawer's job.</summary>
    private const int GistLimit = 120;

    /// <summary>Closes the reasoning stretch; idempotent, like the reply text it precedes.</summary>
    public void Complete()
    {
        if (text is { } buffer)
        {
            raw = buffer.ToString();
            text = null;
        }

        if (isStreaming)
        {
            IsStreaming = false;
        }
    }

}

/// <summary>A note inside a turn card, such as a redirected or stopped sub-agent.</summary>
internal sealed class TurnNoticeViewModel(
    LocText text,
    bool isError,
    TimelineNodeKind kind = TimelineNodeKind.Notice,
    bool fromUser = false,
    string? fullText = null)
    : TurnBlockViewModel
{
    /// <summary>The note in the current language, resolved when the note is rendered.</summary>
    public string Text => text.Resolve();

    public bool IsError { get; } = isError;

    /// <summary>Which timeline node the note wears; a denied approval is <see cref="TimelineNodeKind.Approval"/>.</summary>
    public TimelineNodeKind Kind { get; } = kind;

    /// <summary>
    /// The note carries the user's own words (a delivered interjection): it reads at body size in the primary colour, like the
    /// message bubble it stands for, instead of the muted caption every other note uses.
    /// </summary>
    public bool FromUser { get; } = fromUser;

    /// <summary>
    /// The whole words the note stands for, uncapped. A delivered interjection's line on the card is capped, and once
    /// the chip has left the strip this hover is the only place the thousands of characters another session handed
    /// back stay readable. Every note but a text-bearing interjection leaves it null, and a null tip draws no tooltip.
    /// </summary>
    public string? FullText => fullText;

    public override void RefreshText() => OnPropertyChanged(nameof(Text));
}

/// <summary>
/// How a turn ended, for the round-end divider: a completed turn shows its tokens and rate, any other outcome shows
/// its status with the tokens as unknown. Mirrors <see cref="Forge.Core.Storage.TurnMetricStatus"/> for the values the
/// transcript itself can tell apart; the metrics table is the authority, the card only seeds from it on replay.
/// </summary>
internal enum TurnEndStatus
{
    Completed,
    Stopped,
    Failed,
    Limit,
}

/// <summary>
/// One agent turn: a light card whose header carries "第 N 轮 · 时间 · 耗时 · 输入/输出 token" and whose body is the tree of
/// reply text and tool rows. A token side the provider never reported is shown as "—".
/// </summary>
internal sealed class TurnCardViewModel : TranscriptItemViewModel
{
    private readonly DateTimeOffset startedAt;
    private Dictionary<string, ToolRowViewModel>? toolRows;

    /// <summary>
    /// The rows whose call has answered, by call id, so a result the harness amends finds its row - also after the card
    /// finished, because the amend rides the frame coalescer and can land behind the turn's end. The card holds these rows anyway.
    /// </summary>
    private Dictionary<string, ToolRowViewModel>? finishedRows;
    private readonly ObservableCollection<TurnBlockViewModel> blocks = [];
    private TurnTextViewModel? openText;
    private TurnThinkingViewModel? openThinking;
    private TurnStepViewModel? openThinkingStep;
    private TurnBarViewModel? openBar;
    private readonly List<TurnBarViewModel> bars = [];
    private readonly List<TurnStepViewModel> steps = [];
    private Dictionary<string, TurnStepViewModel>? toolSteps;
    private Dictionary<string, TurnBarViewModel>? callBars;

    /// <summary>Live reasoning stretches since the last stored assistant message: the card binds them to their stored positions
    /// when <c>AgentAssistantPersisted</c> reports the message's seq (see <see cref="AttachAssistantPersisted"/>).</summary>
    private List<TurnThinkingViewModel>? unboundThinking;

    /// <summary>
    /// Where each stored message's blocks begin, by the message's stored seq: a compaction's retain boundary is drawn above
    /// the block that opens the message its retained tail starts at. The block is kept by reference, not by index, because a
    /// replayed card merges its bars after the replay (see <c>CollapseReplayBars</c>) and an index would drift with them. A
    /// live card records the opening block when the message is persisted
    /// (see <see cref="AttachAssistantPersisted"/>) or, for a tool-only message, when its call opens a bar
    /// (see <see cref="AddTool"/>); a replayed card records it when the message is replayed
    /// (see <see cref="NoteAssistantMessage"/>).
    /// </summary>
    private Dictionary<long, TurnBlockViewModel>? messageStarts;

    /// <summary>
    /// The first block the live assistant message now streaming produced (reply text, or the bar its reasoning opened):
    /// the retain boundary for that message lands above it once the message is stored
    /// (see <see cref="AttachAssistantPersisted"/>).
    /// </summary>
    private TurnBlockViewModel? liveMessageStart;

    /// <summary>
    /// Whether this card is being built from stored messages: each bar then keeps the reasoning view its message produced and
    /// the stored steps claim them back, so a segment gets its own words instead of an empty step. A live card never tracks them.
    /// </summary>
    internal bool IsReplay { get; set; }

    /// <summary>
    /// This turn's steps as the stored row records them (see <see cref="TurnStepsJson"/>): filled at the turn's end, empty
    /// for a turn that ran no step at all. The metrics recorder reads it; nothing else does.
    /// </summary>
    internal string StepsJson { get; private set; } = string.Empty;
    private TurnFootnoteViewModel? footnoteRow;
    private TurnDividerViewModel? dividerRow;
    private TurnWorkingViewModel? workingRow;
    private TurnMetaViewModel? metaRow;
    private LocText footnote;
    private TimeSpan? lastElapsed;
    private bool isExpanded = true;
    private bool isRunning = true;
    private bool isStopping;
    private int inputTokens;
    private int outputTokens;
    private int cacheReadTokens;
    private int cacheWriteTokens;
    private int cacheWrite1hTokens;
    private StopReason stop = StopReason.EndTurn;
    private bool sawUsage;

    /// <summary>
    /// How long the model spent streaming this turn's answers: the sum of the agent's stream-time differences since the
    /// turn began (see <see cref="NoteStream"/>), or the row's <c>stream_ms</c> for a replayed turn. It is the divider's
    /// output-rate denominator; the wall clock (<see cref="Elapsed"/>) stays the "耗时" segment. Zero means the turn
    /// streamed nothing — a fact, never an unknown.
    /// </summary>
    internal TimeSpan StreamElapsed { get; private set; }

    /// <summary>Every tool call this card saw start, including a late result whose call row never opened.</summary>
    private int toolCallsTotal;

    /// <summary>A replayed tool count from <c>turn_metrics</c>, used only while the replay itself saw no tool call.</summary>
    private int? seededToolCalls;

    /// <summary>The provider and model the metrics table recorded for this turn; live turns never know them.</summary>
    private string? providerName;
    private string? modelName;

    /// <summary>The reasoning step the turn ran with: stamped at the turn's start, or seeded from its metrics row.</summary>
    private ThinkingEffort? effort;

    /// <summary>The failure text the metrics table recorded; the tooltip shows it when the turn left no footnote.</summary>
    private string? seededError;

    public TurnCardViewModel(int round, DateTimeOffset startedAt)
    {
        Round = round;
        this.startedAt = startedAt;
        Blocks = new ReadOnlyObservableCollection<TurnBlockViewModel>(blocks);
    }

    public int Round { get; internal set; }

    /// <summary>When the turn began (live) or when its user message was stored (replay).</summary>
    internal DateTimeOffset StartedAt => startedAt;

    public ReadOnlyObservableCollection<TurnBlockViewModel> Blocks { get; }

    public string? Footnote => footnote.IsEmpty ? null : footnote.Resolve();

    public bool HasFootnote => !footnote.IsEmpty;

    /// <summary>Main-session turns are always expanded; a sub-agent folds every turn but the newest, from its round-end row.</summary>
    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (Set(ref isExpanded, value))
            {
                Owner?.ExpandedChanged(this);
            }
        }
    }

    /// <summary>The transcript whose round list shows this card; it keeps the card's block rows in step.</summary>
    internal TranscriptViewModel? Owner { get; set; }

    /// <summary>The round container that hosts this turn's rows, set by the transcript when the turn begins.</summary>
    internal TranscriptRoundViewModel? Host { get; set; }

    /// <summary>The row after the card's blocks that shows the footnote; created on first use.</summary>
    internal TurnFootnoteViewModel FootnoteRow => footnoteRow ??= new TurnFootnoteViewModel(this);

    /// <summary>The "what happens next" row of a running turn; created on first use.</summary>
    internal TurnWorkingViewModel WorkingRow => workingRow ??= new TurnWorkingViewModel(this);

    /// <summary>Whether Stop was pressed and the turn has not confirmed its end yet: its working row and live line are gone.</summary>
    internal bool IsStopping => isStopping;

    /// <summary>
    /// Whether the turn is running but has nothing in flight to show. The working row speaks then: it is the difference
    /// between "the agent is thinking" and "the case is closed", which an empty transcript would otherwise leave to the clock.
    /// </summary>
    public bool IsWorking => isRunning && !isStopping && !IsProducing;

    /// <summary>Stop was pressed: the working row and the live line leave in the same frame.</summary>
    internal void MarkStopping()
    {
        if (isStopping || !isRunning)
        {
            return;
        }

        isStopping = true;
        metaRow?.Refresh();
        NotifyWorking();
    }

    /// <summary>A stop the server did not confirm puts the running turn back on screen.</summary>
    internal void ClearStopping()
    {
        if (!isStopping)
        {
            return;
        }

        isStopping = false;
        metaRow?.Refresh();
        NotifyWorking();
    }

    /// <summary>The last bar the turn opened, or null: the one whose header carries what the turn is doing right now.</summary>
    internal TurnBarViewModel? LastBar => bars.Count > 0 ? bars[^1] : null;

    /// <summary>Whether the process block already has a card to carry the running state.</summary>
    internal bool HasBars => bars.Count > 0;

    /// <summary>Something is streaming or a tool is running: the turn's own content already says what it is doing.</summary>
    private bool IsProducing
    {
        get
        {
            if (openText is { IsStreaming: true } || openThinking is { IsStreaming: true })
            {
                return true;
            }

            foreach (var bar in bars)
            {
                if (bar.Active is not null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private void NotifyWorking()
    {
        // What the turn is doing belongs on its last bar's header, not in a row of its own (see TurnBarViewModel.LiveText).
        LastBar?.RaiseHeader();
        Owner?.WorkingChanged(this);
    }

    /// <summary>The user message that opened this turn, set by the transcript when the turn begins.</summary>
    internal UserMessageViewModel? UserMessage { get; set; }

    /// <summary>
    /// What the user sent to open this turn (text and attachments), kept so a failed turn can be replayed unchanged.
    /// Set by the session that starts the turn; a replayed or sub-agent turn has none and is never offered a retry.
    /// </summary>
    internal ComposerPrompt? Prompt { get; set; }

    /// <summary>
    /// Whether this turn may be replayed as-is: it failed and ran no tool call, so replaying it cannot repeat a side effect.
    /// A turn that already ran one is never offered — `shell`, `write` or a `git push` would happen twice — and a stopped or
    /// token-limited turn is no failure to retry. Reply text or reasoning already streamed does not block it: a stream that
    /// dies mid-answer was never persisted, which is exactly the shape worth re-sending. The live half (is the session
    /// writable and quiet, is a resume already waiting) belongs to the owning session and is asked through
    /// <see cref="TranscriptViewModel.CanRetry"/>.
    /// </summary>
    internal bool CanRetry =>
        Prompt is not null &&
        EndStatus == TurnEndStatus.Failed &&
        toolCallsTotal == 0 &&
        Owner?.CanRetry(this) == true;

    /// <summary>Replays this turn through the owning session's own turn entry point; see <see cref="TranscriptViewModel.RetryTurn"/>.</summary>
    internal Task RetryAsync() => Owner?.RetryAsync(this) ?? Task.CompletedTask;

    /// <summary>
    /// Whether this turn may be <em>continued</em> instead of replayed: it failed after it had already run a tool, so replaying
    /// the prompt would repeat side effects while leaving the work undone is the only alternative. It sends a continue
    /// instruction into the same session — history, tool results and all — through the ordinary turn path, which is what a user
    /// does by hand; <see cref="CanRetry"/> stays the cheaper replay for the shape where nothing happened yet, and the two are
    /// never offered together. The live half is the session's, asked through <see cref="TranscriptViewModel.CanResume"/>.
    /// </summary>
    internal bool CanResume =>
        Prompt is not null &&
        EndStatus == TurnEndStatus.Failed &&
        toolCallsTotal > 0 &&
        Owner?.CanResume(this) == true;

    /// <summary>Continues this turn through the owning session's own turn entry point; see <see cref="TranscriptViewModel.ResumeTurn"/>.</summary>
    internal Task ResumeAsync() => Owner?.ResumeAsync(this) ?? Task.CompletedTask;

    /// <summary>Lets the live half of <see cref="CanRetry"/> and <see cref="CanResume"/> change without a new footnote.</summary>
    internal void RefreshRetry() => footnoteRow?.RefreshRetry();

    /// <summary>
    /// How this turn ended. Live turns derive it from the footnote and the stop reason when they finish; replayed turns
    /// start as completed (a replayed finish carries no outcome) and are corrected from <c>turn_metrics</c>.
    /// </summary>
    internal TurnEndStatus EndStatus { get; private set; } = TurnEndStatus.Completed;

    /// <summary>The row after the footnote that closes the turn with its metrics; created on first use.</summary>
    internal TurnDividerViewModel DividerRow => dividerRow ??= new TurnDividerViewModel(this);

    /// <summary>Lets an already-built divider row re-read the fold state, without building one that does not exist yet.</summary>
    internal void NotifyExpanded() => dividerRow?.RefreshExpanded();

    /// <summary>The divider only exists once the turn is over; a running turn shows no metrics.</summary>
    internal bool HasDivider => !IsRunning;

    /// <summary>
    /// The card's own tool-call count: one per call, whatever order its start and its result arrived in (see <see
    /// cref="AddTool"/>), which is the count the metrics table records. A replay that recorded no call but has a metrics row
    /// falls back to that row's count.
    /// </summary>
    internal int ToolCount => toolCallsTotal > 0 ? toolCallsTotal : seededToolCalls ?? 0;

    /// <summary>How many bars the turn drew: the segments count the first bar's meta line prints.</summary>
    internal int BarCount => bars.Count;

    /// <summary>How many steps the turn ran, thinking and tools alike.</summary>
    internal int StepCount => steps.Count;

    /// <summary>`43 步 · 3 段执行 · 工具 9 · 1m 05s`: the line above the turn's first bar. The time is the round's own wall
    /// clock, not the sum of its steps: a round also spends time queueing, waiting for approvals and streaming between steps,
    /// and the reader asking how long the round took is answered by the clock the round itself ran on. The tool count used to
    /// ride the round-end rule; it is a fact about the round, so it stands with the round's other numbers.</summary>
    internal string BarMetaText => TurnBarText.Steps(StepCount)
        + " · " + TurnBarText.Stages(BarCount)
        + " · " + TurnBarText.Tools(ToolCount)
        + " · " + (TurnClock is { } clock ? TextFormat.Duration(clock) : TextFormat.None);

    /// <summary>The provider and model that ran the turn: the composer's choice stamped when the turn began, or what the
    /// metrics table recorded for a replayed one. Null when neither source knew.</summary>
    internal string? ModelName => modelName;

    /// <summary>The provider half of the same reference; the sub-agent's replayed instruments read both back from the
    /// turn's stored metrics row.</summary>
    internal string? ProviderName => providerName;

    /// <summary>The reasoning step the turn ran with; null for a turn nobody recorded one for.</summary>
    internal ThinkingEffort? Effort => effort;

    /// <summary>
    /// The turn's model in the standard form every divider uses — <c>provider/model:effort</c>, the provider and the step
    /// omitted when they are unknown — and null when nothing named the model at all.
    /// </summary>
    internal string? ModelLabel => modelName is { Length: > 0 }
        ? TurnDividerText.ModelLabel(providerName, modelName, effort)
        : null;

    /// <summary>Stamps the live turn's model on the card, at the turn's start, so the divider line and tooltip can show it.</summary>
    internal void NoteModel(string? provider, string? model, ThinkingEffort? level = null)
    {
        if (string.IsNullOrEmpty(provider) && string.IsNullOrEmpty(model))
        {
            return;
        }

        providerName = provider;
        modelName = model;
        effort = level;
        dividerRow?.RefreshText();
        Owner?.RoundHeaderChanged();
    }

    /// <summary>Adds what one <c>AgentTurnCompleted</c> streamed since the previous one (the event carries the instance's
    /// cumulative time) and lets the divider re-read its line: only this moves, so only this needs a refresh. No
    /// allocation, and a non-positive difference is ignored because a counter that went backwards streamed nothing.</summary>
    internal void NoteStream(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero)
        {
            return;
        }

        StreamElapsed += elapsed;
        dividerRow?.RefreshText();
    }

    /// <summary>
    /// The standard model reference (<c>provider/model:effort</c>), or "—" when nothing knew it. The round-end rule and its hover
    /// stopped printing it; the one place that still does is a sub-agent's turn header above its task bubble.
    /// </summary>
    internal string DividerModelText => ModelLabel ?? TextFormat.None;

    /// <summary>
    /// What the round-end rule appends to its tokens: <c> · $0.0123 · R 3,222 · RC 97.0%</c>. The letters are the strip's own
    /// (<c>session.strip.usage.cacheRead</c> / <c>session.strip.usage.cache</c>), so the composer's readout and this rule shorten
    /// the same numbers the same way; the price carries no letter there either, and a side nobody knows is left out rather than
    /// printed as a zero.
    /// </summary>
    internal string DividerSpendText
    {
        get
        {
            if (ReportedUsage is not { } usage)
            {
                return string.Empty;
            }

            var parts = new StringBuilder();
            if (Owner?.ResolveCost?.Invoke(usage, providerName, modelName) is { Length: > 0 } cost)
            {
                Append(cost);
            }

            Append(InstrumentsStrings.SessionStripUsageCacheRead(TextFormat.Number(usage.CacheReadTokens)));
            Append(InstrumentsStrings.SessionStripUsageCache(
                (SessionUsageMath.CacheHitRatio(usage) * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%"));
            return parts.ToString();

            void Append(string part) => parts.Append(" · ").Append(part);
        }
    }

    /// <summary>The user-visible text of the footnote, for the divider's status line; null when the turn went through.</summary>
    internal string? ErrorSummary => footnote.IsEmpty ? seededError : footnote.Resolve();

    /// <summary>
    /// This turn's token snapshot, all five columns — or null when it must read as unknown: a turn the provider said nothing
    /// about. A stopped or failed turn still shows what it spent before it ended: the spend is real, the cost panel prices it,
    /// and a session that burned millions of tokens into a failure must not read as free.
    /// </summary>
    internal TokenUsage? ReportedUsage =>
        sawUsage
            ? new TokenUsage(inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens, cacheWrite1hTokens)
            : null;

    public bool IsRunning
    {
        get => isRunning;
        private set => Set(ref isRunning, value);
    }

    public bool HasUsage => sawUsage;

    public TokenUsage Usage => new(inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens, cacheWrite1hTokens);

    /// <summary>
    /// Seeds what a stored conversation cannot reconstruct (wall clock, stream time, outcome, identity) from the turn's
    /// metrics row. Only fills what the replay did not already measure: a measured elapsed time and a counted tool call stay.
    /// The outcome always follows the table — a replayed finish carries no outcome of its own.
    /// <para>The row never renumbers the card it is paired with: a page's round numbers are one sequence, and taking a row's
    /// number card by card is what made two neighbouring rounds read the same "第 N 轮" when the table skipped a turn or
    /// repeated one. What the rows correct is where the page's sequence starts, once for the whole page (see
    /// <see cref="TranscriptViewModel.ShiftRoundNumbers"/>).</para>
    /// </summary>
    internal void SeedReplayMetrics(TurnMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);

        var duration = metric.EndedAt - metric.StartedAt;
        if (lastElapsed is null && duration >= TimeSpan.Zero)
        {
            lastElapsed = duration;
            OnPropertyChanged(nameof(Elapsed));
        }

        if (toolCallsTotal == 0 && metric.ToolCalls is { } tools && tools >= 0)
        {
            seededToolCalls = tools;
        }

        // The stream time is a seed, not a difference: a replayed card measured none of its own, so the row's total is
        // assigned rather than added (a live card is never seeded — its time arrives through NoteStream). Assigning keeps
        // the seed idempotent if the history is loaded twice, like the other two seeds above. <c>stream_ms</c> is never
        // null, so this happens unconditionally: a replayed turn that streamed nothing reads zero, which the rate turns
        // into "—" instead of falling back to the wall clock.
        StreamElapsed = metric.StreamElapsed;

        EndStatus = metric.Status switch
        {
            TurnMetricStatus.Completed => TurnEndStatus.Completed,
            TurnMetricStatus.Stopped => TurnEndStatus.Stopped,
            TurnMetricStatus.Limit => TurnEndStatus.Limit,
            _ => TurnEndStatus.Failed,
        };

        // A failed or stopped turn has no completion message to replay its spend from; when the messages carried none, the
        // metrics row is the only record of it. A completed turn keeps the message-derived usage it already replayed.
        if (!sawUsage
            && EndStatus != TurnEndStatus.Completed
            && (metric.InputTokens is not null || metric.OutputTokens is not null
                || metric.CacheReadTokens is not null || metric.CacheWriteTokens is not null || metric.CacheWrite1hTokens is not null))
        {
            AddUsage(
                new TokenUsage(
                    metric.InputTokens ?? 0,
                    metric.OutputTokens ?? 0,
                    metric.CacheReadTokens ?? 0,
                    metric.CacheWriteTokens ?? 0,
                    metric.CacheWrite1hTokens ?? 0),
                StopReason.EndTurn);
        }
        providerName ??= metric.Provider;
        modelName ??= metric.Model;
        effort ??= metric.Effort;
        seededError ??= metric.Error;
        SeedReplaySteps(metric.StepsJson);
        dividerRow?.RefreshText();
        Owner?.RoundHeaderChanged();
    }

    /// <summary>
    /// Rebuilds the turn's bars from the step list its metrics row stored. The replay built one bar per run of tool calls
    /// with the moments it saw (the page has no live clock), so the stored lengths replace them here: a tool step keeps the
    /// row its own message produced, and a reasoning step takes back the view the replay built from its stored text. Each
    /// stored step names the segment it sat in, so a turn that reasoned, spoke and then reasoned again comes back with both
    /// stretches in the segments they were drawn in — the order the messages alone imply would put the first one after
    /// the narration. A row from before the segment key keeps the bars the replay built and the order they imply.
    /// </summary>
    private void SeedReplaySteps(string? json)
    {
        var records = TurnStepsJson.Decode(json);
        if (records.Count == 0)
        {
            return;
        }

        if (bars.Count == 0)
        {
            // A turn that ran nothing but reasoning: the replay created no bar at all (only tool calls open one), so the
            // stored steps get their bar here rather than being dropped.
            OpenBar();
        }

        foreach (var bar in bars)
        {
            bar.ClearSteps();
        }

        var staged = HasStages(records);
        var plan = staged ? PlanByStage(records) : PlanBySequence(records);

        // A row from before the segment key places its steps the way the messages imply, which is not always the bar the replay
        // drew the reasoning in - the words still belong to the step, so they are claimed in the replay's own order.
        var views = staged ? null : new List<TurnThinkingViewModel>();
        if (views is not null)
        {
            foreach (var bar in bars)
            {
                if (bar.ReplayThinking is { } own)
                {
                    views.AddRange(own);
                }
            }
        }

        var claimed = 0;
        foreach (var bar in bars)
        {
            if (plan.TryGetValue(bar, out var group))
            {
                SeedBar(bar, group, views ?? bar.ReplayThinking ?? [], ref claimed);
                claimed = 0;
            }

            bar.ClearReplayThinking();
        }

        // The bars nothing landed in are what the replay cut and the live turn did not: CollapseReplayBars drops them, merges
        // the ones that touched and re-issues the stage numbers.
        CollapseReplayBars();

        // The live turn's numbers no longer fit: segments merged and empty ones are gone, so the card re-issues them.
        var index = 0;
        var stage = 0;
        foreach (var bar in bars)
        {
            bar.Stage = ++stage;
            foreach (var step in bar.Steps)
            {
                step.Renumber(++index);
            }

            bar.RaiseHeader();
        }
    }

    /// <summary>Whether the row told us which segment each step sat in, or predates that key.</summary>
    private static bool HasStages(IReadOnlyList<TurnStepRecord> records)
    {
        foreach (var record in records)
        {
            if (record.Stage > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A stored step belongs to the segment its row names: records are grouped by that number and each bar takes the group of
    /// the segment it was drawn in. A group whose first call the page still carries pins its bar exactly; a group with no call
    /// left (a segment of nothing but reasoning) takes the next bar no other group claimed, which is where the replay put it.
    /// </summary>
    private Dictionary<TurnBarViewModel, List<TurnStepRecord>> PlanByStage(IReadOnlyList<TurnStepRecord> records)
    {
        var groups = new List<(int Stage, List<TurnStepRecord> Records)>();
        var byStage = new Dictionary<int, List<TurnStepRecord>>();
        foreach (var record in records)
        {
            if (!byStage.TryGetValue(record.Stage, out var group))
            {
                byStage[record.Stage] = group = [];
                groups.Add((record.Stage, group));
            }

            group.Add(record);
        }

        // Groups follow the order the steps were stored in, which is the order the live turn drew them.
        groups.Sort((left, right) => left.Stage.CompareTo(right.Stage));
        var plan = new Dictionary<TurnBarViewModel, List<TurnStepRecord>>(bars.Count, ReferenceEqualityComparer.Instance);
        var next = 0;
        foreach (var (_, group) in groups)
        {
            var bar = BarOfKnownCall(group);
            if (bar is null || plan.ContainsKey(bar))
            {
                while (next < bars.Count && plan.ContainsKey(bars[next]))
                {
                    next++;
                }

                bar = next < bars.Count ? bars[next] : null;
            }

            if (bar is not null)
            {
                plan[bar] = group;
            }
        }

        return plan;
    }

    /// <summary>The bar a stored call was drawn in, when the page still carries a row for it.</summary>
    private TurnBarViewModel? BarOfKnownCall(IReadOnlyList<TurnStepRecord> group)
    {
        if (callBars is null)
        {
            return null;
        }

        foreach (var record in group)
        {
            if (record.Kind == TurnStepKind.Tool && callBars.TryGetValue(record.CallId, out var bar))
            {
                return bar;
            }
        }

        return null;
    }

    /// <summary>
    /// The fallback for a row written before the segment key existed: the segments are re-derived from the messages, so a step
    /// joins the bar of the next call it precedes — the one the replay drew it in before it knew better. A reasoning step that
    /// follows every call of the turn stays in the last one's bar.
    /// </summary>
    private Dictionary<TurnBarViewModel, List<TurnStepRecord>> PlanBySequence(IReadOnlyList<TurnStepRecord> records)
    {
        var plan = new Dictionary<TurnBarViewModel, List<TurnStepRecord>>(bars.Count, ReferenceEqualityComparer.Instance);
        List<TurnStepRecord>? pending = null;
        TurnBarViewModel? current = null;
        foreach (var record in records)
        {
            if (record.Kind != TurnStepKind.Tool)
            {
                (pending ??= []).Add(record);
                continue;
            }

            // A call whose row the replay never built (a dropped message) still holds its place: it joins the bar its own
            // start would have opened, and the reasoning before it must not be dropped with it.
            var bar = callBars is not null && callBars.TryGetValue(record.CallId, out var known) ? known : current ?? bars[0];
            if (bar is null)
            {
                continue;
            }

            current = bar;
            if (pending is not null)
            {
                Group(plan, bar).AddRange(pending);
                pending = null;
            }

            Group(plan, bar).Add(record);
        }

        if (current is not null && pending is not null)
        {
            Group(plan, current).AddRange(pending);
        }

        return plan;
    }

    private static List<TurnStepRecord> Group(Dictionary<TurnBarViewModel, List<TurnStepRecord>> plan, TurnBarViewModel bar)
    {
        if (!plan.TryGetValue(bar, out var group))
        {
            plan[bar] = group = [];
        }

        return group;
    }

    /// <summary>
    /// Puts one segment's stored steps on its bar, in the stored order. A reasoning step takes back the view the replay built
    /// for it when that view is still unclaimed - its text came from the message store, not from <c>steps_json</c> - and gets an
    /// empty one only when the segment has more reasoning than the page showed.
    /// </summary>
    private void SeedBar(
        TurnBarViewModel bar,
        List<TurnStepRecord> group,
        IReadOnlyList<TurnThinkingViewModel> views,
        ref int claimed)
    {
        foreach (var record in group)
        {
            if (record.Kind == TurnStepKind.Tool)
            {
                if (finishedRows is not null && finishedRows.TryGetValue(record.CallId, out var row))
                {
                    bar.Add(ReplayStep(new TurnStepViewModel(0, row, startedAt, record.ToolKind), record));
                }

                continue;
            }

            var view = claimed < views.Count ? views[claimed] : new TurnThinkingViewModel();
            claimed++;
            bar.Add(ReplayStep(new TurnStepViewModel(0, view, startedAt), record));
        }
    }

    private TurnStepViewModel ReplayStep(TurnStepViewModel step, TurnStepRecord record)
    {
        step.Replay(
            startedAt + TimeSpan.FromMilliseconds(record.StartMs),
            startedAt + TimeSpan.FromMilliseconds(record.EndMs),
            record.Status);
        return step;
    }

    /// <summary>
    /// Puts the replayed bars back in the shape the live turn had. A replay has no step events to cut stages with: it walks the
    /// stored messages, where one assistant message carries its reasoning, its text and its calls in that order, so a turn that
    /// drew one bar live can come back as several - including bars no stored step ends up in. Empty bars are dropped and two
    /// bars that touch (nothing between them but each other) become one stage again; the stage numbers are then re-issued.
    /// </summary>
    internal void CollapseReplayBars()
    {
        var changed = false;

        // A bar with no step left has no card of its own in the live turn either.
        for (var index = bars.Count - 1; index >= 0; index--)
        {
            if (bars[index].Steps.Count == 0)
            {
                RepointMessageStarts(bars[index], null);
                blocks.Remove(bars[index]);
                bars.RemoveAt(index);
                changed = true;
            }
        }

        // Two adjacent bars are one stage: the replay cut them at a text that the stored order placed before both.
        for (var index = blocks.Count - 2; index >= 0; index--)
        {
            if (blocks[index] is TurnBarViewModel left && blocks[index + 1] is TurnBarViewModel right)
            {
                left.Absorb(right);
                blocks.RemoveAt(index + 1);
                RepointMessageStarts(right, left);
                changed = true;
            }
        }

        // The list only ever held the bars that survived the two passes above.
        bars.RemoveAll(bar => !blocks.Contains(bar));
        if (changed)
        {
            // The rows the replay already inserted no longer match the card's blocks: put them back in place.
            Owner?.BlocksRebuilt(this);
        }
    }

    /// <summary>
    /// The replay merged or dropped a bar after the message anchors were recorded: an anchor that named it moves to the bar
    /// that absorbed it, and one whose bar left the card is forgotten (a message with no block of its own draws no retain
    /// boundary rather than one placed on a guess).
    /// </summary>
    private void RepointMessageStarts(TurnBlockViewModel from, TurnBlockViewModel? to)
    {
        if (messageStarts is null)
        {
            return;
        }

        List<long>? moved = null;
        foreach (var (seq, block) in messageStarts)
        {
            if (ReferenceEquals(block, from))
            {
                (moved ??= []).Add(seq);
            }
        }

        if (moved is null)
        {
            return;
        }

        foreach (var seq in moved)
        {
            if (to is null)
            {
                messageStarts.Remove(seq);
            }
            else
            {
                messageStarts[seq] = to;
            }
        }
    }

    /// <summary>
    /// The five lines the row hides behind its hover: the outcome with the wall clock, the tokens with the cost, the caches
    /// with the hit rate, and the model with its provider — everything the line itself leaves out, kept off the row so the
    /// round closes on one wavy rule instead of a second printed line that a narrow window would truncate.
    /// </summary>
    internal string BuildDividerTooltip()
    {
        var usage = ReportedUsage;
        var cost = usage is { } priced ? Owner?.ResolveCost?.Invoke(priced, providerName, modelName) : null;
        var statusText = SessionStrings.TurnStatusText(EndStatus);
        // The clock is not repeated here: the round's own statistics row above the process block is the one place
        // that reads it, and both came from the same field, so the hover printed the same number twice.
        return string.Join(
            "\n",
            SessionStrings.TurnDividerTipState(string.IsNullOrEmpty(ErrorSummary) ? statusText : statusText + " · " + ErrorSummary),
            SessionStrings.TurnDividerTipUsage(                TextFormat.Number(usage?.InputTokens),                 TextFormat.Number(usage?.OutputTokens),                 string.IsNullOrEmpty(cost) ? TextFormat.None : cost),
            SessionStrings.TurnDividerTipCacheRead(                TextFormat.Number(usage?.CacheReadTokens),                 usage is { } measured
                    ? (SessionUsageMath.CacheHitRatio(measured) * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%"
                    : TextFormat.None),
            SessionStrings.TurnDividerTipCacheWrite(                TextFormat.Number(usage?.CacheWriteTokens),                 TextFormat.Number(usage?.CacheWrite1hTokens)));
    }

    /// <summary>The meta line is the card's own, not the first stored message's: the live message starts after it.</summary>
    internal void AddMetaRow()
    {
        metaRow = new TurnMetaViewModel(this);
        AddBlock(metaRow);
    }

    /// <summary>
    /// Records the first block the replayed assistant message stored under <paramref name="seq"/> produced, when it
    /// produced one: the message's blocks begin at index <paramref name="first"/> in the card's list.
    /// </summary>
    internal void NoteAssistantMessage(long seq, int first)
    {
        if (first >= 0 && first < blocks.Count)
        {
            (messageStarts ??= [])[seq] = blocks[first];
        }
    }

    /// <summary>The block index the stored message <paramref name="seq"/> begins at, or -1 when this card produced none for it.</summary>
    internal int BlockStartOfMessage(long seq) =>
        messageStarts is { } starts && starts.TryGetValue(seq, out var block) ? blocks.IndexOf(block) : -1;

    /// <summary>
    /// Puts a block into the middle of the card's blocks (the retain boundary lands above an older message, not at the
    /// end); the card's rows follow it in place.
    /// </summary>
    internal void InsertBlock(int index, TurnBlockViewModel block)
    {
        block.Turn = this;
        blocks.Insert(Math.Clamp(index, 0, blocks.Count), block);
        Owner?.BlockInserted(this, block);
    }

    /// <summary>Takes a block out again: only the retain boundary leaves this way, when a newer compaction replaces it.</summary>
    internal void RemoveBlock(TurnBlockViewModel block)
    {
        if (!blocks.Remove(block))
        {
            return;
        }

        block.Turn = null;
        Owner?.BlockRemoved(this, block);
    }

    private void AddBlock(TurnBlockViewModel block)
    {
        block.Turn = this;
        blocks.Add(block);
        Owner?.BlockAdded(this, block);
    }

    /// <param name="at">
    /// When the first chunk of this text was produced, on the producer's clock; null falls back to the UI thread's now. The
    /// step boundaries of a turn are facts of the agent, not of the later Background flush that draws them.
    /// </param>
    public void AppendText(string chunk, DateTimeOffset? at = null)
    {
        SealThinking(at);
        SealBar();
        if (openText is null || !openText.IsStreaming)
        {
            openText = new TurnTextViewModel
            {
                Offset = (at ?? DateTimeOffset.Now) - startedAt,
            };
            AddBlock(openText);
            if (!IsReplay)
            {
                liveMessageStart ??= openText;
            }
        }

        openText.Append(chunk);
        NotifyWorking();
    }

    /// <summary>
    /// Merges one chunk of the model's reasoning into the open thinking row, opening one (after sealing the reply text) when
    /// this is a new stretch. Reasoning and reply alternate in arrival order, so both share <see cref="Blocks"/>
    /// rather than a list of their own.
    /// </summary>
    public void AppendThinking(string chunk, DateTimeOffset? at = null)
    {
        if (openThinking is null)
        {
            // A new reasoning stretch closes the reply text it interrupted but stays in the bar it lands in: only text and
            // notes cut a stage, so a think-tool-think run is one bar instead of one bar per step.
            SealText();
            openThinking = new TurnThinkingViewModel();
            if (Owner?.MessageSource is not null && !IsReplay)
            {
                (unboundThinking ??= []).Add(openThinking);
            }
            var opened = openBar is null;
            var bar = OpenBar();
            if (opened && !IsReplay)
            {
                // The bar a reasoning stretch opens is the first block a reasoning-led message produces, so a retain
                // boundary for that message lands above it.
                liveMessageStart ??= bar;
            }

            if (IsReplay)
            {
                // A reopened turn rebuilds its steps from the metrics row a moment later; that row carries no reasoning
                // text (only messages do), so the view built here from the stored message is what its segment must get back.
                bar.KeepReplayThinking(openThinking);
            }

            var step = new TurnStepViewModel(steps.Count + 1, openThinking, at ?? DateTimeOffset.Now);
            steps.Add(step);
            bar.Add(step);
            openThinkingStep = step;
            metaRow?.Refresh();
        }

        openThinking.Append(chunk);
        NotifyWorking();
    }

    /// <summary>
    /// Replays one stored reasoning block: with a message source the view keeps only its gist and stored position (the
    /// drawer reads the text back by seq); without one it is built the live way and keeps its text.
    /// </summary>
    internal void AppendThinkingStored(string text, DateTimeOffset? at, long seq, int blockIndex)
    {
        if (Owner?.MessageSource is not { } source)
        {
            AppendThinking(text, at);
            return;
        }

        if (openThinking is not null)
        {
            // A second stored stretch without anything between would merge into the first live view; keep the stored
            // position of each instead (one segment per stored block).
            SealThinking(at);
        }

        SealText();
        openThinking = TurnThinkingViewModel.FromStored(text, source, seq, blockIndex);
        var bar = OpenBar();
        if (IsReplay)
        {
            bar.KeepReplayThinking(openThinking);
        }

        var step = new TurnStepViewModel(steps.Count + 1, openThinking, at ?? DateTimeOffset.Now);
        steps.Add(step);
        bar.Add(step);
        openThinkingStep = step;
        metaRow?.Refresh();
        NotifyWorking();
    }

    /// <summary>
    /// The assistant message of this card was stored under <paramref name="seq"/>: bind the live reasoning stretches it
    /// carried to their stored positions (when the counts line up - a merged or split live stretch stays inline) and let them
    /// drop the streamed text.
    /// </summary>
    internal void AttachAssistantPersisted(long seq, int thinkingBlocks)
    {
        // The first block the message streamed (its reply text, or the bar its reasoning opened) is where a retain
        // boundary for this message lands. A message whose first block is a tool call's bar has none yet: that bar arrives
        // with the call's own start event, which trails the store write (see AddTool).
        if (liveMessageStart is { } start)
        {
            (messageStarts ??= []).TryAdd(seq, start);
        }

        liveMessageStart = null;

        if (Owner?.MessageSource is not { } source)
        {
            unboundThinking?.Clear();
            return;
        }

        if (unboundThinking is not null && unboundThinking.Count == thinkingBlocks)
        {
            for (var index = 0; index < thinkingBlocks; index++)
            {
                unboundThinking[index].AttachSource(source, seq, index);
            }
        }

        unboundThinking?.Clear();
    }

    /// <summary>
    /// The attempt that was streaming is abandoned (the provider refused it and it is being sent again): what it streamed is
    /// not the message that will be stored, so the next stored message anchors at its own first block instead.
    /// </summary>
    internal void AbandonLiveMessage() => liveMessageStart = null;

    /// <summary>
    /// The tool message of this batch was stored under <paramref name="seq"/>: the row whose call it carried can drop its
    /// inline result text (the drawer reads it back from the store).
    /// </summary>
    internal void AttachToolPersisted(string callId, long seq)
    {
        ToolRowViewModel? row = null;
        if ((finishedRows is not null && finishedRows.TryGetValue(callId, out row))
            || (toolRows is not null && toolRows.TryGetValue(callId, out row)))
        {
            row.AttachResultSeq(seq);
        }
    }

    /// <summary>The bar the next step joins: consecutive steps share one bar until something else takes the line.</summary>
    private TurnBarViewModel OpenBar()
    {
        if (openBar is null)
        {
            var previous = bars.Count > 0 ? bars[^1] : null;
            openBar = new TurnBarViewModel(this, bars.Count + 1);
            bars.Add(openBar);
            AddBlock(openBar);
            metaRow?.Refresh();
            // The stage that just ended is no longer the turn's last bar: its header drops the turn's live line and its node on
            // the rail stops breathing.
            previous?.RaiseHeader();
        }

        return openBar;
    }

    /// <summary>Adds a running tool call's row and hands it back: the session attaches the live state (wave W8).</summary>
    public ToolRowViewModel AddTool(ToolCall call, DateTimeOffset? at = null, long messageSeq = 0)
    {
        // A result can overtake the call's own start event: CompleteTool already showed that row, and adding a second one here
        // would show one call twice - the live card is where the user counts them, and the turn's tool count would say two.
        if (finishedRows is not null && finishedRows.TryGetValue(call.Id, out var settled))
        {
            return settled;
        }

        SealText();
        SealThinking(at);
        var row = new ToolRowViewModel(call.Name, call.ArgumentsJson, call.Id, Owner?.MessageSource, messageSeq, call.ToolKind);
        (toolRows ??= new Dictionary<string, ToolRowViewModel>(StringComparer.Ordinal))[call.Id] = row;
        toolCallsTotal++;
        var stub = AddQuestionBlock(row);

        // Consecutive calls share one bar until a reply or a note takes the line; a call that arrives after one starts a new bar.
        var bar = OpenBar();
        if (messageSeq > 0)
        {
            // The first block this call produced in the message's name: the question stub when an ask_user_question opened
            // one, else the bar the call joined or opened. A message whose first block joins a block that is already open
            // (a later tool-only message sharing the bar) has no block of its own — the shared block is the closest row its
            // retain boundary can sit above, and it must not be dropped. A live message with reply text or reasoning was
            // already anchored when it was stored (<see cref="AttachAssistantPersisted"/>), so this adds nothing for it.
            (messageStarts ??= []).TryAdd(messageSeq, (TurnBlockViewModel?)stub ?? bar);
        }

        if (IsReplay)
        {
            (callBars ??= new Dictionary<string, TurnBarViewModel>(StringComparer.Ordinal))[call.Id] = bar;
        }

        var step = new TurnStepViewModel(steps.Count + 1, row, at ?? DateTimeOffset.Now);
        steps.Add(step);
        bar.Add(step);
        (toolSteps ??= new Dictionary<string, TurnStepViewModel>(StringComparer.Ordinal))[call.Id] = step;
        metaRow?.Refresh();
        if (!IsRunning)
        {
            // The turn was already closed when this call arrived: a start event can trail the end of its own turn (the coalescer
            // runs at Background, the turn's continuation does not), and nothing else would ever close the row - so it is closed
            // the same way Finish closes the rows it finds.
            row.Complete(SessionStrings.TurnNoToolResultText(), isError: true);
            step.Close(TurnStepStatus.Error);
        }

        NotifyWorking();
        return row;
    }

    /// <summary>
    /// Places the question stub/receipt at the call's place in the transcript (ThinkRail), while the live form is docked
    /// above the composer. The block seals whatever process bar was open so later tools start their own bar after it, and
    /// it is added once per row whichever event (start or result) created the row first. Answers the stub it added, or
    /// null when this call needs none (a different tool, or a stub this card already holds for the same call).
    /// </summary>
    private TurnQuestionViewModel? AddQuestionBlock(ToolRowViewModel row)
    {
        if (!string.Equals(row.Name, Forge.Core.Agents.AskUserTool.Name, StringComparison.Ordinal)
            || blocks.OfType<TurnQuestionViewModel>().Any(block => ReferenceEquals(block.Row, row)))
        {
            return null;
        }

        SealText();
        SealThinking();
        SealBar();
        var block = new TurnQuestionViewModel(row);
        AddBlock(block);
        return block;
    }

    /// <summary>Closes the step a call owns; the row's own outcome decides a finished call, an explicit one overrides it.</summary>
    private void CloseStep(string callId, TurnStepStatus? outcome = null, DateTimeOffset? at = null, TimeSpan? measured = null)
    {
        if (toolSteps is null || !toolSteps.Remove(callId, out var step))
        {
            return;
        }

        var resolvedOutcome = outcome ?? (step.Tool?.IsError == true ? TurnStepStatus.Error : TurnStepStatus.Ok);
        if (measured is TimeSpan elapsed)
        {
            step.Close(resolvedOutcome, elapsed);
        }
        else
        {
            step.Close(resolvedOutcome, at);
        }

        openBar?.RaiseHeader();
        metaRow?.Refresh();
    }

    public void CompleteTool(ToolCall call, ToolResult result, DateTimeOffset? at = null, long resultSeq = 0)
    {
        if (toolRows is not null && toolRows.Remove(call.Id, out var row))
        {
            row.Complete(result, resultSeq);
            (finishedRows ??= new Dictionary<string, ToolRowViewModel>(StringComparer.Ordinal))[call.Id] = row;
            CloseStep(call.Id, at: at, measured: result.RunElapsed);
            NotifyWorking();
            return;
        }

        // A result whose call the card never opened (a replayed tool message without its call block): it still counts, and it
        // joins the bar its start would have opened so the call is never invisible.
        toolCallsTotal++;
        var late = new ToolRowViewModel(call.Name, call.ArgumentsJson, call.Id, Owner?.MessageSource, toolKind: call.ToolKind);
        late.Complete(result, resultSeq);
        (finishedRows ??= new Dictionary<string, ToolRowViewModel>(StringComparer.Ordinal))[call.Id] = late;
        AddQuestionBlock(late);
        var lateBar = OpenBar();
        var lateStep = new TurnStepViewModel(steps.Count + 1, late, at ?? DateTimeOffset.Now);
        steps.Add(lateStep);
        lateBar.Add(lateStep);
        var lateOutcome = late.IsError ? TurnStepStatus.Error : TurnStepStatus.Ok;
        if (result.RunElapsed is TimeSpan elapsed)
        {
            lateStep.Close(lateOutcome, elapsed);
        }
        else
        {
            lateStep.Close(lateOutcome, at);
        }

        lateBar.RaiseHeader();
        // The round's own line counts tool calls now, and this one was added without the start that normally refreshes it.
        metaRow?.Refresh();
    }

    /// <summary>
    /// Shows the result the harness amended after the call answered (the no-progress nudge), on the row that already holds it,
    /// so the live card reads what the stored one - and the model - does. Nothing is counted again.
    /// </summary>
    public void AmendTool(ToolCall call, ToolResult result)
    {
        if (finishedRows is not null && finishedRows.TryGetValue(call.Id, out var row))
        {
            row.Complete(result);
        }
    }

    /// <summary>The row a call still owns on this card, or null: a call that was waiting on the user is handed the same row.</summary>
    internal ToolRowViewModel? RowOf(string callId) =>
        toolRows is not null && toolRows.TryGetValue(callId, out var row) ? row : null;

    /// <summary>The step of one tool call on this card, including a settled call whose row already left the live map.</summary>
    internal TurnStepViewModel? FindStep(string callId)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return null;
        }

        for (var index = steps.Count - 1; index >= 0; index--)
        {
            if (string.Equals(steps[index].CallId, callId, StringComparison.Ordinal))
            {
                return steps[index];
            }
        }

        return null;
    }

    /// <summary>
    /// Closes a call the user refused on its own card: a replayed transcript shows the denial as that call's ✗ with the reason,
    /// so the live one does too instead of adding a second line about the same call. A refusal whose call this card never
    /// opened (a replayed transcript, a withdrawn turn) still gets the notice.
    /// </summary>
    public void DenyTool(ToolCall call, LocText reason, DateTimeOffset? at = null)
    {
        if (toolRows is not null && toolRows.Remove(call.Id, out var row))
        {
            row.Complete(reason, isError: true);
            CloseStep(call.Id, TurnStepStatus.Denied, at);
            NotifyWorking();
            return;
        }

        AddNotice(reason, isError: true, kind: TimelineNodeKind.Approval);
    }

    public TurnNoticeViewModel AddNotice(
        LocText text,
        bool isError = false,
        TimelineNodeKind kind = TimelineNodeKind.Notice,
        bool fromUser = false,
        string? fullText = null)
    {
        SealText();
        SealThinking();
        SealBar();
        var block = new TurnNoticeViewModel(text, isError, kind, fromUser, fullText);
        AddBlock(block);
        return block;
    }

    /// <summary>Adds one synthetic completion notice to the card's blocks, shown like OpenCode's notice row.</summary>
    internal TurnSyntheticNoticeViewModel AddSyntheticNotice(SyntheticNoticeContent content)
    {
        SealText();
        SealThinking();
        SealBar();
        var block = new TurnSyntheticNoticeViewModel(content);
        AddBlock(block);
        return block;
    }

    /// <summary>Adds a compaction row to the turn's blocks, sealing any open narration before it.</summary>
    internal TurnCompactionViewModel AddCompaction(CompactionViewModel content)
    {
        SealText();
        SealThinking();
        SealBar();
        var block = new TurnCompactionViewModel(content);
        AddBlock(block);
        return block;
    }

    /// <summary>
    /// Closes the open reply text before a tool row or a note takes over: a sealed block no longer streams, so it shows its
    /// copy button and its rendering stops being provisional.
    /// </summary>
    private void SealBar() => openBar = null;

    private void SealText()
    {
        if (openText is { } text)
        {
            // A later step cut this stretch off: it was narration, not the turn's answer.
            text.IsIntermediate = true;
            text.Complete();
        }

        openText = null;
        NotifyWorking();
    }

    /// <summary>Closes the open reasoning stretch once the answer starts, or once another block takes over.</summary>
    private void SealThinking(DateTimeOffset? at = null)
    {
        openThinking?.Complete();
        openThinking = null;
        if (openThinkingStep is { } step)
        {
            step.Close(TurnStepStatus.Ok, at);
            openThinkingStep = null;
            openBar?.RaiseHeader();
            metaRow?.Refresh();
        }

        NotifyWorking();
    }

    public void AddUsage(TokenUsage usage, StopReason stopReason)
    {
        inputTokens += usage.InputTokens;
        outputTokens += usage.OutputTokens;
        cacheReadTokens += usage.CacheReadTokens;
        cacheWriteTokens += usage.CacheWriteTokens;
        cacheWrite1hTokens += usage.CacheWrite1hTokens;
        stop = stopReason;
        sawUsage = true;
        OnPropertyChanged(nameof(HasUsage));

        // The usage can land after Finish (the Background flush may trail the turn's Normal-priority continuation), and
        // the divider must not keep showing "—" until some later refresh.
        dividerRow?.RefreshText();
    }

    /// <summary>Closes the turn; called on success, failure and cancellation alike.</summary>
    /// <param name="at">
    /// When the turn ended, on the clock the caller streams: a replay ends a page at its last stored message instead of at
    /// the reader's now, so a call whose result fell outside the page keeps a length inside its own turn.
    /// </param>
    /// <param name="replayed">
    /// True when a stored page is the one being closed: a call left without a result is then unknown (the window simply did
    /// not carry it), not a failure the user should see red.
    /// </param>
    public void Finish(TimeSpan? elapsed, LocText? error, DateTimeOffset? at = null, bool replayed = false)
    {
        openText?.MarkFinal();
        openText = null;
        SealThinking(at);
        isStopping = false;
        lastElapsed = elapsed;
        IsRunning = false;
        footnote = error ?? default;
        EndStatus = footnote.IsEmpty
            ? stop == StopReason.MaxTokens ? TurnEndStatus.Limit : TurnEndStatus.Completed
            : footnote.Equals(SessionStrings.SessionStoppedText()) ? TurnEndStatus.Stopped : TurnEndStatus.Failed;
        if (EndStatus != TurnEndStatus.Failed)
        {
            // Prompt (including multi-megabyte attachments) is only needed to retry/resume a failed current turn.
            Prompt = null;
        }
        OnPropertyChanged(nameof(Footnote));
        OnPropertyChanged(nameof(HasFootnote));
        Owner?.FootnoteChanged(this);
        Owner?.DividerChanged(this);
        RefreshRetry();
        Owner?.RoundHeaderChanged();
        NotifyWorking();
        if (toolRows is not null)
        {
            foreach (var (callId, row) in toolRows)
            {
                // A call still waiting for the user has no result either: the turn it belonged to is over, so it is closed with
                // the same "no result" the running ones get rather than keeping a waiting mark on a finished turn. A replayed
                // page that ended before the call's result is a different thing: the call is not known to have failed.
                if (row.IsRunning || row.IsAwaitingApproval)
                {
                    row.Complete(SessionStrings.TurnNoToolResultText(), isError: !replayed);
                    CloseStep(callId, replayed ? TurnStepStatus.Ok : TurnStepStatus.Error, at);
                }
            }

            toolRows.Clear();
            toolRows = null;
        }

        toolSteps = null;
        callBars = null;
        unboundThinking = null;
        // A step still open at the end is closed on the caller's clock: a replay closes at its page's last message.
        foreach (var step in steps)
        {
            if (step.IsRunning)
            {
                step.Close(replayed ? TurnStepStatus.Ok : TurnStepStatus.Error, at);
            }
        }

        openBar = null;
        foreach (var bar in bars)
        {
            bar.RaiseHeader();
        }

        metaRow?.Refresh();

        // What the row stores: the steps' lengths and outcomes, keyed by call so a replay hands each one its row back.
        if (bars.Count > 0)
        {
            var records = new List<TurnStepRecord>(steps.Count);
            foreach (var bar in bars)
            {
                bar.AppendRecords(startedAt, records);
            }

            StepsJson = TurnStepsJson.Encode(records);
        }
    }

    /// <summary>Elapsed time the card shows, or null when it was replayed from the store and never measured.</summary>
    public TimeSpan? Elapsed => isRunning ? null : lastElapsed;

    /// <summary>
    /// The round's own wall clock, read by the model line above its task bubble: how long it has been running while it runs
    /// (counted from the moment the card began, the same <c>Now</c> the session's one-second clock hands every row), or the
    /// time the round took once it ended - the round-end row's "耗时", so the two rows of a round never disagree. Null while
    /// nothing measured it: a replayed round whose metrics row is missing.
    /// </summary>
    internal TimeSpan? TurnClock
    {
        get
        {
            if (!isRunning)
            {
                return lastElapsed;
            }

            if (startedAt == default)
            {
                return null;
            }

            var live = DateTimeOffset.Now - startedAt;
            return live > TimeSpan.Zero ? live : TimeSpan.Zero;
        }
    }

    /// <summary>The one-second clock of a running round: a finished round stops re-reading its frozen numbers.</summary>
    internal void TickTurnClock()
    {
        if (!isRunning)
        {
            return;
        }

        // Every live number of the round moves on this beat: the meta line's steps, stages and wall clock, and the last bar's
        // own clock (its steps and its time). Each drops the notification when its printed text did not change.
        metaRow?.Refresh();
        LastBar?.RaiseHeader();
        Owner?.RoundHeaderChanged();
    }

    /// <summary>Closes every open segment drawer of this turn except <paramref name="except"/>.</summary>
    internal void CloseDrawers(TurnBarViewModel? except)
    {
        foreach (var bar in bars)
        {
            if (!ReferenceEquals(bar, except))
            {
                bar.CloseIfOpen();
            }
        }
    }

    public override void RefreshText()
    {
        OnPropertyChanged(nameof(Footnote));
        OnPropertyChanged(nameof(HasFootnote));
        footnoteRow?.RefreshText();
        dividerRow?.RefreshText();
        metaRow?.Refresh();
        foreach (var block in blocks)
        {
            block.RefreshText();
        }
    }
}

/// <summary>The closing row of a turn that failed or was stopped: its footnote, as a row of its own in the flat transcript.</summary>
/// <summary>
/// The transient row of a running turn that has nothing else to show: what the agent is about to do. It lives while
/// <see cref="TurnCardViewModel.IsWorking"/> is true, and leaves the transcript the moment output, reasoning or a tool call
/// takes over, or the turn ends.
/// </summary>
internal sealed class TurnWorkingViewModel(TurnCardViewModel card) : TranscriptItemViewModel
{
    public TurnCardViewModel Card { get; } = card;

    public string Text => SessionStrings.TurnWorking;

    public override void RefreshText() => OnPropertyChanged(nameof(Text));
}

internal sealed class TurnFootnoteViewModel(TurnCardViewModel card) : TranscriptItemViewModel
{
    private AsyncRelayCommand? retryCommand;
    private AsyncRelayCommand? resumeCommand;

    public TurnCardViewModel Card { get; } = card;

    public string? Text => Card.Footnote;

    /// <summary>Whether the footnote shows the retry button beside its text.</summary>
    public bool CanRetry => Card.CanRetry;

    /// <summary>Whether it shows the continue button instead: the turn failed after running a tool, so a replay is off the table.</summary>
    public bool CanResume => Card.CanResume;

    /// <summary>
    /// Re-runs the failed turn. The command disables itself while it runs, and the session's runner reports its own
    /// failures (the turn is exactly the place a failure is already shown), so nothing escapes to the dispatcher.
    /// </summary>
    public AsyncRelayCommand RetryCommand =>
        retryCommand ??= new AsyncRelayCommand(_ => Card.RetryAsync(), () => Card.CanRetry);

    /// <summary>Continues the failed turn from where it stopped; same failure handling as <see cref="RetryCommand"/>.</summary>
    public AsyncRelayCommand ResumeCommand =>
        resumeCommand ??= new AsyncRelayCommand(_ => Card.ResumeAsync(), () => Card.CanResume);

    internal void RefreshRetry()
    {
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanResume));
        retryCommand?.NotifyCanExecuteChanged();
        resumeCommand?.NotifyCanExecuteChanged();
    }

    public override void RefreshText()
    {
        OnPropertyChanged(nameof(Text));
        RefreshRetry();
    }
}

/// <summary>
/// The metrics line that closes every finished turn, on its own row after the footnote: a horizontal rule with the turn's
/// numbers in the middle. It survives a collapsed turn (it is not one of the card's blocks but the turn's closing row, like
/// the footnote), and it only ever exists for a finished turn — a running turn shows no metrics.
/// </summary>
internal sealed class TurnDividerViewModel(TurnCardViewModel card) : TranscriptItemViewModel
{
    private string? cachedLine;
    private RelayCommand? toggleCommand;

    public TurnCardViewModel Card { get; } = card;

    /// <summary>The line in the middle of the rule, derived on every refresh so a language switch re-renders it.</summary>
    public string Line => cachedLine ??= TurnDividerText.Line(
        Card.EndStatus,
        Card.ReportedUsage?.InputTokens,
        Card.ReportedUsage?.OutputTokens,
        Card.StreamElapsed) + Card.DividerSpendText;

    /// <summary>True for a turn that did not complete: the gutter node wears the failing state.</summary>
    public bool HasFailed => Card.EndStatus != TurnEndStatus.Completed;

    /// <summary>Everything the row leaves out, shown on hover: the outcome and the full token, cache, cost and model breakdown.</summary>
    public string Tooltip => Card.BuildDividerTooltip();

    /// <summary>
    /// The row is also the turn's fold handle, but only where a transcript folds older turns (a sub-agent's); a main-session
    /// turn is always whole and draws no chevron.
    /// </summary>
    public bool CanCollapse => Card.Owner?.CollapseOlderTurns == true;

    /// <summary>Whether the turn's blocks are in the list; the chevron turns with it.</summary>
    public bool IsExpanded => Card.IsExpanded;

    /// <summary>The chevron's screen-reader name, which is also the only place the action is spelled out.</summary>
    public string ToggleName => Card.IsExpanded ? SessionStrings.TurnCollapse : SessionStrings.TurnExpand;

    /// <summary>Folds or unfolds the turn this rule closes; its blocks come and go above it.</summary>
    public RelayCommand ToggleCommand => toggleCommand ??= new RelayCommand(() => Card.IsExpanded = !Card.IsExpanded);

    internal void RefreshExpanded()
    {
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(ToggleName));
    }

    public override void RefreshText()
    {
        cachedLine = null;
        OnPropertyChanged(nameof(Line));
        OnPropertyChanged(nameof(HasFailed));
        OnPropertyChanged(nameof(Tooltip));
        OnPropertyChanged(nameof(CanCollapse));
        RefreshExpanded();
    }
}

/// <summary>
/// The round-end divider's texts as pure functions of the turn's numbers, so the rules (a rate only when both sides are
/// known, unknown tokens as "—" never zero, a failed turn's status line) are assertable without a view.
/// <para>The output rate divides by the model's streaming time, never by the turn's wall clock: the wall clock also counts
/// queueing, approvals, tool runs and git snapshots, which would make a fast answer look slow whenever a tool ran slow.
/// The wall clock still times the turn itself (the "耗时" segment).</para>
/// </summary>
internal static class TurnDividerText
{
    /// <summary>
    /// Output tokens over the turn's streaming seconds. Null unless both sides are known: an unknown output count has no
    /// rate, and a zero denominator would divide by zero — it reads "—" like any other unknown, and is deliberately not
    /// replaced by the wall clock (a missing stream time is an adapter defect, not something to paper over at display time).
    /// </summary>
    public static double? OutputRate(int? outputTokens, TimeSpan streamElapsed) =>
        outputTokens is { } output && streamElapsed > TimeSpan.Zero
            ? output / streamElapsed.TotalSeconds
            : null;

    /// <summary><c>54 tok/s</c>: whole numbers stay whole, small rates keep one decimal.</summary>
    public static string FormatRate(double rate) =>
        (rate >= 100
            ? rate.ToString("0", CultureInfo.InvariantCulture)
            : rate.ToString("0.#", CultureInfo.InvariantCulture)) + " tok/s";

    /// <summary>A cost that stays readable at both ends, the strip's own tiers: <c>$0.0041</c>, <c>$1.23</c>.</summary>
    public static string FormatCost(double value) => value switch
    {
        >= 10 => "$" + value.ToString("0.0", CultureInfo.InvariantCulture),
        >= 1 => "$" + value.ToString("0.00", CultureInfo.InvariantCulture),
        >= 0.01 => "$" + value.ToString("0.000", CultureInfo.InvariantCulture),
        _ => "$" + value.ToString("0.0000", CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// The turn's model in the standard form the divider line and its tooltip both print:
    /// <c>provider/model:effort</c>. The provider and the step are each omitted when that half is unknown, so a row from before
    /// the step was recorded reads as the plain reference it always did; an unknown model reads <c>—</c>, never a made-up
    /// combination.
    /// </summary>
    public static string ModelLabel(string? provider, string? model, ThinkingEffort? effort)
    {
        if (model is not { Length: > 0 } name)
        {
            return TextFormat.None;
        }

        var reference = provider is { Length: > 0 } source ? source + "/" + name : name;
        return effort is { } step ? reference + ":" + ThinkingEfforts.Name(step) : reference;
    }

    /// <summary>
    /// The line in the middle of the rule: the turn's tokens and the rate they streamed at. Its clock and its tool count are not
    /// repeated here — they belong to the round's own statistics row and each stage's header, which are the one place a reader
    /// looks for "how long / how many" — and neither is the model: it names the turn, it is not a reading of it. A completed
    /// turn reads both sides (unknown reads "—"); any other outcome keeps its status word, with the tokens unknown — a failure's
    /// partial usage is not its usage. The rate reads from <paramref name="streamElapsed"/>.
    /// </summary>
    public static string Line(
        TurnEndStatus status,
        int? inputTokens,
        int? outputTokens,
        TimeSpan streamElapsed) =>
        status != TurnEndStatus.Completed
            ? SessionStrings.TurnDividerFailed(
                SessionStrings.TurnStatusText(status),
                TextFormat.Number(inputTokens),
                TextFormat.Number(outputTokens))
            : SessionStrings.TurnDivider(
                TextFormat.Number(inputTokens),
                TextFormat.Number(outputTokens),
                OutputRate(outputTokens, streamElapsed) is { } known ? FormatRate(known) : TextFormat.None);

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

    /// <summary>Called when the event stream ends, on success, failure or cancellation.</summary>
    public void EndTurn(TimeSpan? elapsed, LocText? error, DateTimeOffset? at = null, bool replayed = false)
    {
        FlushPending();
        current?.Finish(elapsed, error, at, replayed);
    }

    /// <summary>
    /// The turn boundary a sub-agent's own event stream reports: closes the turn like <see cref="EndTurn"/> and then forgets
    /// the card, so the next content begins a fresh one instead of appending to the closed one. The root must <em>not</em>
    /// use this - its trailing Background flush still owes the just-closed card its text - but a child's boundary arrives as
    /// <c>AgentTurnCompleted</c>, and the coalescer has already drained that turn's text ahead of the event, so nothing of
    /// the closed turn can follow it.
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
