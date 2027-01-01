using Forge.App.Backend;
using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private void OnBackendSessionLiveWorkSettled(string sessionId) =>
        EnqueueUiUpdate(() =>
        {
            SignalSessionIdle(sessionId);
            TryAnnouncePendingTurnDone(sessionId);
            // The session reads idle again: a receipt the window could not take while it read busy belongs in the
            // session now, not left in the sender's durable outbox waiting for an event that already happened.
            FlushPendingSessionMessages(sessionId);
            // A session that just stopped being live may now be evicted: a background turn that ran past the UI cache
            // limit used to stay rooted until the user happened to switch sessions.
            EvictExcessSessionUiStates();
        });

    /// <summary>
    /// The backend says a session's live work may have started or ended: redraw the tree's running mark from that, so it
    /// does not depend on which window event happens to repaint next.
    /// </summary>
    private void OnBackendSessionLiveWorkChanged(string sessionId) =>
        EnqueueUiUpdate(() =>
        {
            if (_backend is null || string.IsNullOrEmpty(sessionId))
            {
                return;
            }

            RefreshLiveSidebarTree();
            Invalidate();
        });

    private int _resourceRefreshQueued;

    private void OnBackendResourceStateChanged()
    {
        if (Interlocked.Exchange(ref _resourceRefreshQueued, 1) == 1)
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            Interlocked.Exchange(ref _resourceRefreshQueued, 0);
            if (_backend is null)
            {
                return;
            }

            if (_isResourceInspectorOpen)
            {
                RefreshResourceSnapshot(GetComposerWorkingDirectory());
            }
            else if (_resourceSnapshot is not null)
            {
                _resourceSnapshot = _resourceSnapshot with { HasMcpFailure = _backend.HasMcpFailure };
            }

            Invalidate();
        });
    }

    /// <summary>
    /// Applies an external housekeeping archive in the window: closes tabs and cached UI state of the archived sessions
    /// and re-reads the sidebar snapshot so they leave the tree.
    /// </summary>
    private void OnBackendSessionsArchived(IReadOnlyList<string> sessionIds)
    {
        EnqueueUiUpdate(() =>
        {
            if (sessionIds.Count == 0)
            {
                return;
            }

            var archived = new HashSet<string>(sessionIds, StringComparer.Ordinal);
            for (var i = 0; i < sessionIds.Count; i++)
            {
                CloseTerminalTabsForSession(sessionIds[i]);
            }

            CloseConversationTabsForSessions(archived);
            for (var i = 0; i < sessionIds.Count; i++)
            {
                DropSessionUi(sessionIds[i]);
            }

            if (_activeLiveSession is { } active && archived.Contains(active.Id))
            {
                ResetActiveSessionUi();
            }

            var preferred = _activeLiveSession?.Id;
            ReloadLiveSidebarAsync(preferred, openPreferred: false, null);
        });
    }

    private void DropSessionUi(string sessionId)
    {
        _pendingAutomationOrigins.Remove(sessionId);
        _turnDone.Drop(sessionId);
        _sidebarAgentStates.Remove(sessionId);
        _sessionUiStateOrder.Remove(sessionId);
        if (_sessionUiStates.Remove(sessionId, out var state))
        {
            TrimTranscriptItemsForCache(state.Items);
        }

        RemoveCachedComposerSessionState(sessionId);
        ResolveQueuedInteractionsForDroppedSession(sessionId);
        _backend?.MarkSessionClosedInUi(sessionId);
    }

    private void ResetActiveSessionUi()
    {
        CancelComposerAuxiliaryActivities();
        TrimTranscriptItemsForCache(_transcriptItems);
        ClearLiveSessionTranscriptState();
        _transcriptItems.Clear();
        _transcriptRows.Reset(0);
        _pendingRevert = null;
        _contextMenuRowIndex = -1;
        DisposeCurrentComposerResources();
        ClearComposerQueueWithWithdrawals();
        ResetComposerGlobalsToEmpty();
        _composerDraftSessionId = string.Empty;
        _composerHydratedSessionId = null;
        _composerStateSessionId = null;
        _composerRedirectPrompt = null;
        _activeLiveSession = null;
        _activeLiveSessionReadOnly = false;
        _runningLiveSessionId = null;
        RefreshAutomationBannerState();
    }

    /// <summary>
    /// Applies a background-generated session title to the open sidebar list, the active session and its tab, then
    /// re-reads the sidebar snapshot so the tree reflects the stored title.
    /// </summary>
    private void OnBackendSessionTitled(string sessionId, string title)
    {
        EnqueueUiUpdate(() =>
        {
            var changed = false;
            for (var i = 0; i < _liveSessions.Count; i++)
            {
                if (string.Equals(_liveSessions[i].Id, sessionId, StringComparison.Ordinal))
                {
                    _liveSessions[i] = _liveSessions[i] with { Title = title };
                    changed = true;
                }
            }

            if (_activeLiveSession is { } active && string.Equals(active.Id, sessionId, StringComparison.Ordinal))
            {
                _activeLiveSession = active with { Title = title };
                changed = true;
            }

            for (var i = 0; i < _tabs.Count; i++)
            {
                var tab = _tabs[i];
                if (tab.Kind == WorkbenchTabKind.Conversation && string.Equals(tab.SessionId, sessionId, StringComparison.Ordinal))
                {
                    tab.Title = title;
                    changed = true;
                }
            }

            if (changed)
            {
                ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
            }
        });
    }
}
