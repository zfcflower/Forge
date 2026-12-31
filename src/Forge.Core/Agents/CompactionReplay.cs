using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// Answers which completed compaction row the current model and credential can actually replay, matching the rule
/// <see cref="SessionProjection.Replayable"/> applies when a session's history is loaded.
/// </summary>
public static class CompactionReplay
{
    /// <summary>True only for a completed compaction row whose checkpoint replays for the model and credential.</summary>
    public static bool IsReplayable(CompactionRecord record, ModelSettings model, string? credentialId = null) =>
        record.Status == CompactionStatus.Completed
        && SessionProjection.Replayable(record, model, credentialId);

    /// <summary>The newest completed compaction row that replays for the model and credential, or null when none does.</summary>
    public static long? LatestReplayableCompletedSeq(
        IReadOnlyList<CompactionRecord> compactions,
        ModelSettings model,
        string? credentialId = null)
    {
        ArgumentNullException.ThrowIfNull(compactions);
        ArgumentNullException.ThrowIfNull(model);
        long? latest = null;
        for (var index = 0; index < compactions.Count; index++)
        {
            var row = compactions[index];
            if (IsReplayable(row, model, credentialId) && (latest is null || row.Seq > latest.Value))
            {
                latest = row.Seq;
            }
        }

        return latest;
    }
}
