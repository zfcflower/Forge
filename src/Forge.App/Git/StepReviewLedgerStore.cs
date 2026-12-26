using Forge.Core.Tools;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>Keeps the step review ledger in <c>reviews.db</c>; maps Core's records onto the Workspace rows.</summary>
internal sealed class StepReviewLedgerStore(ReviewStore reviews) : IStepReviewStore
{
    public async Task<IReadOnlyList<StepReviewEntry>> LoadAsync(string sessionId, CancellationToken ct)
    {
        var rows = await reviews.GetStepVerdictsAsync(sessionId, ct).ConfigureAwait(false);
        var entries = new List<StepReviewEntry>(rows.Count);
        foreach (var row in rows)
        {
            // Verdict 0 is the placeholder of a row that only carries blocked-approval rounds: it holds no verdict, so a
            // restarted host still has to review the step again.
            StepReviewRecord? record = row.Verdict == (int)ReviewVerdict.Unstructured
                ? null
                : new StepReviewRecord((ReviewVerdict)row.Verdict, row.CommitId, row.At, row.ReviewedShas);
            entries.Add(new StepReviewEntry(row.StepId, record, row.Rounds, row.BlockedRounds));
        }

        return entries;
    }

    public Task SaveAsync(string sessionId, StepReviewEntry entry, CancellationToken ct) =>
        reviews.SaveStepVerdictAsync(
            new StepVerdictRow(
                sessionId,
                entry.StepId,
                entry.Record is { } record ? (int)record.Verdict : (int)ReviewVerdict.Unstructured,
                entry.Record?.CommitId,
                entry.Record?.At ?? DateTimeOffset.UtcNow,
                entry.Rounds,
                entry.Record?.ReviewedShas,
                entry.BlockedRounds),
            ct);

    public Task DeleteAsync(string sessionId, string stepId, CancellationToken ct) =>
        reviews.DeleteStepVerdictAsync(sessionId, stepId, ct);
}
