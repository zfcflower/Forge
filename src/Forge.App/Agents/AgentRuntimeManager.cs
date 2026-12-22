using Forge.Abstractions;

namespace Forge.App.Agents;

/// <summary>
/// Owns one <see cref="SessionRuntime"/> per open main session, so several main sessions run concurrently, each with its
/// own host, root agent and cancellation source. Runtimes are created on demand and released when the tab closes; the
/// app tears down whatever is left in reverse creation order.
/// </summary>
internal sealed class AgentRuntimeManager : IDisposable
{
    private readonly Dictionary<string, SessionRuntime> runtimes = new(StringComparer.Ordinal);
    private readonly Lock gate = new();
    private readonly AgentRuntimeServices services;
    private bool disposed;

    public AgentRuntimeManager(AgentRuntimeServices services) => this.services = services;

    public SessionRuntime Get(SessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);

        // A child session never owns a runtime: an agent session runs one Depth 1 instance inside its root's host, and a
        // runtime of its own would hand it a root agent - the Depth 0 tool surface (extension tools included), its own turn
        // gate and its own approval handler. A demoted root must therefore lose its runtime, not keep it under the new role.
        if (session.ParentSessionId is not null)
        {
            throw new InvalidOperationException(
                $"Session {session.Id} is an agent session of {session.ParentSessionId}: its turns run on its root's runtime.");
        }

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (runtimes.TryGetValue(session.Id, out var existing))
            {
                return existing;
            }

            var runtime = new SessionRuntime(services, session);
            runtimes[session.Id] = runtime;
            return runtime;
        }
    }

    /// <summary>Drops the runtime of a closed tab; a closed tab stops nothing that runs in the background, so this is only
    /// called when the session is archived or the app exits.</summary>
    public void Release(string sessionId)
    {
        SessionRuntime? runtime;
        lock (gate)
        {
            if (!runtimes.Remove(sessionId, out runtime))
            {
                return;
            }
        }

        runtime.Dispose();
    }

    /// <summary>Re-applies the sub-agent cap to every live runtime; called when the setting changes.</summary>
    public void RefreshSubAgentLimits()
    {
        SessionRuntime[] all;
        lock (gate)
        {
            all = [.. runtimes.Values];
        }

        foreach (var runtime in all)
        {
            runtime.RefreshSubAgentLimits();
        }
    }

    /// <summary>Re-applies the agent-review switch to every live runtime: idle hosts update now, streaming turns defer until the next turn.</summary>
    public void RefreshAgentReview()
    {
        SessionRuntime[] all;
        lock (gate)
        {
            all = [.. runtimes.Values];
        }

        foreach (var runtime in all)
        {
            runtime.RefreshAgentReview();
        }
    }

    /// <summary>
    /// Re-applies the settings page's agent models and thinking steps to every live runtime's host, so the next spawn or review
    /// of an open session uses the saved value without a host rebuild; a runtime whose host is not built yet reads it on build.
    /// </summary>
    public void RefreshAgentModels()
    {
        SessionRuntime[] all;
        lock (gate)
        {
            all = [.. runtimes.Values];
        }

        foreach (var runtime in all)
        {
            runtime.RefreshAgentModels();
        }
    }

    public void Dispose()
    {
        SessionRuntime[] all;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            all = [.. runtimes.Values];
            runtimes.Clear();
        }

        foreach (var runtime in all)
        {
            runtime.Dispose();
        }
    }
}
