using Forge.App.ViewModels;

namespace Forge.App.Notifications;

/// <summary>
/// Holds a turn-done announcement back until the session has actually finished its work (see
/// <see cref="SessionWorkspaceViewModel.BecameQuiescent"/>): a background job, a sub-agent or a queued next turn that
/// outlives the turn keeps the unread mark, the remote push and the toast waiting, and they are raised once, when the
/// session is quiet - unless the user is facing that session's transcript by then.
/// <para>Wired to a view through <see cref="Attach"/> in the same order the shell hooks the view: the turn-completed
/// handler records the pending announcement (or drops it for a failed turn) before the shell's own turn-end
/// work runs, so the shell can still see what is held when it releases a closed tab.</para>
/// </summary>
internal sealed class TurnDoneNotifier
{
    private readonly Dictionary<string, string> pending = new(StringComparer.Ordinal);
    private readonly Func<SessionWorkspaceViewModel, bool> isOnScreen;
    private readonly Action<string, string, SessionWorkspaceViewModel?> announce;

    /// <param name="isOnScreen">Whether the user is facing a session's transcript right now: it shows and the app is in front.</param>
    /// <param name="announce">
    /// Raises the announcement for a session id and the title recorded when its turn ended; the live view is null when the
    /// entry outlived a closed tab whose runtime kept running for its last work.
    /// </param>
    public TurnDoneNotifier(
        Func<SessionWorkspaceViewModel, bool> isOnScreen,
        Action<string, string, SessionWorkspaceViewModel?> announce)
    {
        ArgumentNullException.ThrowIfNull(isOnScreen);
        ArgumentNullException.ThrowIfNull(announce);
        this.isOnScreen = isOnScreen;
        this.announce = announce;
    }

    /// <summary>Starts following a view's turn ends and quiescence.</summary>
    public void Attach(SessionWorkspaceViewModel session)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.TurnCompleted += OnTurnCompleted;
        session.BecameQuiescent += OnBecameQuiescent;
    }

    /// <summary>Stops following a view; a held entry stays until cleared or announced by its runtime's deferred release.</summary>
    public void Detach(SessionWorkspaceViewModel session)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.TurnCompleted -= OnTurnCompleted;
        session.BecameQuiescent -= OnBecameQuiescent;
    }

    /// <summary>Whether an announcement is held for <paramref name="sessionId"/> (tests and deferred-release checks).</summary>
    internal bool HasPending(string sessionId) => pending.ContainsKey(sessionId);

    /// <summary>
    /// The view was rebuilt over a pending session (a closed tab's runtime kept working): announce it here if the session
    /// is already quiet, otherwise the new view's quiescence edge announces it later.
    /// </summary>
    public void Flush(SessionWorkspaceViewModel session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsQuiescent || !pending.ContainsKey(session.SessionId))
        {
            return;
        }

        Deliver(session.SessionId, session);
    }

    /// <summary>
    /// The runtime of a closed tab finished its last work: announce the held entry with the title recorded at turn end.
    /// </summary>
    public void AnnouncePending(string sessionId)
    {
        if (pending.Remove(sessionId, out var title))
        {
            announce(sessionId, title, null);
        }
    }

    /// <summary>Drops a held entry deliberately (the view is retired/archived or the window closes).</summary>
    public void Clear(string sessionId) => pending.Remove(sessionId);

    /// <summary>Drops every held entry (the window closes).</summary>
    public void ClearAll() => pending.Clear();

    private void OnTurnCompleted(SessionWorkspaceViewModel session)
    {
        if (session.LastTurnFailed)
        {
            pending.Remove(session.SessionId);
            return;
        }

        // Recorded, not decided: which way the announcement goes is the quietness edge's to say, since a job or child
        // that outlives the turn can still end it in front of the user or off screen.
        pending[session.SessionId] = session.Title;
    }

    private void OnBecameQuiescent(SessionWorkspaceViewModel session)
    {
        if (pending.ContainsKey(session.SessionId))
        {
            Deliver(session.SessionId, session);
        }
    }

    /// <summary>Announces the held entry unless the user is facing the session; a facing viewer consumes it silently.</summary>
    private void Deliver(string sessionId, SessionWorkspaceViewModel? session)
    {
        if (session is not null && (session.LastTurnFailed || isOnScreen(session)))
        {
            pending.Remove(sessionId);
            return;
        }

        if (pending.Remove(sessionId, out var title))
        {
            announce(sessionId, title, session);
        }
    }
}