using Avalonia.Threading;

namespace Forge.App.Agents;

/// <summary>
/// Keeps a closed tab's runtime alive until the work it started has actually finished, and only then releases it and
/// settles the turn-done announcement held for that session.
/// <para>The runtime's job and live-run counts both drop after the last delivery has scheduled its continuation, and a
/// receipt wake registers its run on a worker thread: a single quiet read is not enough. The check therefore requires the
/// runtime to read quiet again after a full dispatcher pass, and every work-source event re-arms it.</para>
/// </summary>
internal sealed class DeferredRuntimeRelease
{
    private readonly Dictionary<string, (SessionRuntime Runtime, Action Handler)> deferred = new(StringComparer.Ordinal);
    private readonly Func<string, bool> hasOpenView;
    private readonly Action<string> releaseRuntime;
    private readonly Action<string> announceTurnDone;

    /// <param name="hasOpenView">Whether the session has a live view in the shell right now.</param>
    /// <param name="releaseRuntime">Releases the session's runtime after its last work settled.</param>
    /// <param name="announceTurnDone">Delivers the held turn-done announcement with the title recorded at turn end.</param>
    public DeferredRuntimeRelease(
        Func<string, bool> hasOpenView,
        Action<string> releaseRuntime,
        Action<string> announceTurnDone)
    {
        ArgumentNullException.ThrowIfNull(hasOpenView);
        ArgumentNullException.ThrowIfNull(releaseRuntime);
        ArgumentNullException.ThrowIfNull(announceTurnDone);
        this.hasOpenView = hasOpenView;
        this.releaseRuntime = releaseRuntime;
        this.announceTurnDone = announceTurnDone;
    }

    /// <summary>Whether the runtime still has work the shell waits for: background jobs or live agent-tree runs.</summary>
    internal static bool IsWorking(SessionRuntime runtime) =>
        runtime.HasOutstandingBackgroundJobs || runtime.HasLiveSubAgents;

    /// <summary>Starts waiting for the runtime's last job and child run to settle; UI thread.</summary>
    public void Defer(string sessionId, SessionRuntime runtime)
    {
        if (deferred.ContainsKey(sessionId))
        {
            return;
        }

        Action handler = () => Dispatcher.UIThread.Post(() => Check(sessionId, rechecked: false));
        deferred[sessionId] = (runtime, handler);
        runtime.BackgroundJobsChanged += handler;
        runtime.LiveSubAgentsChanged += handler;
        // Close the window between the check above and the subscriptions: the last work may have left already.
        if (!IsWorking(runtime))
        {
            Check(sessionId, rechecked: false);
        }
    }

    /// <summary>Stops waiting for a session (a view reopened, or the session was ended deliberately).</summary>
    public void Clear(string sessionId)
    {
        if (deferred.Remove(sessionId, out var pending))
        {
            pending.Runtime.BackgroundJobsChanged -= pending.Handler;
            pending.Runtime.LiveSubAgentsChanged -= pending.Handler;
        }
    }

    /// <summary>Stops waiting for every session (the window closes).</summary>
    public void ClearAll()
    {
        foreach (var pending in deferred.Values)
        {
            pending.Runtime.BackgroundJobsChanged -= pending.Handler;
            pending.Runtime.LiveSubAgentsChanged -= pending.Handler;
        }

        deferred.Clear();
    }

    /// <summary>One look at a deferred session; UI thread.</summary>
    private void Check(string sessionId, bool rechecked)
    {
        if (!deferred.TryGetValue(sessionId, out var pending))
        {
            return;
        }

        if (hasOpenView(sessionId))
        {
            Clear(sessionId);
            return;
        }

        if (IsWorking(pending.Runtime))
        {
            return;
        }

        if (!rechecked)
        {
            // A receipt delivery that just scheduled its wake or report has not registered its run yet: read again after
            // the dispatcher has turned over once instead of announcing and releasing on the first quiet look.
            Dispatcher.UIThread.Post(() => Check(sessionId, rechecked: true));
            return;
        }

        Clear(sessionId);
        announceTurnDone(sessionId);
        releaseRuntime(sessionId);
    }
}