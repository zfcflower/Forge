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
using Forge.Core.Storage;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// The window's half of session-to-session delivery (session messaging / reply receipt): it runs the turn a
/// <c>message_session</c> delivery asks for inside the target session's own tab while it is open and hands the receipt back
/// to the session that asked.
/// <para>This is the seam Core cannot fill on its own: the session turns are started here (never by Core), and the transcript,
/// the stop button and the turn numbering belong to the view models. Every member may arrive on a worker thread and
/// marshals itself.</para>
/// </summary>
internal sealed partial class MainWindowViewModel : ISessionMessageEndpoint
{
    /// <summary>
    /// The sessions the <c>@</c> picker offers: other Active main sessions of this workspace, by their stored name (what
    /// the tree and the picker show). Filled from the store on demand and refreshed whenever one is renamed or archived; a
    /// draft has no row yet and therefore no name to mention.
    /// </summary>
    private readonly Dictionary<string, IReadOnlyList<SessionMentionTarget>> mentionTargets = new(StringComparer.Ordinal);

    /// <summary>Roots whose agent sessions are being read from the store right now, so a burst of calls reads once.</summary>
    private readonly HashSet<string> mentionReads = new(StringComparer.Ordinal);

    /// <summary>Bumped whenever the active-session set changes; a read started for an older generation is discarded.</summary>
    private int mentionGeneration;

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
    /// Whether the session is busy right now (a turn running, queued messages): the tool says "queued" then. Every target is
    /// an independent main session with its own tab.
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
        && (session.HasActiveTurn || session.IsRewinding || session.IsCompacting || session.HasQueued || session.HasPendingComposer);

    /// <summary>
    /// One delivered turn, run inside the target session's own tab. Null means the tab is not open (the caller then reports
    /// that the target has no open view), so this returns null at once when there is no view and never looks again.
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
                return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Stopped, "the window is closing");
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
                return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Stopped, "cancelled");
            }
        }

        return new SessionTurnOutcome(string.Empty, SessionReplyStatus.Stopped, "cancelled");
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
        var outcome = await session.RunDeliveredTurnAsync(request.Message, request.FromName, request.FromSessionId, stop).ConfigureAwait(true);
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

        if (info is null || info.Status != SessionStatus.Active || info.ParentSessionId is not null || disposed || closing)
        {
            return null;
        }

        // Opening activates the new tab; a delivery must not take the user away from the session they are in.
        var previous = ActiveSession;
        try
        {
            await OpenSessionByIdAsync(info.Id, CancellationToken.None).ConfigureAwait(true);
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
    /// One receipt for the session that asked (forge-core "reply receipt"): the receipt is that session's next task, so an idle
    /// tab runs it at once and a busy one takes it into the turn in flight - the model reads it at that turn's next tool-batch
    /// boundary (or the fallback read before the turn ends), instead of the session finishing an answer that already calls the
    /// other side "still running". True once it is taken or written down; false when nothing kept it, so the messenger keeps it
    /// itself instead of believing it landed.
    /// </summary>
    public Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId) =>
        string.IsNullOrEmpty(initiatorSessionId) || message is null || !message.Content.OfType<TextBlock>().Any(static block => !string.IsNullOrWhiteSpace(block.Text))
            ? Task.FromResult(false)
            : Dispatcher.UIThread.CheckAccess()
                ? DeliverReceiptOnUiThreadAsync(initiatorSessionId, message, fromSessionId)
                : Dispatcher.UIThread.InvokeAsync(() => DeliverReceiptOnUiThreadAsync(initiatorSessionId, message, fromSessionId));

    /// <summary>The hand-over itself; UI thread only (<see cref="DeliverReceiptAsync"/> is its only caller).</summary>
    private async Task<bool> DeliverReceiptOnUiThreadAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId)
    {
        if (!disposed && !closing)
        {
            await DeliverReceiptAsync(
                    initiatorSessionId,
                    message,
                    fromSessionId,
                    id => sessions.TryGetValue(id, out var open) ? open : null,
                    FindOrOpenSessionForDeliveryAsync,
                    _ => { },
                    () => composition.Sessions.AppendAsync(
                        initiatorSessionId,
                        message,
                        null,
                        CancellationToken.None))
                .ConfigureAwait(true);
            return true;
        }

        // The window is closing: no view may take it, so the row is the only destination left.
        await composition.Sessions.AppendAsync(initiatorSessionId, message, null, CancellationToken.None)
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
        ChatMessage message,
        string? fromSessionId,
        Func<string, SessionWorkspaceViewModel?> find,
        Func<string, Task<SessionWorkspaceViewModel?>> findOrOpen,
        Action<SessionWorkspaceViewModel> delivered,
        Func<Task> keepInStore)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(find);
        ArgumentNullException.ThrowIfNull(findOrOpen);
        ArgumentNullException.ThrowIfNull(delivered);
        ArgumentNullException.ThrowIfNull(keepInStore);
        var session = find(sessionId) ?? await findOrOpen(sessionId).ConfigureAwait(false);
        if (session is not null
            && (session.TryAcceptReply(message, fromSessionId) || session.TryQueueMessage(message, receipt: true)))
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
    private void KeepQueuedReceipt(string sessionId, ChatMessage message) => _ = KeepQueuedReceiptAsync(sessionId, message);

    private async Task KeepQueuedReceiptAsync(string sessionId, ChatMessage message)
    {
        try
        {
            await composition.Sessions.AppendAsync(sessionId, message, null, CancellationToken.None)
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

        if (info is null || info.Status != SessionStatus.Active || info.ParentSessionId is not null)
        {
            return null;
        }

        try
        {
            return composition.Runtimes.Get(info);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- the @ picker's session group

    /// <summary>
    /// The sessions one tab may mention: a root's stored rows are read once from the store the first time its picker is
    /// asked for them, and invalidated whenever the active-session set changes.
    /// </summary>
    private IReadOnlyList<SessionMentionTarget> SessionMentionTargetsFor(SessionWorkspaceViewModel view)
    {
        if (mentionTargets.TryGetValue(view.SessionId, out var stored))
        {
            return stored;
        }

        if (mentionReads.Add(view.SessionId))
        {
            _ = ReadMentionTargetsAsync(view.SessionId, Volatile.Read(ref mentionGeneration));
        }

        return [];
    }

    /// <summary>Reads the other Active main sessions of the same workspace for the <c>@</c> picker.</summary>
    private async Task ReadMentionTargetsAsync(string sessionId, int generation)
    {
        IReadOnlyList<SessionMentionTarget> read = [];
        try
        {
            var self = await BackgroundRead.RunAsync(
                    token => composition.Sessions.GetSessionAsync(sessionId, token),
                    CancellationToken.None)
                .ConfigureAwait(true);
            if (self is not null)
            {
                var active = await BackgroundRead.RunAsync(
                        token => composition.Catalog.QueryAsync(
                            new SessionQuery
                            {
                                Status = SessionStatus.Active,
                                ParentSessionId = string.Empty,
                                WorkspacePath = string.IsNullOrWhiteSpace(self.WorkspacePath) ? null : self.WorkspacePath,
                            },
                            token),
                        CancellationToken.None)
                    .ConfigureAwait(true);
                List<SessionMentionTarget> targets = [];
                foreach (var candidate in active)
                {
                    if (candidate.ParentSessionId is null
                        && !string.Equals(candidate.Id, sessionId, StringComparison.Ordinal)
                        && OccupancyKey.Same(candidate.WorkspacePath, self.WorkspacePath))
                    {
                        targets.Add(new SessionMentionTarget(candidate.Id, candidate.Title));
                    }
                }

                read = targets;
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Session.ZLogWarning($"the sessions of '{sessionId}' not listed for the @ picker: {exception.Message}");
        }
        finally
        {
            mentionReads.Remove(sessionId);
        }

        if (disposed)
        {
            return;
        }

        if (generation != Volatile.Read(ref mentionGeneration))
        {
            // The set changed while this read was in flight: ask again for the live view instead of caching a stale list.
            RefreshSessionMentionsOf(sessionId);
            return;
        }

        mentionTargets[sessionId] = read;
        RefreshSessionMentionsOf(sessionId);
    }

    /// <summary>Refills the <c>@</c> picker of every open main session after a session title or set changed.</summary>
    private void RefreshSessionMentionsOf(string sessionId)
    {
        _ = sessionId;
        if (disposed)
        {
            return;
        }

        foreach (var view in sessions.Values)
        {
            view.RefreshSessionMentions();
        }
    }

    /// <summary>Drops every cached mention list and refills the open pickers; called when a session is created or opened.</summary>
    private void InvalidateMentionTargets()
    {
        if (disposed)
        {
            return;
        }

        Interlocked.Increment(ref mentionGeneration);
        mentionTargets.Clear();
        foreach (var view in sessions.Values)
        {
            view.RefreshSessionMentions();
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
    /// A session was archived or closed: the <c>@</c> picker's lists are stale now (they only offer active sessions).
    /// </summary>
    private void OnMessageTargetClosed(string targetSessionId)
    {
        if (string.IsNullOrEmpty(targetSessionId) || disposed)
        {
            return;
        }

        InvalidateMentionTargets();
    }

}
