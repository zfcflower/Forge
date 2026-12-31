using Forge.Core.Storage;

namespace Forge.App.Backend;

/// <summary>
/// What the window may say about a sub-agent whose row is rebuilt from storage: an answer of facts, never a guess from the
/// child's message tail - a run still in flight ends its stored history with a tool call, which says nothing about how it
/// ends, and a run cut off with the process wrote no ending at all.
/// </summary>
public enum SubAgentRestoreState
{
    /// <summary>The store holds nothing to decide from: no turn record and no message for this child.</summary>
    Unknown,

    /// <summary>A run of this child is executing, queued for a slot, or still owes its report to this process.</summary>
    Running,

    /// <summary>The child's last recorded turn ended normally.</summary>
    Completed,

    /// <summary>The child's last recorded turn was stopped.</summary>
    Stopped,

    /// <summary>The child's last recorded turn failed.</summary>
    Failed,

    /// <summary>The child was in the middle of a turn that recorded no ending: the process went away under it.</summary>
    Interrupted,
}

/// <summary>
/// What the window may say about a sub-agent rebuilt from storage, with the scheduler's agent id of its live run when it
/// has one: that id is what the child's own finish and delta events name, so a restored running row must carry it.
/// </summary>
public readonly record struct SubAgentRestore(SubAgentRestoreState State, string? LiveAgentId);

/// <summary>
/// The one rule deciding <see cref="SubAgentRestoreState"/> from what is actually known: the scheduler's live runs and the
/// child session's own stored turn records.
/// </summary>
internal static class ForgeSubAgentRestore
{
    /// <summary>
    /// A live run wins, because its ending has not been written yet. Otherwise the last turn's stored record speaks, but only
    /// while it covers the child's last message: messages written after that record belong to a later turn that never recorded
    /// an ending, which is an interrupted run and not a verdict. A record from before <c>LastSeq</c> existed cannot be placed
    /// against the message tail and is taken as it stands.
    /// </summary>
    public static SubAgentRestoreState Decide(bool live, TurnMetric? lastTurn, long lastSeq)
    {
        if (live)
        {
            return SubAgentRestoreState.Running;
        }

        if (lastTurn is null)
        {
            return lastSeq > 0 ? SubAgentRestoreState.Interrupted : SubAgentRestoreState.Unknown;
        }

        if (lastTurn.LastSeq is { } recorded && lastSeq > recorded)
        {
            return SubAgentRestoreState.Interrupted;
        }

        return lastTurn.Status switch
        {
            TurnMetricStatus.Completed or TurnMetricStatus.Limit => SubAgentRestoreState.Completed,
            TurnMetricStatus.Stopped => SubAgentRestoreState.Stopped,
            TurnMetricStatus.Failed => SubAgentRestoreState.Failed,
            _ => SubAgentRestoreState.Failed,
        };
    }
}
