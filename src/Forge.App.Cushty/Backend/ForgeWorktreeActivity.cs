using System.Text;
using Forge.Abstractions;

namespace Forge.App.Cushty.Backend;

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
    /// The dynamic-context line for one session, or null when it shares the worktree with nobody. Read once per model request,
    /// so a change is recorded as a system update at the moment the model is about to act.
    /// </summary>
    public static string? Notice(string worktreeKey, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(worktreeKey))
        {
            return null;
        }

        List<string>? others = null;
        lock (Gate)
        {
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
        }

        if (others is null)
        {
            return null;
        }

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
