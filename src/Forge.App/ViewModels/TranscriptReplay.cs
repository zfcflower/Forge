using System.Text;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.Core.Storage;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>Rebuilds a transcript from the stored messages of one session; the read is off the UI thread, the mapping on it.</summary>
internal static class TranscriptReplay
{
    /// <summary>
    /// One replay's one read: the stored page plus the metrics rows the session recorded. The two travel together on
    /// purpose — a caller cannot build a replayed transcript without its metadata, which is the invariant that kept
    /// breaking before (every history-loading path had to remember a separate seeding call).
    /// </summary>
    public sealed record Load(
        SessionPage Page,
        IReadOnlyList<TurnMetric> Metrics,
        IReadOnlyList<CompactionRecord> Compactions,
        long? LatestCompletedCompactionSeq);

    /// <summary>
    /// Reads one page backwards from the end of the session (<paramref name="beforeSeq"/> = long.MaxValue for the newest page,
    /// otherwise the oldest sequence already shown), off the UI thread, together with the session's metrics rows. The page
    /// comes back starting at the user message that opened the turn it landed in (see
    /// <see cref="AlignToOpeningTurnAsync"/>).
    /// <para>A tab that already holds the metrics rows and the turn count above the page boundary passes them in
    /// (<paramref name="metrics"/>, <paramref name="turnsAboveBeforeSeq"/> = the previous page's
    /// <see cref="SessionPage.TurnsBefore"/>): metrics rows are immutable once written, and the store numbers the page from
    /// that count, so paging back does not re-read the session's whole metrics table or walk the message prefix (measured:
    /// 10k messages, 13 ms + 21 ms of every page). Null keeps the read.</para>
    /// </summary>
    public static async Task<Load> ReadPageAsync(
        ISessionStore store,
        ITurnMetricsStore? turnMetrics,
        string sessionId,
        long beforeSeq,
        int maxMessages,
        CancellationToken ct,
        IReadOnlyList<TurnMetric>? metrics = null,
        long? turnsAboveBeforeSeq = null)
    {
        // The rows are read first: where a turn began is what the page's start is aligned to, and both reads belong off the
        // UI thread (storage is synchronous under its async surface).
        var rows = metrics ?? await ReadMetricsAsync(turnMetrics, sessionId, ct).ConfigureAwait(false);
        var page = await Task.Run(
                async () => await AlignToOpeningTurnAsync(
                        store,
                        sessionId,
                        await store.ReadTailAsync(sessionId, beforeSeq, maxMessages, turnsAboveBeforeSeq, ct)
                            .ConfigureAwait(false),
                        rows,
                        ct)
                    .ConfigureAwait(false),
                ct)
            .ConfigureAwait(false);
        var compactions = page.Messages.Count == 0
            ? (IReadOnlyList<CompactionRecord>)[]
            : await store.GetCompactionsAsync(sessionId, page.Messages[0].Seq, beforeSeq, ct).ConfigureAwait(false);
        // Which completed row still describes the session's context: a page of its own cannot say (an older page's
        // checkpoint may long have been superseded by one on a page the reader has not scrolled to), so the store names
        // it. A page without a completed row never draws a boundary, so it asks nothing.
        var latestCompleted = compactions.Any(static row => row.Status == CompactionStatus.Completed)
            ? (await store.GetLatestCompletedCompactionAsync(sessionId, ct).ConfigureAwait(false))?.Seq
            : null;
        return new Load(page, rows, compactions, latestCompleted);
    }

    /// <summary>
    /// Moves a page's start to the user message that opened the turn it landed in. The store aligns a page to a stored user
    /// message, which is not the same thing: a stored user message can also be an interjection (steering the loop delivered
    /// inside a turn) or a receipt, so a page starting there would draw that text as the turn's question and leave the real
    /// question on the page above it. A turn begins where the previous metrics row ends, so a page that lands inside a row's
    /// span is read back to the span's first user message — the rule the replay itself uses to tell a turn's opening input
    /// from an interjection. One read, bounded by one turn, and only for the pages that land inside one.
    /// <para>The rows are the only thing that knows where a turn began: a session whose rows carry no position (recorded
    /// before the column existed) keeps the boundary the store gave it.</para>
    /// </summary>
    private static async Task<SessionPage> AlignToOpeningTurnAsync(
        ISessionStore store,
        string sessionId,
        SessionPage page,
        IReadOnlyList<TurnMetric> metrics,
        CancellationToken ct)
    {
        if (page.Messages.Count == 0 || page.Messages[0].Message.Role != MessageRole.User)
        {
            return page;
        }

        var first = page.Messages[0].Seq;
        var ends = SortMetricsByLastSeq(metrics);
        var landedIn = -1;
        for (var i = 0; i < ends.Length; i++)
        {
            if (ends[i].LastSeq!.Value >= first)
            {
                landedIn = i;
                break;
            }
        }

        if (landedIn < 0)
        {
            return page;
        }

        var spanStart = landedIn == 0 ? 1 : ends[landedIn - 1].LastSeq!.Value + 1;
        if (spanStart >= first)
        {
            // The page already starts at (or before) the turn's opening input.
            return page;
        }

        var prefix = new List<StoredMessage>();
        await foreach (var stored in store.ReadAsync(sessionId, spanStart, first - 1, ct).ConfigureAwait(false))
        {
            prefix.Add(stored);
        }

        // The loop persists a turn's input before anything else of it, so a span begins with that input; a span that does not
        // is one this cannot place, and its page stays what the store read.
        if (prefix.Count == 0 || prefix[0].Message.Role != MessageRole.User)
        {
            return page;
        }

        var messages = new List<StoredMessage>(prefix.Count + page.Messages.Count);
        messages.AddRange(prefix);
        messages.AddRange(page.Messages);
        var insidePrefix = 0L;
        foreach (var stored in prefix)
        {
            if (IsTurnOpener(stored.Message))
            {
                insidePrefix++;
            }
        }

        return page with
        {
            Messages = messages,
            TurnsBefore = page.TurnsBefore - insidePrefix,
            // The row above the span ends at a stored message, so a span that does not start the session has more above it.
            HasMore = spanStart > 1,
        };
    }

    /// <summary>
    /// The session's metrics rows, best-effort like everything metrics: a source a view does not have, or a read that
    /// failed, answers empty — the rows only fill blanks, they never turn into a notice.
    /// </summary>
    private static async Task<IReadOnlyList<TurnMetric>> ReadMetricsAsync(
        ITurnMetricsStore? turnMetrics, string sessionId, CancellationToken ct)
    {
        if (turnMetrics is null)
        {
            return [];
        }

        try
        {
            return await turnMetrics.ListAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException
            or ObjectDisposedException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Session.ZLogWarning($"turn metrics read skipped: {exception.GetType().Name}: {exception.Message}");
            return [];
        }
    }

    /// <summary>
    /// Replays a page into a transcript of its own, numbered from the rounds that precede it: the caller either takes it as the
    /// first content of a tab or prepends it in front of what is already on screen.
    /// </summary>
    public static (TranscriptViewModel Page, TokenUsage Usage) ReplayPage(
        Load load,
        bool collapseOlderTurns = false,
        TranscriptMessageSource? messageSource = null)
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns) { MessageSource = messageSource };
        transcript.SeedRoundCounter(load.Page.TurnsBefore);
        var usage = Apply(transcript, load.Page.Messages, load.Metrics, load.Compactions, load.LatestCompletedCompactionSeq);
        return (transcript, usage);
    }

    /// <summary>
    /// Replays <paramref name="messages"/> into <paramref name="transcript"/> and returns the usage they carried. Each
    /// turn's divider fields (wall clock, stream time, tool count, outcome, model, reasoning step) come from
    /// <paramref name="metrics"/>, paired by the row's <c>last_seq</c>: the seq of the last message the turn persisted —
    /// the card that consumed that very message is the turn's card, an exact position match that receipts and
    /// interjections cannot shift the way a counted round number drifted. Turn boundaries follow the live transcript
    /// rather than the raw message shapes: the rows' positions cut the stream into spans, the first user message of a
    /// span is the turn's opening input (the loop persists it before anything else of the turn), a later one is
    /// mid-turn steering drawn as the notice the live turn showed, and a receipt — stored as a user message because
    /// that is what the next turn reads — never opens a card. A span whose row skips over a missing row (the recorder
    /// may drop one) holds more than one turn's content, so every user message in it opens a card and its row is
    /// claimed only when exactly one opener exists — with more, no card can be proven to be the one the row's turn
    /// ended on, and the row stays unclaimed rather than stamped on the wrong card. A row without a seq (recorded
    /// before the column existed) pairs with nothing and leaves the card's replayed values reading "—"; history beyond
    /// the last row keeps the one-card-per-user-message shape and its own numbering.
    /// </summary>
    public static TokenUsage Apply(
        TranscriptViewModel transcript,
        IReadOnlyList<StoredMessage> messages,
        IReadOnlyList<TurnMetric> metrics) =>
        Apply(transcript, messages, metrics, [], null);

    /// <summary>
    /// The last context size a stored history measured: the newest assistant message carrying usage, its
    /// <c>InputTokens + OutputTokens</c>, unless a completed compaction came after it (the old reading no longer describes
    /// the compacted context). Null when the history has no usable measurement yet.
    /// </summary>
    public static int? LastMeasuredContextTokens(
        IReadOnlyList<StoredMessage> messages,
        IReadOnlyList<CompactionRecord> compactions)
    {
        StoredMessage? anchor = null;
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (messages[index].Message.Role == MessageRole.Assistant && messages[index].Usage is { InputTokens: > 0 })
            {
                anchor = messages[index];
                break;
            }
        }

        if (anchor is null)
        {
            return null;
        }

        foreach (var compaction in compactions)
        {
            if (compaction.Status == CompactionStatus.Completed && compaction.Seq > anchor.Seq)
            {
                return null;
            }
        }

        var usage = anchor.Usage!.Value;
        return (int)Math.Min(int.MaxValue, (long)usage.InputTokens + usage.OutputTokens);
    }

    public static TokenUsage Apply(
        TranscriptViewModel transcript,
        IReadOnlyList<StoredMessage> messages,
        IReadOnlyList<TurnMetric> metrics,
        IReadOnlyList<CompactionRecord> compactions,
        long? latestCompletedCompactionSeq)
    {
        var ends = SortMetricsByLastSeq(metrics);
        var bySeq = ends.Length > 0 ? new Dictionary<long, TurnMetric>(ends.Length) : null;
        for (var i = 0; i < ends.Length; i++)
        {
            bySeq![ends[i].LastSeq!.Value] = ends[i];
        }

        // The last message each card consumed, in seq order — a card's last consumed seq is the position its row names.
        // Nothing is built when the table carries no position: there is nothing to pair it by.
        Dictionary<TurnCardViewModel, long>? lastSeqOfCard = ends.Length > 0 ? new() : null;

        var inputTokens = 0;
        var outputTokens = 0;
        var cacheReadTokens = 0;
        var cacheWriteTokens = 0;
        var cacheWrite1hTokens = 0;

        void AddUsage(TokenUsage usage)
        {
            inputTokens += usage.InputTokens;
            outputTokens += usage.OutputTokens;
            cacheReadTokens += usage.CacheReadTokens;
            cacheWriteTokens += usage.CacheWriteTokens;
            cacheWrite1hTokens += usage.CacheWrite1hTokens;
        }

        // The row whose span the next messages belong to (the first row whose position reaches past them), and whether
        // that span's opening user message has been drawn yet — together they tell a turn's input from a steering
        // message that arrived inside it. A row whose turn number skips over a missing row cannot bound its span:
        // the span then holds more than one turn's content (a dropped row is allowed — the recorder may drop one),
        // so every user message in it opens a card and the row is only claimed when exactly one opener exists —
        // with more, no card can be proven to be the one the row's turn ended on, and an unprovable pairing is
        // skipped rather than stamped on the wrong card.
        var spanGapped = new bool[ends.Length];
        for (var i = 0; i < ends.Length; i++)
        {
            spanGapped[i] = ends[i].Turn != (i == 0 ? 1 : ends[i - 1].Turn + 1);
        }

        var spanOpeners = new int[ends.Length];
        var rowAt = 0;
        var spanOpened = false;
        var pendingNotice = false;
        DateTimeOffset pendingNoticeAt = default;
        // The moment the previous stored message was written. A stored message carries one timestamp for reasoning and answer
        // together, so the reasoning step it opens cannot be told apart from its reply by the message alone: it begins where
        // the previous message ended. Used only when a turn has no stored steps (an older row, or a turn whose metrics never
        // landed) - see Apply.
        var previousAt = messages.Count > 0 ? messages[0].At : default;
        var orderedCompactions = SortCompactionsBySeq(compactions);
        var compactionIndex = 0;
        var turnOpen = false;
        transcript.BeginReplay();
        for (var messageIndex = 0; messageIndex < messages.Count; messageIndex++)
        {
            var stored = messages[messageIndex];
            while (compactionIndex < orderedCompactions.Length && orderedCompactions[compactionIndex].Seq < stored.Seq)
            {
                var compaction = orderedCompactions[compactionIndex++];
                AddUsage(ApplyCompaction(
                    transcript,
                    compaction,
                    InCard(rowAt, ends, turnOpen, compaction.Seq),
                    IsBoundary(compaction, latestCompletedCompactionSeq)));
            }

            while (rowAt < ends.Length && ends[rowAt].LastSeq < stored.Seq)
            {
                rowAt++;
                spanOpened = false;
            }

            var covered = rowAt < ends.Length ? ends[rowAt] : null;
            var strict = covered is not null && !spanGapped[rowAt];
            if (pendingNotice)
            {
                if (stored.Message.Role is MessageRole.Assistant or MessageRole.Tool)
                {
                    transcript.BeginTurn(pendingNoticeAt, closePrevious: true);
                    pendingNotice = false;
                }
                else if (stored.Message.Role == MessageRole.User)
                {
                    pendingNotice = false;
                }
            }

            var outcome = Apply(transcript, stored, covered, strict, ref spanOpened, previousAt);
            if (outcome == ReplayMessage.NoticeOpened)
            {
                pendingNotice = true;
                pendingNoticeAt = stored.At;
            }

            if (outcome == ReplayMessage.Opened && covered is not null)
            {
                spanOpeners[rowAt]++;
            }

            if (outcome != ReplayMessage.None && lastSeqOfCard is not null && transcript.Current is { } card)
            {
                lastSeqOfCard[card] = stored.Seq;
            }

            switch (stored.Message.Role)
            {
                case MessageRole.User when outcome is ReplayMessage.Opened or ReplayMessage.Joined or ReplayMessage.NoticeOpened:
                    turnOpen = outcome != ReplayMessage.NoticeOpened;
                    break;
                case MessageRole.Assistant:
                {
                    var hasToolCall = false;
                    var content = stored.Message.Content;
                    for (var c = 0; c < content.Count; c++)
                    {
                        if (content[c] is ToolCallBlock)
                        {
                            hasToolCall = true;
                            break;
                        }
                    }

                    turnOpen = hasToolCall;
                    break;
                }
                case MessageRole.Tool:
                    turnOpen = true;
                    break;
            }

            previousAt = stored.At;

            if (stored.Usage is { } usage && (usage.InputTokens > 0 || usage.OutputTokens > 0))
            {
                transcript.Current?.AddUsage(usage, StopReason.EndTurn);

                // Cache tokens are part of the stored usage and drive both the cache-hit ratio and the cost estimate, so a
                // reopened session has to replay them too; dropping them would report a 0% hit rate on a real number. The
                // hour-lived cache write is its own column for the same reason: it is priced at twice the input rate and is
                // not part of InputTokens, so a sum that skipped it would under-report the session's spend.
                AddUsage(usage);
            }
        }

        while (compactionIndex < orderedCompactions.Length)
        {
            var compaction = orderedCompactions[compactionIndex++];
            AddUsage(ApplyCompaction(
                    transcript,
                    compaction,
                    InCard(rowAt, ends, turnOpen, compaction.Seq),
                    IsBoundary(compaction, latestCompletedCompactionSeq)));
        }

        // The page closes on its own last message: a call whose result the window cut off keeps a length inside its turn.
        transcript.EndReplay();
        transcript.EndTurn(null, null, messages.Count > 0 ? messages[^1].At : null, replayed: true);

        // Every replayed card gets the live shape's stages, stored step list or not: adjacent bars are one stage, empty ones
        // are dropped. Without this a page with no steps_json kept the per-message bars the replay used to cut.
        foreach (var round in transcript.Rounds)
        {
            round.Card?.CollapseReplayBars();
        }

        // Collapsing bars moved the blocks the retain boundary was anchored to: derive it again from the finished card.
        transcript.NormalizeCompactionBoundary();

        // A span that skipped a missing row and holds more than one opening message cannot say which turn its row
        // ended: the row stays unclaimed (its divider reads "—") rather than stamping another turn's card — an
        // unprovable pairing is worse than none.
        HashSet<TurnMetric>? ambiguous = null;
        for (var i = 0; i < ends.Length; i++)
        {
            if (spanGapped[i] && spanOpeners[i] > 1)
            {
                (ambiguous ??= []).Add(ends[i]);
            }
        }

        // The pairing itself: a card's own last position meets the row that names it. Rows whose seq no card consumed
        // (an older page's rows, one the replay never reached) simply stay unclaimed, so the same whole-session list
        // serves every page without slicing. A row seeds its card's readings and nothing else.
        //
        // The page's round numbers stay one sequence: the count the replay assigned is ordered by construction, while a
        // row's own turn number can skip (a row the recorder dropped) or repeat what a neighbour says, and adopting it
        // card by card is what made two rounds of one page both read "第 N 轮". What the rows can correct is where the
        // sequence starts - the count also counts stored user messages that opened no turn (receipts, interjections) -
        // so they move the whole page by one amount, and only when every paired card derives the same one.
        var paired = 0;
        int? turnsBeforePage = null;
        var turnsBeforeAgree = true;
        if (lastSeqOfCard is not null && bySeq is not null)
        {
            foreach (var (card, seq) in lastSeqOfCard)
            {
                if (!bySeq.TryGetValue(seq, out var metric) || (ambiguous is not null && ambiguous.Contains(metric)))
                {
                    continue;
                }

                card.SeedReplayMetrics(metric);
                paired++;
                var derived = metric.Turn - (card.Round - transcript.RoundSeed);
                if (turnsBeforePage is not { } known)
                {
                    turnsBeforePage = derived;
                }
                else if (known != derived)
                {
                    turnsBeforeAgree = false;
                }
            }
        }

        if (paired > 0 && turnsBeforeAgree && turnsBeforePage is { } baseTurn)
        {
            transcript.ShiftRoundNumbers(baseTurn - transcript.RoundSeed);
        }

        return new TokenUsage(inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens, cacheWrite1hTokens);
    }

    /// <summary>
    /// Whether the compaction at the current replay position belongs to the turn card already open: the metrics span
    /// covering the last message reaches past the compaction's sequence. Without a span (older history beyond the
    /// metrics rows, or a store that never recorded them) the replay's own open-turn state is the fallback.
    /// </summary>
    private static TurnMetric[] SortMetricsByLastSeq(IReadOnlyList<TurnMetric> metrics)
    {
        if (metrics.Count == 0)
        {
            return [];
        }

        var list = new List<TurnMetric>(metrics.Count);
        var sorted = true;
        var prev = long.MinValue;
        for (var i = 0; i < metrics.Count; i++)
        {
            var metric = metrics[i];
            if (metric.LastSeq is > 0 and var seq)
            {
                if (seq < prev)
                {
                    sorted = false;
                }

                prev = seq;
                list.Add(metric);
            }
        }

        if (list.Count == 0)
        {
            return [];
        }

        if (!sorted)
        {
            list.Sort(static (a, b) => a.LastSeq!.Value.CompareTo(b.LastSeq!.Value));
        }

        return list.ToArray();
    }

    private static CompactionRecord[] SortCompactionsBySeq(IReadOnlyList<CompactionRecord> compactions)
    {
        if (compactions.Count == 0)
        {
            return [];
        }

        var result = new CompactionRecord[compactions.Count];
        var sorted = true;
        var prev = long.MinValue;
        for (var i = 0; i < compactions.Count; i++)
        {
            var item = compactions[i];
            if (item.Seq < prev)
            {
                sorted = false;
            }

            prev = item.Seq;
            result[i] = item;
        }

        if (!sorted)
        {
            Array.Sort(result, static (a, b) => a.Seq.CompareTo(b.Seq));
        }

        return result;
    }

    private static bool IsBoundary(CompactionRecord record, long? latestCompletedSeq) =>
        record.Status == CompactionStatus.Completed && record.Seq == latestCompletedSeq;

    private static bool InCard(int rowAt, TurnMetric[] ends, bool turnOpen, long compactionSeq) =>
        rowAt < ends.Length
            ? ends[rowAt].LastSeq is { } last && last >= compactionSeq
            : turnOpen;

    /// <summary>
    /// Draws one persisted compaction where it happened: inside the turn card that was open at its sequence (an automatic
    /// or mid-turn manual compaction) or as its own round between turns (an idle manual compaction). A completed row that
    /// is still the session's boundary becomes the divider and puts the retain boundary above the message its retained
    /// tail starts at; every other completed row is a superseded line. Returns the spend stored on the row so the reopened
    /// session's usage total covers the same page as its messages.
    /// </summary>
    private static TokenUsage ApplyCompaction(
        TranscriptViewModel transcript,
        CompactionRecord record,
        bool inCard,
        bool boundary)
    {
        var content = new CompactionViewModel();
        if (record.Status == CompactionStatus.Completed)
        {
            content.Complete(record.Summary, record.Usage, superseded: !boundary, keepSeq: record.KeepSeq);
        }
        else if (record.Status == CompactionStatus.Failed)
        {
            var interrupted = string.Equals(record.ErrorType, "compaction.interrupted", StringComparison.Ordinal);
            content.Fail(
                interrupted ? CompactionStrings.InterruptedMessage() : record.Error ?? string.Empty,
                record.Usage,
                interrupted);
        }

        // A Running row stays in its live shape (title, no summary): it is not a failure yet and must not be hidden from
        // a reopened transcript while a compaction is in flight or before stale rows are settled.

        if (inCard && transcript.Current is { } card)
        {
            card.AddCompaction(content);
        }
        else
        {
            transcript.AddCompaction(content);
        }

        return record.Usage ?? TokenUsage.Empty;
    }

    /// <summary>What one message did to the transcript: nothing, content on the current card, or a turn opened.</summary>
    private enum ReplayMessage
    {
        None,
        Joined,
        Opened,

        /// <summary>A standalone synthetic notice that opens no turn card; a later assistant or tool message opens one.</summary>
        NoticeOpened,
    }

    /// <summary>
    /// Replays one message. Answers what it did — only <see cref="ReplayMessage.Joined"/> and
    /// <see cref="ReplayMessage.Opened"/> messages join the card that is current, everything the turn's own row can
    /// pair by; a receipt draws as the reply card it is and never claims a turn's position. A user message is the
    /// span's opening input only when the span's row can bound it (<paramref name="strict"/>) and nothing opened
    /// yet; a later one inside a strict span is mid-turn steering, delivered at a tool-batch boundary and shown as
    /// the notice the live turn showed — never a card of its own, so the turn's tail stays on the card its question
    /// opened. Without a strict span (a row whose turn number skipped a missing one, history beyond the last row)
    /// every user message opens a card, exactly as it always did.
    /// </summary>
    /// <param name="previousAt">
    /// When the message before this one was written. A reasoning block starts there: the stored message holds one instant for
    /// reasoning and answer, so measuring the step from its own message closed it on the very next block and a reopened turn
    /// read every reasoning stretch as <c>0ms</c>.
    /// </param>
    private static ReplayMessage Apply(
        TranscriptViewModel transcript,
        StoredMessage stored,
        TurnMetric? covered,
        bool strict,
        ref bool spanOpened,
        DateTimeOffset previousAt)
    {
        var message = stored.Message;
        var at = stored.At;
        switch (message.Role)
        {
            case MessageRole.User:
                if (message.Kind == MessageKind.Synthetic && SyntheticNotice.TryCreate(message) is { } synthetic)
                {
                    if (strict && spanOpened && transcript.Current is not null)
                    {
                        transcript.NoteMessageRow(stored.Seq, transcript.Current.AddSyntheticNotice(synthetic));
                        return ReplayMessage.Joined;
                    }

                    if (covered is not null)
                    {
                        spanOpened = true;
                        transcript.NoteMessageRow(stored.Seq, transcript.AddSyntheticNotice(synthetic));
                        transcript.BeginTurn(at, closePrevious: true);
                        return ReplayMessage.Opened;
                    }

                    // Outside any turn metrics span the notice stands alone: opening a card here would leave an empty
                    // meta-only turn behind when the synthetic message is the page's last stored row.
                    transcript.NoteMessageRow(stored.Seq, transcript.AddSyntheticNotice(synthetic));
                    transcript.CloseCurrentForNotice(at);
                    return ReplayMessage.NoticeOpened;
                }

                if (message.Kind == MessageKind.Shell)
                {
                    transcript.NoteMessageRow(
                        stored.Seq,
                        transcript.AddNotice(SessionStrings.SessionShellFinishedText(
                            message.ShellCommand ?? string.Empty,
                            ToolRowViewModel.Compact(ShellOutputOf(message), 600))));
                    return ReplayMessage.None;
                }

                if (message.Kind == MessageKind.LocationSwitched)
                {
                    transcript.NoteMessageRow(
                        stored.Seq,
                        transcript.AddNotice(SessionStrings.SessionWorkingDirectoryChangedText(message.Directory ?? string.Empty)));
                    return ReplayMessage.None;
                }

                var text = message.Kind == MessageKind.Skill
                    ? message.Description is { Length: > 0 } description
                        ? description
                        : SessionStrings.SessionSkillActivated(message.SkillName ?? string.Empty)
                    : OrchestrationDirective.Strip(TextOf(message, skipAttachments: true));
                var attachments = AttachmentsOf(message);
                var mentions = ComposerMentions.ExtractBlocks(message.Content);
                if (text.Length == 0 && attachments.Count == 0)
                {
                    return ReplayMessage.None;
                }

                if (strict && spanOpened && transcript.Current is not null)
                {
                    transcript.NoteMessageRow(
                        stored.Seq,
                        transcript.Current.AddNotice(
                            SessionStrings.SessionComposerInterjectedNoticeText(text, attachments),
                            fromUser: true,
                            fullText: string.IsNullOrWhiteSpace(text) ? null : text));
                    return ReplayMessage.Joined;
                }

                if (covered is not null)
                {
                    spanOpened = true;
                }

                transcript.AddUserMessage(text, at, attachments, stored.Seq, mentions);
                transcript.BeginTurn(at, closePrevious: true);
                return ReplayMessage.Opened;
            case MessageRole.Assistant:
                var card = transcript.Current ?? transcript.BeginTurn(at);

                // The content is replayed in its stored order: a provider records the reasoning of a request before the answer
                // of that request, and a reopened session must show the thinking rows the live one showed. A reasoning block
                // starts where the block before it ended - the previous message, or the piece of this one that preceded it -
                // and the block after it closes it, so the segment spans the interval the store can actually witness.
                var firstBlock = card.Blocks.Count;
                var from = previousAt;
                var thinkingBlock = 0;
                foreach (var block in message.Content)
                {
                    switch (block)
                    {
                        case TextBlock piece when piece.Text.Length > 0:
                            card.AppendText(piece.Text, stored.At);
                            break;
                        case ThinkingBlock thinking when thinking.Text.Length > 0:
                            card.AppendThinkingStored(thinking.Text, from, stored.Seq, thinkingBlock++);
                            break;
                        case ToolCallBlock call:
                            card.AddTool(new ToolCall(call.Id, call.Name, call.ArgumentsJson) { ToolKind = call.ToolKind }, stored.At, stored.Seq);
                            break;
                    }

                    from = stored.At;
                }

                // Where this message's blocks begin: a compaction whose retained tail starts at this message takes that
                // block when the compaction row is replayed later in the stream.
                card.NoteAssistantMessage(stored.Seq, firstBlock);
                return ReplayMessage.Joined;
            case MessageRole.Tool:
                var target = transcript.Current;
                if (target is null)
                {
                    return ReplayMessage.None;
                }

                foreach (var block in message.Content)
                {
                    if (block is ToolResultBlock result)
                    {
                        target.CompleteTool(
                            new ToolCall(result.CallId, string.Empty, string.Empty),
                            new ToolResult(result.Blocks, result.IsError),
                            stored.At,
                            stored.Seq);
                    }
                }

                // A tool message closes its call, never the turn: a turn that ran nine calls ends on the last one, and the
                // next assistant message belongs to the same card. Finishing here cut every stage off its neighbours and
                // closed the following calls as failures.
                return ReplayMessage.Joined;
            default:
                return ReplayMessage.None;
        }
    }

    /// <summary>The attachments of a user message: images, files, and text files inlined in the attachment shape.</summary>
    private static List<ContentBlock> AttachmentsOf(ChatMessage message)
    {
        List<ContentBlock>? attachments = null;
        foreach (var block in message.Content)
        {
            if (block is ImageBlock or FileBlock || TextAttachment.IsAttachment(block))
            {
                (attachments ??= []).Add(block);
            }
        }

        return attachments ?? [];
    }

    private static string TextOf(ChatMessage message, bool skipAttachments = false)
    {
        var content = message.Content;
        string? single = null;
        StringBuilder? builder = null;
        for (var i = 0; i < content.Count; i++)
        {
            var block = content[i];
            if (block is TextBlock text && !(skipAttachments && TextAttachment.IsAttachment(block)))
            {
                if (single is null)
                {
                    single = text.Text;
                }
                else
                {
                    builder ??= new StringBuilder(single.Length + text.Text.Length).Append(single);
                    builder.Append(text.Text);
                }
            }
        }

        return builder is not null ? builder.ToString() : single ?? string.Empty;
    }

    private static string ShellOutputOf(ChatMessage message)
    {
        var text = TextOf(message);
        const string marker = "\n\nOutput:\n";
        var index = text.LastIndexOf(marker, StringComparison.Ordinal);
        return index >= 0 ? text[(index + marker.Length)..] : text;
    }

    private static bool IsTurnOpener(ChatMessage message) =>
        message.Role == MessageRole.User && message.Kind is not (MessageKind.Shell or MessageKind.LocationSwitched);
}
