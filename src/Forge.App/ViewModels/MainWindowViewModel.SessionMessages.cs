using System.Collections.Concurrent;
using System.Globalization;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Automations;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Notifications;
using Forge.Core.Agents;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// The window's half of session-to-session delivery (forge-core "session messaging"/"reply receipt"): it
/// runs the turn a <c>message_session</c> delivery asks for inside the session's own tab when that tab is open, numbers and
/// closes the checkpoint of a turn Core has to drive itself, reads a turn's change line out of <c>turn_checkpoints</c>, and
/// hands the receipt back to the session that asked.
/// <para>This is the seam Core cannot fill on its own: the root's turns are started here (never by Core), and the transcript,
/// the stop button and the turn numbering belong to the view models. Every member may arrive on a worker thread and
/// marshals itself.</para>
/// </summary>
internal sealed partial class MainWindowViewModel : ISessionMessageEndpoint
{
    /// <summary>
    /// The sessions the <c>@</c> picker of one root offers: the agent sessions the user opened under it, by their stored
    /// name (what the tree and the picker show). Filled from the store on demand and refreshed whenever one is created,
    /// renamed or closed; a draft has no row yet and therefore no name to mention.
    /// </summary>
    private readonly Dictionary<string, IReadOnlyList<SessionMentionTarget>> mentionTargets = new(StringComparer.Ordinal);

    /// <summary>Roots whose agent sessions are being read from the store right now, so a burst of calls reads once.</summary>
    private readonly HashSet<string> mentionReads = new(StringComparer.Ordinal);

    /// <summary>
    /// The turns Core is driving itself right now, by session id: a delivery to a session whose tab is not open here runs on
    /// Core's side (<see cref="BeginSessionTurnAsync"/>/<see cref="EndSessionTurnAsync"/> are its whole view of it), so the two
    /// readings a metrics row needs are taken around it here, and the close brings the outcome the row records - the only
    /// report of it such a turn produces. Written by Core's delivery thread, hence concurrent.
    /// </summary>
    private readonly ConcurrentDictionary<string, DeliveryTurnMetrics> deliveryTurns = new(StringComparer.Ordinal);

    /// <summary>One <c>turn_metrics</c> row of a turn Core drove itself, as far as the App can see it.
    /// <paramref name="StartSeq"/> is the session's message-stream position when the turn began (null when it could not be
    /// read): the position the row may name, taken from the store rather than from an instance, because the delivery's
    /// instance may not exist yet at this point.</param>
    private sealed record DeliveryTurnMetrics(
        int Turn, DateTimeOffset StartedAt, RootCounters Start, string? Provider, string? Model, long? StartSeq);

    /// <summary>Hands this window to the runtimes as their delivery seam; called once when the window is built.</summary>
    private void InitializeSessionMessages()
    {
        composition.SessionMessagingEndpoint = this;
        // A committed fix is re-reviewed by the session's own host. The runtime that holds the reviewer lives in this window, so
        // the commit (which knows only a session id) asks here; a session whose tab is closed answers false and its commit stands.
        composition.StepReviewStarter = StartAutoRereviewAsync;
        // A receipt's "open the full report" entry: the card is a leaf and knows nothing of preview tabs or artifact stores.
        ArtifactOpener.Handler = OpenArtifact;
    }

    // ---------------------------------------------------------------- ISessionMessageEndpoint

    /// <summary>
    /// Whether the session is busy right now (a turn running, queued messages): the tool says "queued" then. Only roots are
    /// asked - a user session's own run state is Core's to see on the instance it drives.
    /// <para>The tool calls this from a worker thread while <c>sessions</c> and the queue are UI-thread state (a plain
    /// dictionary and an <c>ObservableCollection</c>), so the reading is marshalled to the UI thread and never made where it
    /// would race a write. This is what the seam's contract asks of the implementation. Because that marshal blocks, the
    /// caller must be outside <see cref="SessionMessenger"/>'s gate: the UI thread takes the same gate from the stop button
    /// (<see cref="SessionMessenger.CancelPending"/>), and a call made under the lock would freeze the window.</para>
    /// </summary>
    public bool IsBusy(string sessionId) =>
        Dispatcher.UIThread.CheckAccess()
            ? IsBusyOnUiThread(sessionId)
            : Dispatcher.UIThread.Invoke(() => IsBusyOnUiThread(sessionId));

    /// <summary>The busy reading itself; UI thread only (<see cref="IsBusy"/> is its only caller).</summary>
    private bool IsBusyOnUiThread(string sessionId) =>
        sessions.TryGetValue(sessionId, out var session)
        && (session.IsRunning || session.HasQueued || session.HasPendingComposer);

    /// <summary>
    /// One delivered turn, run inside the session's own tab. Null means the tab is not open (Core then either drives a user
    /// session itself or reports that the root cannot run), so this returns null at once when there is no view and never
    /// looks again.
    /// <para>The wait never expires and never polls (forge-core "会话间投递"): the queue ceiling refused at send time, so a busy
    /// target is waited out however long it takes, woken by the tab's idle signal - the turn it runs, its own queue draining,
    /// a compaction, the turn-start gate, a handover, a sub-agent finishing, the tab turning read-only or closing. Only the
    /// delivery's stop token (the root's stop) ends it early. This is the path a root's delivery takes, since the app holds the
    /// root's turn; whatever this returns - an outcome, or null for no view - the caller still writes the initiator's
    /// receipt.</para>
    /// </summary>
    public async Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        while (!ct.IsCancellationRequested)
        {
            if (disposed || closing)
            {
                return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Stopped, "the window is closing", 0);
            }

            var step = await DispatcherUiThread.Instance
                .InvokeAsync(() => TryRunDeliveredTurnAsync(request, ct))
                .ConfigureAwait(false);
            if (!step.HasView)
            {
                return null;
            }

            if (step.Outcome is { } outcome)
            {
                return outcome;
            }

            // The tab is open but busy: the wait sits on the tab's idle signal until its turn ends, its queue drains, its
            // handover finishes or its sub-agent does - whatever held it. No timer looks again, and no clock gives up: the
            // only way out besides the signal is the root's stop.
            try
            {
                await step.Idle!.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Stopped, "cancelled", 0);
            }
        }

        return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Stopped, "cancelled", 0);
    }

    /// <summary>
    /// One look at the session on the UI thread: whether its tab exists, the turn's outcome when the tab was free, and - when it
    /// was not - the signal that completes when the tab's busy state changed. Opening the tab never takes the user away from the
    /// session they are in.
    /// </summary>
    private async Task<(bool HasView, SessionTurnOutcome? Outcome, Task? Idle)> TryRunDeliveredTurnAsync(
        SessionTurnRequest request,
        CancellationToken stop)
    {
        var session = await FindOrOpenSessionForDeliveryAsync(request.SessionId).ConfigureAwait(true);
        // A closed view is no view: a disposed or read-only tab can never run this delivery, and waiting on it would be a
        // wait with no wake-up left. Core decides what a missing view means (it drives the session itself or reports that
        // the root cannot run).
        if (session is null || session.IsAutomationClosed)
        {
            return (false, null, null);
        }

        // From here to the signal grab below, nothing yields the UI thread (a busy tab is found in the dictionary and the
        // busy look returns before its first await), and every busy source runs on this same thread: a transition between
        // the look and the grab cannot slip past unobserved, which is what keeps the wake-up from getting lost.
        var outcome = await session.RunDeliveredTurnAsync(request.Message, request.FromName, stop).ConfigureAwait(true);
        return (true, outcome, outcome is null ? session.IdleSignal : null);
    }

    /// <summary>
    /// The live view of a session, opened in the background when it has none: a delivered message runs in the session's own
    /// tab (its transcript, its checkpoint numbering, its stop button), and so does a sub-agent's receipt, so a closed tab is
    /// opened first and the session the user is looking at is put back in front afterwards.
    /// </summary>
    private async Task<SessionWorkspaceViewModel?> FindOrOpenSessionForDeliveryAsync(string sessionId)
    {
        if (sessions.TryGetValue(sessionId, out var open))
        {
            return open;
        }

        SessionInfo? info;
        try
        {
            info = await BackgroundRead.RunAsync(token => composition.Sessions.GetSessionAsync(sessionId, token), CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Session.ZLogWarning($"delivered message: session '{sessionId}' not read: {exception.Message}");
            return null;
        }

        if (info is null || info.Status != SessionStatus.Active || disposed || closing)
        {
            return null;
        }

        // Opening activates the new tab; a delivery must not take the user away from the session they are in.
        var previous = ActiveSession;
        try
        {
            if (info.ParentSessionId is not null)
            {
                await OpenAgentSessionByIdAsync(info.Id, CancellationToken.None).ConfigureAwait(true);
            }
            else
            {
                await OpenSessionByIdAsync(info.Id, CancellationToken.None).ConfigureAwait(true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException)
        {
            AppLogs.Session.ZLogWarning($"delivered message: session '{sessionId}' not opened: {exception.Message}");
            return null;
        }

        if (previous is not null && !ReferenceEquals(previous, ActiveSession) && sessions.ContainsKey(previous.SessionId))
        {
            ShowSessionTab(previous);
            ActiveSession = previous;
        }

        return sessions.TryGetValue(sessionId, out var opened) ? opened : null;
    }

    /// <summary>
    /// Opens the checkpoint of a turn Core drives itself (a user session with no tab): the same numbering and the same store
    /// the session's own tab uses, so the receipt's change line is the child's own turn. The instance reading the turn's
    /// metrics row will be measured against is taken here, before the run starts (<see cref="RecordDeliveryTurnMetricsAsync"/>),
    /// together with the session's own stream position - read off the store, because the delivery may run on an instance this
    /// process has not built yet, and "no instance" is not "no messages".
    /// </summary>
    public async Task<int> BeginSessionTurnAsync(string sessionId, string workingDirectory, CancellationToken ct)
    {
        var next = await composition.Checkpoints.NextTurnNumberAsync(sessionId, ct).ConfigureAwait(false);
        await composition.Checkpoints.BeginAsync(sessionId, next, workingDirectory, ct).ConfigureAwait(false);
        var reading = await ReadTurnCountersAsync(sessionId).ConfigureAwait(false);
        var startSeq = await ReadSessionTailAsync(sessionId, ct).ConfigureAwait(false);
        deliveryTurns[sessionId] = new DeliveryTurnMetrics(
            next, DateTimeOffset.UtcNow, reading.Counters, reading.Provider, reading.Model, startSeq);
        return next;
    }

    /// <summary>
    /// Closes the checkpoint a turn Core drove, and records the metrics row that turn owes <c>turn_metrics</c> (forge-app
    /// "轮次改动", one row per turn): its tokens are the delivered instance's two readings subtracted, its streaming time is
    /// the same pair of readings and never a wall clock, and a reading that is gone writes zero rather than a guess. The row
    /// is written whatever the checkpoint did - a directory that is not a repository records no checkpoint and still a turn.
    /// <paramref name="status"/> and <paramref name="reason"/> are the outcome Core reports here and nowhere else: the row
    /// records them, so a failed or stopped delivery leaves a failed or stopped row instead of a completed one.
    /// </summary>
    public async Task EndSessionTurnAsync(
        string sessionId,
        int turn,
        SessionReplyStatus status,
        string? reason,
        string workingDirectory,
        long lastSeq,
        CancellationToken ct)
    {
        try
        {
            await composition.Checkpoints.CompleteAsync(sessionId, turn, workingDirectory, ct).ConfigureAwait(false);
        }
        finally
        {
            await RecordDeliveryTurnMetricsAsync(sessionId, turn, status, reason, lastSeq).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The session's own message-stream position, or null when it cannot be read: a row that cannot prove where its turn
    /// began names no position instead of guessing one.
    /// </summary>
    private async Task<long?> ReadSessionTailAsync(string sessionId, CancellationToken ct)
    {
        try
        {
            return await composition.Sessions.LastSeqAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Usage.ZLogWarning($"delivered turn: last seq of '{sessionId}' not read: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Hands one delivered turn's row to the app's background metrics writer.
    /// <para><b>What this seam knows.</b> Core runs the turn and calls <see cref="EndSessionTurnAsync"/> with the outcome the
    /// run reached, so the row records that outcome instead of assuming a completed turn, and its error column gets the
    /// reason that came with it - null when it came with none, because the App never makes one up. Everything the App cannot
    /// know about a turn it never watched is left out rather than zeroed: tool calls stay null and a turn that did not
    /// complete keeps its token columns null. The streaming time is still written on every row, as the difference of the
    /// instance's own two readings clamped at zero (a counter that went backwards is not negative streaming).</para>
    /// <para><b>The position.</b> Core hands over the <em>instance's</em> last seq, not this turn's, so the row names it only
    /// when the stream moved past where the turn began - a zero-write delivery (refused, or failed before its input landed)
    /// names nothing. The comparison is between two positions in one stream, which is why it no longer requires the end
    /// instance to be the one held at the start: a delivery is exactly the case where the instance appears only once the
    /// run begins, and demanding the same object there is what left those rows positionless.</para>
    /// </summary>
    private async Task RecordDeliveryTurnMetricsAsync(string sessionId, int turn, SessionReplyStatus status, string? reason, long lastSeq)
    {
        if (!deliveryTurns.TryRemove(sessionId, out var started) || started.Turn != turn)
        {
            return;
        }

        if (composition.MetricsRecorder is not { Enabled: true } recorder)
        {
            return;
        }

        try
        {
            var end = await ReadTurnCountersAsync(sessionId).ConfigureAwait(false);
            // A rebuilt instance starts from zero: the reading taken before the run means nothing against it, so the turn is
            // recorded as an unreported one (tokens null, stream 0) instead of differencing two different agents.
            var same = end.Counters.Instance is { } instance && ReferenceEquals(instance, started.Start.Instance);
            recorder.Record(TurnMetricsRowFactory.BuildForOutcome(
                sessionId,
                turn,
                started.StartedAt,
                DateTimeOffset.UtcNow,
                TurnMetricsRowFactory.StatusOf(status),
                error: reason,
                same ? end.Counters.Usage : TokenUsage.Empty,
                same ? started.Start.Usage : TokenUsage.Empty,
                same ? end.Counters.Stream : TimeSpan.Zero,
                same ? started.Start.Stream : TimeSpan.Zero,
                toolCalls: null,
                started.Provider,
                started.Model,
                effort: null,
                // Positions, not instances: the seam's last seq is the instance's tail, the baseline is the store's tail
                // when the turn began. Both index the session's one message stream, so a moved stream is this turn's write
                // whatever instance carried it - and an unmoved one belongs to no card.
                lastSeq: started.StartSeq is { } startSeq && lastSeq > startSeq ? lastSeq : null));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A row is never worth a delivery: the writer promises never to throw, this is the belt to that suspender.
            AppLogs.Usage.ZLogWarning($"delivered turn metrics row not queued: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// The counters of the instance that owns <paramref name="sessionId"/> (a user-driven child of one of this window's
    /// roots): its cumulative usage and model-streaming time, plus the model it runs, with the instance kept so a rebuilt one
    /// is never differenced against its predecessor. <see cref="RootCounters.None"/> when the host holds no such instance.
    /// </summary>
    private async Task<(RootCounters Counters, string? Provider, string? Model)> ReadTurnCountersAsync(string sessionId)
    {
        try
        {
            var runtime = await RuntimeOfAsync(sessionId).ConfigureAwait(false);
            if (runtime?.FindUserChild(sessionId) is not { } child)
            {
                return (RootCounters.None, null, null);
            }

            var (usage, stream) = child.ReadCounters();
            var model = child.Definition.Model;
            return (new RootCounters(usage, stream, child, child.LastPersistedSeq),
                model.ProviderId is { Length: > 0 } provider ? provider : null,
                model.Model is { Length: > 0 } declared ? declared : null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Usage.ZLogWarning($"delivered turn counters of '{sessionId}' not read: {exception.GetType().Name}: {exception.Message}");
            return (RootCounters.None, null, null);
        }
    }

    /// <summary>
    /// One turn's change line, from the tree hashes <c>turn_checkpoints</c> recorded around it: how many files changed and how
    /// many lines went in and out. Null when the session has no checkpoint for that turn (a directory that is not a
    /// repository, or a write that failed) - the receipt then says "0 files", which is what the store actually holds.
    /// </summary>
    public async Task<SessionTurnChanges?> ReadChangesAsync(string sessionId, int turn, CancellationToken ct)
    {
        IReadOnlyList<TurnCheckpoint> checkpoints;
        try
        {
            checkpoints = await composition.TurnCheckpoints.ListAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Session.ZLogWarning($"delivered message: checkpoints of '{sessionId}' not read: {exception.Message}");
            return null;
        }

        TurnCheckpoint? checkpoint = null;
        foreach (var stored in checkpoints)
        {
            if (stored.Turn == turn)
            {
                checkpoint = stored;
                break;
            }
        }

        if (checkpoint is not { TreeAfter: { Length: > 0 } after })
        {
            return null;
        }

        try
        {
            var files = await composition.Git
                .GetTreeDiffAsync(checkpoint.WorktreePath, checkpoint.TreeBefore, after, ct)
                .ConfigureAwait(false);
            var added = 0L;
            var removed = 0L;
            foreach (var file in files)
            {
                added += file.AddedLineCount;
                removed += file.RemovedLineCount;
            }

            return new SessionTurnChanges(files.Count, added, removed);
        }
        catch (Exception exception) when (exception is GitException or IOException or InvalidOperationException)
        {
            AppLogs.Session.ZLogWarning($"delivered message: turn diff of '{sessionId}' not read: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// One receipt for the session that asked (forge-core "reply receipt"): the receipt is that session's next task, so an idle
    /// tab runs it at once and a busy one takes it into the turn in flight - the model reads it at that turn's next tool-batch
    /// boundary (or the fallback read before the turn ends), instead of the session finishing an answer that already calls the
    /// other side "still running". True once it is taken or written down; false when nothing kept it, so the messenger keeps it
    /// itself instead of believing it landed.
    /// </summary>
    public Task<bool> DeliverReceiptAsync(string initiatorSessionId, string text, string? fromSessionId) =>
        string.IsNullOrEmpty(initiatorSessionId) || string.IsNullOrWhiteSpace(text)
            ? Task.FromResult(false)
            : Dispatcher.UIThread.CheckAccess()
                ? DeliverReceiptOnUiThreadAsync(initiatorSessionId, text, fromSessionId)
                : Dispatcher.UIThread.InvokeAsync(() => DeliverReceiptOnUiThreadAsync(initiatorSessionId, text, fromSessionId));

    /// <summary>The hand-over itself; UI thread only (<see cref="DeliverReceiptAsync"/> is its only caller).</summary>
    private async Task<bool> DeliverReceiptOnUiThreadAsync(string initiatorSessionId, string text, string? fromSessionId)
    {
        if (!disposed && !closing)
        {
            // A receipt is a task like any other for this tab: idle runs it now, busy folds it into the turn in flight. It is
            // never stored behind a running turn - the other session finished, and a turn that is still working has to know
            // that before it plans its next step. A receipt no running turn takes (the tab is between turns, compacting, or
            // read-only) is queued as the task it is, with the flag that marks the turn it starts as the receipt's own: that
            // turn answers, and cannot deliver back.
            //
            // A tab that is not open is opened first (through the delivery path's own rule: Active only, the session the user is
            // looking at put back in front) and then takes the same route, so a background child's report becomes a visible new
            // turn of the session that sent the work instead of a row nobody is told about.
            // Whether the user is looking at the transcript this reply lands in, read before the delivery may open and
            // activate the initiator's tab. With no tab yet, the open leaves that tab in front exactly when nobody was in
            // front to put back; otherwise the session the user is in returns and the reply lands behind it.
            var shownBefore = ActiveSession is null;
            if (sessions.TryGetValue(initiatorSessionId, out var initiator))
            {
                shownBefore = IsOnScreen(initiator);
            }

            await DeliverReceiptAsync(
                    initiatorSessionId,
                    text,
                    fromSessionId,
                    id => sessions.TryGetValue(id, out var open) ? open : null,
                    FindOrOpenSessionForDeliveryAsync,
                    row =>
                    {
                        // A reply that landed in a transcript the user is not looking at carries the unread mark; the one
                        // on screen needs nothing - the transcript it went into is right there.
                        if (!shownBefore)
                        {
                            row.HasUnread = true;
                            SetSessionUnread(row.SessionId, unread: true);
                        }
                    },
                    // No tab this window can open (archived, removed, unreadable, or a window already closing): the row in the store
                    // is what a later reopen replays as the receipt it is. A store that refuses it throws, and the messenger keeps the
                    // receipt itself - that is the one outcome where answering "kept" would lose it for good.
                    () => composition.Sessions.AppendAsync(
                        initiatorSessionId,
                        ChatMessage.User(text),
                        null,
                        CancellationToken.None))
                .ConfigureAwait(true);
            return true;
        }

        // The window is closing: no view may take it, so the row is the only destination left.
        await composition.Sessions.AppendAsync(initiatorSessionId, ChatMessage.User(text), null, CancellationToken.None)
            .ConfigureAwait(true);
        return true;
    }

    /// <summary>
    /// Where a receipt goes, in the order Core's contract names it: a running turn of the session's own tab takes it (opened
    /// when it is not open), and the store row only when no tab can take it. Exactly one of the two happens - a receipt that
    /// ran in a tab must not also leave a row, or the next reopen replays it a second time. <paramref name="find"/> and
    /// <paramref name="findOrOpen"/> are the same look-then-open pair a delivered message uses, so a receipt and a delivery
    /// never disagree about which sessions may be opened.
    /// <para>Returns whether a tab took it; false means <paramref name="keepInStore"/> ran.</para>
    /// </summary>
    internal static async Task<bool> DeliverReceiptAsync(
        string sessionId,
        string text,
        string? fromSessionId,
        Func<string, SessionWorkspaceViewModel?> find,
        Func<string, Task<SessionWorkspaceViewModel?>> findOrOpen,
        Action<SessionWorkspaceViewModel> delivered,
        Func<Task> keepInStore)
    {
        ArgumentNullException.ThrowIfNull(find);
        ArgumentNullException.ThrowIfNull(findOrOpen);
        ArgumentNullException.ThrowIfNull(delivered);
        ArgumentNullException.ThrowIfNull(keepInStore);
        var session = find(sessionId) ?? await findOrOpen(sessionId).ConfigureAwait(false);
        if (session is not null
            && (session.TryAcceptReply(text, fromSessionId) || session.TryQueueMessage(text, receipt: true)))
        {
            delivered(session);
            return true;
        }

        await keepInStore().ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// The receipt card's "open the full report": the part of a report past the receipt's caps lives in an artifact whose id
    /// the receipt carries. The preview tab opens files, so the stored bytes are written to the temp folder first and opened
    /// from there - the route the transcript's pictures take. A pointer whose artifact is gone (a purged session) says so
    /// instead of doing nothing visible.
    /// </summary>
    private void OpenArtifact(string artifactId, string fileName) => _ = OpenArtifactAsync(artifactId, fileName);

    private async Task OpenArtifactAsync(string artifactId, string fileName)
    {
        if (string.IsNullOrWhiteSpace(artifactId) || composition.Artifacts is not { } artifacts)
        {
            return;
        }

        try
        {
            if (await artifacts.GetInfoAsync(artifactId, CancellationToken.None).ConfigureAwait(true) is not { } info)
            {
                NoteMissingReport(artifactId);
                return;
            }

            var content = await artifacts.ReadAsync(artifactId, 0, null, CancellationToken.None).ConfigureAwait(true);
            var path = await Task.Run(() => ReceiptReport.Materialize(info, content, fileName), CancellationToken.None).ConfigureAwait(true);
            if (path is null)
            {
                NoteMissingReport(artifactId);
                return;
            }

            OpenFile(path, newTab: false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"artifact '{artifactId}' of a receipt not opened: {exception.GetType().Name}: {exception.Message}");
            NoteMissingReport(artifactId);
        }
    }

    /// <summary>One toast for a pointer that leads nowhere; the artifact id is the body, since that is what the receipt names.</summary>
    private void NoteMissingReport(string artifactId) =>
        composition.Notifications.Notify(
            NotificationLevel.Warning,
            NotificationsStrings.NotificationsTitleArtifactMissingText(),
            LocText.Literal(artifactId),
            "receipt-report:" + artifactId);

    /// <summary>
    /// A receipt that sat in its tab's queue and never ran because the tab is closing: the row a later reopen replays. The seam
    /// answered "kept" when it queued the message, so this is the half that keeps that answer true.
    /// </summary>
    private void KeepQueuedReceipt(string sessionId, string text) => _ = KeepQueuedReceiptAsync(sessionId, text);

    private async Task KeepQueuedReceiptAsync(string sessionId, string text)
    {
        try
        {
            await composition.Sessions.AppendAsync(sessionId, ChatMessage.User(text), null, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogError($"session receipt for '{sessionId}' not stored after its tab closed: {exception.Message}");
        }
    }

    /// <summary>
    /// The runtime that owns <paramref name="sessionId"/> - its own for a root, its root's for an agent session - loading it
    /// when no tab has it. Null for a session that is not Active any more: an archived session's receipts are written to the
    /// store only, and its next resume reads them from there.
    /// </summary>
    private async Task<SessionRuntime?> RuntimeOfAsync(string sessionId)
    {
        SessionInfo? info;
        try
        {
            info = await BackgroundRead.RunAsync(token => composition.Sessions.GetSessionAsync(sessionId, token), CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Session.ZLogWarning($"session receipt: session '{sessionId}' not read: {exception.Message}");
            return null;
        }

        if (info is null || info.Status != SessionStatus.Active)
        {
            return null;
        }

        SessionInfo? root = info;
        if (info.ParentSessionId is { } parentId)
        {
            root = await BackgroundRead.RunAsync(token => composition.Sessions.GetSessionAsync(parentId, token), CancellationToken.None)
                .ConfigureAwait(true);
            if (root is null || root.Status != SessionStatus.Active)
            {
                return null;
            }
        }

        try
        {
            return composition.Runtimes.Get(root);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- the @ picker's session group

    /// <summary>
    /// The sessions one tab may mention (see <see cref="SessionMentionRules.Targets"/>); a root's stored rows are read once,
    /// from the store, the first time its picker is asked for them.
    /// </summary>
    private IReadOnlyList<SessionMentionTarget> SessionMentionTargetsFor(SessionWorkspaceViewModel view)
    {
        IReadOnlyList<SessionMentionTarget>? stored = null;
        if (!view.IsAgentSession)
        {
            if (mentionTargets.TryGetValue(view.SessionId, out var read))
            {
                stored = read;
            }
            else if (mentionReads.Add(view.SessionId))
            {
                _ = ReadMentionTargetsAsync(view.SessionId);
            }
        }

        return SessionMentionRules.Targets(view, agentViews.Keys, stored);
    }

    /// <summary>Reads one root's stored agent sessions for the <c>@</c> picker, then refills every view of that root.</summary>
    private async Task ReadMentionTargetsAsync(string rootId)
    {
        IReadOnlyList<SessionMentionTarget> read = [];
        try
        {
            var children = await BackgroundRead.RunAsync(
                    token => composition.Catalog.QueryAsync(new SessionQuery { ParentSessionId = rootId }, token),
                    CancellationToken.None)
                .ConfigureAwait(true);
            List<SessionMentionTarget> targets = [];
            foreach (var child in children)
            {
                if (AgentSessionKinds.IsUserDriven(child.ChildDriver) && child.Status == SessionStatus.Active)
                {
                    targets.Add(new SessionMentionTarget(child.Id, child.Title));
                }
            }

            read = targets;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Session.ZLogWarning($"the sessions of '{rootId}' not listed for the @ picker: {exception.Message}");
        }
        finally
        {
            mentionReads.Remove(rootId);
        }

        mentionTargets[rootId] = read;
        RefreshSessionMentionsOf(rootId);
    }

    /// <summary>Refills the <c>@</c> picker of every view of one root (its own tab and its agent-session tabs).</summary>
    private void RefreshSessionMentionsOf(string rootId)
    {
        if (disposed)
        {
            return;
        }

        foreach (var (session, _) in agentViews)
        {
            if (string.Equals(session.AgentSessionRoot?.Id, rootId, StringComparison.Ordinal))
            {
                session.RefreshSessionMentions();
            }
        }

        if (sessions.TryGetValue(rootId, out var root) && !root.IsAgentSession)
        {
            root.RefreshSessionMentions();
        }
    }

    /// <summary>
    /// An agent session was renamed: the <c>@</c> picker of its root offers the stored list it read, so the old name must not
    /// stay in it (a closed session is offered from that list, and an open popup reads it on every keystroke). The name is
    /// the only field a rename changes, so the entry is patched in place and the tabs of that root refill without a store read.
    /// </summary>
    private void RenameMentionTarget(string sessionId, string title)
    {
        if (disposed || string.IsNullOrEmpty(sessionId) || mentionTargets.Count == 0)
        {
            return;
        }

        List<(string RootId, SessionMentionTarget[] Targets)>? renamed = null;
        foreach (var (rootId, stored) in mentionTargets)
        {
            SessionMentionTarget[]? updated = null;
            for (var i = 0; i < stored.Count; i++)
            {
                if (!string.Equals(stored[i].SessionId, sessionId, StringComparison.Ordinal)
                    || string.Equals(stored[i].Name, title, StringComparison.Ordinal))
                {
                    continue;
                }

                updated ??= [.. stored];
                updated[i] = stored[i] with { Name = title };
            }

            if (updated is not null)
            {
                (renamed ??= []).Add((rootId, updated));
            }
        }

        if (renamed is null)
        {
            return;
        }

        foreach (var (rootId, targets) in renamed)
        {
            mentionTargets[rootId] = targets;
            RefreshSessionMentionsOf(rootId);
        }
    }

    /// <summary>
    /// One agent session is gone or was archived: the <c>@</c> picker's list is stale now (it only offers active sessions).
    /// </summary>
    private void OnMessageTargetClosed(string targetSessionId)
    {
        if (string.IsNullOrEmpty(targetSessionId) || disposed)
        {
            return;
        }

        // The stored list is stale now: the next open of the picker reads it again.
        mentionTargets.Clear();
    }

}
