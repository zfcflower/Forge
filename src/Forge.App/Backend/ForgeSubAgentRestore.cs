using Forge.Abstractions;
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
    /// A live run wins, because its ending has not been written yet. Otherwise the child's stored state row is authoritative
    /// about whether a run was left unfinished: <c>FinishedAt</c> is null while a run is in flight, so a finished row lets the
    /// last turn's record speak regardless of messages appended after that turn (synthetic notices, leftover follow-ups),
    /// while an unfinished row means the process died under the run. A finished row without a turn record leaves the outcome
    /// unknown, never interrupted. A child without a state row (records written before that row existed) falls back to the
    /// message-tail comparison: messages after the last recorded turn mean that turn never recorded an ending.
    /// </summary>
    public static SubAgentRestoreState Decide(bool live, SubAgentState? state, TurnMetric? lastTurn, long lastSeq)
    {
        if (live)
        {
            return SubAgentRestoreState.Running;
        }

        if (state is not null)
        {
            if (state.FinishedAt is null)
            {
                return lastTurn is not null || lastSeq > 0 ? SubAgentRestoreState.Interrupted : SubAgentRestoreState.Unknown;
            }

            // The state row says the run ended; without a turn record the outcome is unknown, never interrupted.
            return lastTurn is null ? SubAgentRestoreState.Unknown : StatusOf(lastTurn);
        }

        if (lastTurn is null)
        {
            return lastSeq > 0 ? SubAgentRestoreState.Interrupted : SubAgentRestoreState.Unknown;
        }

        if (lastTurn.LastSeq is { } recorded && lastSeq > recorded)
        {
            return SubAgentRestoreState.Interrupted;
        }

        return StatusOf(lastTurn);
    }

    private static SubAgentRestoreState StatusOf(TurnMetric lastTurn) => lastTurn.Status switch
    {
        TurnMetricStatus.Completed or TurnMetricStatus.Limit => SubAgentRestoreState.Completed,
        TurnMetricStatus.Stopped => SubAgentRestoreState.Stopped,
        TurnMetricStatus.Failed => SubAgentRestoreState.Failed,
        _ => SubAgentRestoreState.Failed,
    };
}
