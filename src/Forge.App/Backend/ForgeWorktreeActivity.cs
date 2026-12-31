using System.Text;
using Forge.Abstractions;

namespace Forge.App.Backend;

/// <summary>
/// Which sessions are running turns in the same worktree right now, and the one line that tells a model so. Two root or
/// user-driven sessions can share one working tree - a child tab opened on the same workspace and its parent are the case
/// that matters - and until now nothing told either of them: one session prepared for forty minutes on files the other had
/// already committed away.
/// <para>
/// It is a process-wide fact because the sessions are: a warning is only useful before the next write, so the dynamic
/// context asks this table rather than a per-session copy. Titles are flattened and cut to one line; a session's own
/// entry never counts.
/// </para>
/// </summary>
internal static class WorktreeActivity
{
    private const int MaxTitleLength = 60;

    private static readonly object Gate = new();

    private static readonly Dictionary<string, Dictionary<string, string>> Active = new(StringComparer.Ordinal);

    // One reminder per session: the notice is worked out once and kept, so later changes in who shares the worktree never
    // append another dynamic-context update (or withdraw the one already sent).
    private static readonly Dictionary<string, string?> Issued = new(StringComparer.Ordinal);

    // Sessions whose stored history has already been checked for a persisted notice in this process.
    private static readonly HashSet<string> Seeded = new(StringComparer.Ordinal);

    /// <summary>Registers one running turn. The same session re-entering replaces its title.</summary>
    public static void Enter(string worktreeKey, string sessionId, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreeKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (Gate)
        {
            if (!Active.TryGetValue(worktreeKey, out var sessions))
            {
                sessions = new Dictionary<string, string>(StringComparer.Ordinal);
                Active[worktreeKey] = sessions;
            }

            sessions[sessionId] = HarnessMarkers.Defuse(OneLine(title));
        }
    }

    /// <summary>Unregisters one finished turn; a key with no session left is dropped.</summary>
    public static void Leave(string worktreeKey, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(worktreeKey))
        {
            return;
        }

        lock (Gate)
        {
            if (Active.TryGetValue(worktreeKey, out var sessions)
                && sessions.Remove(sessionId)
                && sessions.Count == 0)
            {
                Active.Remove(worktreeKey);
            }
        }
    }

    /// <summary>
    /// The dynamic-context line for one session, or null when it shares the worktree with nobody. A session is reminded at
    /// most once: the first notice it produces is kept for the rest of the session, so the persisted system update never
    /// changes again as other sessions come and go.
    /// </summary>
    public static string? Notice(string worktreeKey, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        lock (Gate)
        {
            if (Issued.TryGetValue(sessionId, out var issued))
            {
                return issued;
            }

            if (string.IsNullOrWhiteSpace(worktreeKey))
            {
                return null;
            }

            List<string>? others = null;
            if (Active.TryGetValue(worktreeKey, out var sessions))
            {
                foreach (var (id, title) in sessions)
                {
                    if (!string.Equals(id, sessionId, StringComparison.Ordinal))
                    {
                        (others ??= []).Add(title);
                    }
                }
            }

            if (others is null)
            {
                return null;
            }

            var notice = Compose(others);
            Issued[sessionId] = notice;
            return notice;
        }
    }

    /// <summary>Whether this session's stored history has already been checked for a persisted dynamic-context notice.</summary>
    public static bool IsSeeded(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        lock (Gate)
        {
            return Seeded.Contains(sessionId);
        }
    }

    /// <summary>
    /// Marks the reminder state of a resumed session from its stored history: a session whose history already carries the
    /// dynamic-context update stays reminded across restarts instead of receiving a second notice.
    /// </summary>
    public static void SeedFromHistory(string sessionId, IReadOnlyList<ChatMessage> history)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(history);
        lock (Gate)
        {
            if (!Seeded.Add(sessionId) || Issued.ContainsKey(sessionId))
            {
                return;
            }

            for (var i = history.Count - 1; i >= 0; i--)
            {
                var message = history[i];
                if (message.Role != MessageRole.System)
                {
                    continue;
                }

                if (string.Equals(message.Source, SystemUpdateSources.DynamicContext, StringComparison.Ordinal))
                {
                    Issued[sessionId] = ChatMessage.FlattenText(message);
                    return;
                }

                if (string.Equals(message.Source, SystemUpdateSources.DynamicContextWithdrawn, StringComparison.Ordinal))
                {
                    // An earlier build's withdrawal mutes nothing: the session may still receive its one notice.
                    return;
                }
            }
        }
    }

    /// <summary>Drops the reminder state of a session that was archived, deleted or otherwise closed.</summary>
    public static void Forget(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        lock (Gate)
        {
            Issued.Remove(sessionId);
            Seeded.Remove(sessionId);
        }
    }

    private static string Compose(List<string> others)
    {
        others.Sort(StringComparer.Ordinal);
        // One renderer, one separator: the titles are already flattened to a line by Enter, and the marker's own brackets and
        // separators are never written by hand here.
        var text = new StringBuilder(96);
        if (others.Count == 1)
        {
            text.Append("another session ('").Append(others[0]).Append("')");
        }
        else
        {
            text.Append(others.Count).Append(" other sessions (");
            for (var index = 0; index < others.Count && index < 3; index++)
            {
                if (index > 0)
                {
                    text.Append(HarnessMarkers.FactSeparator);
                }

                text.Append('\'').Append(others[index]).Append('\'');
            }

            if (others.Count > 3)
            {
                text.Append(HarnessMarkers.FactSeparator).Append(others.Count - 3).Append(" more not listed");
            }

            text.Append(')');
        }

        return HarnessMarkers.FactJoin(
            "workspace: " + text.ToString(),
            "is active in this worktree",
            "re-read a file before rewriting it, and do not commit or discard its work");
    }

    private static string OneLine(string title)
    {
        var text = (title ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
        text = text.Trim();
        if (text.Length == 0)
        {
            return "untitled";
        }

        return text.Length <= MaxTitleLength ? text : string.Concat(text.AsSpan(0, MaxTitleLength - 1), "…");
    }
}
