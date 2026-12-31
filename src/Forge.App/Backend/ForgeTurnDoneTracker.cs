namespace Forge.App.Backend;

/// <summary>
/// Holds a completed turn's announcement until the session has no live work left, then delivers it once unless the user
/// is facing that session by then. A session the active tab already shows is left without an unread mark: the user is
/// looking at the turn where it lands. The title is captured when the turn ends, so a later background rename cannot
/// change what the announcement says. UI-thread only.
/// </summary>
internal sealed class ForgeTurnDoneTracker
{
    private readonly Dictionary<string, string> _pending = new(StringComparer.Ordinal);
    private readonly Func<string, bool> _hasLiveWork;
    private readonly Func<string, bool> _isOnActiveTab;
    private readonly Func<string, bool> _isFacing;
    private readonly Action<string> _markUnread;
    private readonly Action<string, string> _announce;

    public ForgeTurnDoneTracker(
        Func<string, bool> hasLiveWork,
        Func<string, bool> isOnActiveTab,
        Func<string, bool> isFacing,
        Action<string> markUnread,
        Action<string, string> announce)
    {
        ArgumentNullException.ThrowIfNull(hasLiveWork);
        ArgumentNullException.ThrowIfNull(isOnActiveTab);
        ArgumentNullException.ThrowIfNull(isFacing);
        ArgumentNullException.ThrowIfNull(markUnread);
        ArgumentNullException.ThrowIfNull(announce);
        _hasLiveWork = hasLiveWork;
        _isOnActiveTab = isOnActiveTab;
        _isFacing = isFacing;
        _markUnread = markUnread;
        _announce = announce;
    }

    public bool HasPending(string sessionId) => _pending.ContainsKey(sessionId);

    public void RecordTurnEnded(string sessionId, string title)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        _pending[sessionId] = title ?? string.Empty;
    }

    public void Drop(string sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            _pending.Remove(sessionId);
        }
    }

    public void ClearAll() => _pending.Clear();

    public void TryAnnounce(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) || !_pending.TryGetValue(sessionId, out var title))
        {
            return;
        }

        if (_hasLiveWork(sessionId))
        {
            return;
        }

        _pending.Remove(sessionId);
        if (!_isOnActiveTab(sessionId))
        {
            _markUnread(sessionId);
        }

        if (_isFacing(sessionId))
        {
            return;
        }

        _announce(sessionId, title);
    }
}
