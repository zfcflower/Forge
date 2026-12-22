using System.Collections.Concurrent;
using System.Globalization;
using Forge.Abstractions;
using Forge.Logging;

namespace Forge.Core.Tools;

/// <summary>
/// One step's last review verdict, kept per host and persisted through <see cref="IStepReviewStore"/>; the plan panel shows it
/// read-only beside the step.
/// </summary>
public sealed record StepReviewRecord(
    ReviewVerdict Verdict,
    string? CommitId,
    DateTimeOffset At,
    IReadOnlyList<string>? ReviewedShas = null)
{
    public bool Equals(StepReviewRecord? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return Verdict == other.Verdict
            && string.Equals(CommitId, other.CommitId, StringComparison.Ordinal)
            && At == other.At
            && (ReviewedShas is null && other.ReviewedShas is null
                || ReviewedShas is not null
                    && other.ReviewedShas is not null
                    && ReviewedShas.SequenceEqual(other.ReviewedShas, StringComparer.Ordinal));
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Verdict);
        hash.Add(CommitId, StringComparer.Ordinal);
        hash.Add(At);
        if (ReviewedShas is not null)
        {
            hash.Add(ReviewedShas.Count);
            foreach (var sha in ReviewedShas)
            {
                hash.Add(sha, StringComparer.Ordinal);
            }
        }

        return hash.ToHashCode();
    }
}

/// <summary>One persisted ledger entry: a step's last verdict and its count of non-approving rounds.</summary>
public sealed record StepReviewEntry(string StepId, StepReviewRecord Record, int Rounds);

/// <summary>One review that is running and has not reported yet.</summary>
public sealed record StepReviewPending();

/// <summary>
/// Where a <see cref="StepReviewLedger"/> keeps its entries across host restarts. Implementations may throw; the ledger
/// treats a failed load as "no entries" (the safe side: the step is reviewed again) and a failed write as lost.
/// </summary>
public interface IStepReviewStore
{
    /// <summary>Every entry of one session.</summary>
    Task<IReadOnlyList<StepReviewEntry>> LoadAsync(string sessionId, CancellationToken ct);

    /// <summary>Inserts or replaces one step's entry.</summary>
    Task SaveAsync(string sessionId, StepReviewEntry entry, CancellationToken ct);

    /// <summary>Removes one step's entry; a missing one is not an error.</summary>
    Task DeleteAsync(string sessionId, string stepId, CancellationToken ct);
}

/// <summary>
/// The review verdicts of one host, keyed by session and step. The review pipeline starts a review in the background, marks it
/// <see cref="MarkReviewPending"/> while it runs, records its verdict when it ends, and a step that leaves done forgets its
/// entry, so its fix has to be reviewed again. Memory is the authority while the host runs. With a <see cref="IStepReviewStore"/>
/// every change is also written behind, in order, and <see cref="EnsureLoadedAsync"/> brings a session's stored entries in
/// before they are read, so a restarted host keeps its verdicts; without one a restart knows none and every step is reviewed
/// once more, which is the safe side. Reviews in flight are memory only - a run does not outlive the process that drives it.
/// Thread-safe.
/// </summary>
public sealed class StepReviewLedger
{
    /// <summary>
    /// Rounds value for a step whose automatic fix loop has stopped (auto-fix off or the round limit was exceeded): no
    /// further automatic re-review is owed until a later approval clears the entry.
    /// </summary>
    public const int TerminalRounds = -1;

    private readonly ConcurrentDictionary<(string SessionId, string StepId), StepReviewRecord> records = new();
    private readonly ConcurrentDictionary<(string SessionId, string StepId), int> rounds = new();
    private readonly ConcurrentDictionary<(string SessionId, string StepId, string Token), StepReviewPending> pending = new();

    /// <summary>The verdict each step's one automatic re-review was already spent on (<see cref="TryClaimAutoRereview"/>).</summary>
    private readonly ConcurrentDictionary<(string SessionId, string StepId), string> autoRereviewed = new();
    private readonly IStepReviewStore? store;
    private readonly Dictionary<string, Task> loads = new(StringComparer.Ordinal);
    private readonly HashSet<(string SessionId, string StepId)> touched = [];
    private readonly object chainLock = new();
    private Task chain = Task.CompletedTask;

    /// <param name="store">Persists the entries; null keeps them in memory only.</param>
    public StepReviewLedger(IStepReviewStore? store = null)
    {
        this.store = store;
    }

    /// <summary>
    /// Raised with the session id whenever a step's in-flight review mark is set or cleared, so the plan UI can show or drop
    /// its "Checking…" state without polling. A throwing subscriber is logged and never breaks the review.
    /// </summary>
    public event Action<string>? ReviewingChanged;

    /// <summary>Completes when every write and load queued so far has finished (tests, shutdown).</summary>
    public Task FlushAsync()
    {
        lock (chainLock)
        {
            return chain;
        }
    }

    /// <summary>
    /// Brings the stored entries of <paramref name="sessionId"/> into memory once. A step recorded or forgotten in this host
    /// is never overwritten by its stored row (the host's own change is newer), and the load runs behind every write already
    /// queued, so it cannot read a row that is about to be deleted. A failing store leaves the session without stored entries
    /// and is retried by the next call. Waiting can be cancelled; the load itself still completes.
    /// </summary>
    public async Task EnsureLoadedAsync(string sessionId, CancellationToken ct)
    {
        if (store is null || !IsUsable(sessionId))
        {
            return;
        }

        Task load;
        lock (chainLock)
        {
            if (!loads.TryGetValue(sessionId, out var existing))
            {
                var created = EnqueueLocked(() => LoadAsync(sessionId));
                loads[sessionId] = created;
                existing = created;
            }

            load = existing;
        }

        await load.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task LoadAsync(string sessionId)
    {
        IReadOnlyList<StepReviewEntry> entries;
        try
        {
            entries = await store!.LoadAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The store is unreachable: treat the session as having no stored entries now, and try again on the next call.
            lock (chainLock)
            {
                loads.Remove(sessionId);
            }

            return;
        }

        lock (chainLock)
        {
            foreach (var entry in entries)
            {
                var key = (sessionId, entry.StepId);
                if (touched.Contains(key))
                {
                    continue;
                }

                records[key] = entry.Record;
                if (entry.Rounds != 0)
                {
                    rounds[key] = entry.Rounds;
                }
            }
        }
    }

    private Task EnqueueLocked(Func<Task> work)
    {
        chain = chain.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        return chain;
    }

    private void PersistLocked(string sessionId, string stepId, StepReviewEntry? entry)
    {
        touched.Add((sessionId, stepId));
        if (store is null)
        {
            return;
        }

        EnqueueLocked(async () =>
        {
            try
            {
                if (entry is null)
                {
                    await store.DeleteAsync(sessionId, stepId, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await store.SaveAsync(sessionId, entry, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // A lost write only means the step is reviewed again after a restart.
            }
        });
    }

    /// <summary>
    /// Stores the verdict of a finished step review. A blank session or step id is ignored (such a call cannot be matched to
    /// a step later), and so is a blank commit id, which stays <c>null</c>.
    /// </summary>
    public void Record(
        string sessionId,
        string stepId,
        ReviewVerdict verdict,
        string? commitId,
        IReadOnlyList<string>? reviewedShas = null)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId))
        {
            return;
        }

        var normalizedCommit = string.IsNullOrWhiteSpace(commitId) ? null : commitId.Trim();

        // The memory change and the queued write happen under one lock, so the database sees the same order as memory.
        lock (chainLock)
        {
            records.TryGetValue((sessionId, stepId), out var previous);
            var mergedShas = MergeReviewedShas(previous?.ReviewedShas, reviewedShas, normalizedCommit);
            var record = new StepReviewRecord(
                verdict,
                normalizedCommit,
                DateTimeOffset.UtcNow,
                mergedShas);
            records[(sessionId, stepId)] = record;
            int count;
            if (verdict == ReviewVerdict.Approve)
            {
                rounds.TryRemove((sessionId, stepId), out _);
                count = 0;
            }
            else if (rounds.TryGetValue((sessionId, stepId), out var existing) && existing == TerminalRounds)
            {
                // Auto-fix was already stopped for this verdict history; a later manual review must not silently reopen
                // the automatic loop. Only an approval clears the terminal state.
                count = TerminalRounds;
            }
            else
            {
                count = rounds.AddOrUpdate((sessionId, stepId), 1, static (_, existing) => existing + 1);
            }

            PersistLocked(sessionId, stepId, new StepReviewEntry(stepId, record, count));
        }
    }

    /// <summary>
    /// Permanently ends the automatic fix loop of a step for its current verdict history (auto-fix off or the round limit
    /// exceeded); the marker is persisted and survives a later manual review, while an approval clears it.
    /// </summary>
    public void MarkTerminal(string sessionId, string stepId)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId))
        {
            return;
        }

        lock (chainLock)
        {
            if (!records.TryGetValue((sessionId, stepId), out var record))
            {
                return;
            }

            rounds[(sessionId, stepId)] = TerminalRounds;
            PersistLocked(sessionId, stepId, new StepReviewEntry(stepId, record, TerminalRounds));
        }
    }

    /// <summary>
    /// Returns the commit SHAs belonging to <paramref name="step"/> that have not yet been recorded in this step's
    /// <see cref="StepReviewRecord.ReviewedShas"/> watermark.
    /// </summary>
    public IReadOnlyList<string> UnreviewedShas(string sessionId, TodoItem step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var all = step.AllCommitIds();
        if (all.Count == 0)
        {
            return [];
        }

        var record = Find(sessionId, step.Id);
        if (record is null)
        {
            return all;
        }

        var reviewed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (record.ReviewedShas is { Count: > 0 })
        {
            for (var index = 0; index < record.ReviewedShas.Count; index++)
            {
                reviewed.Add(record.ReviewedShas[index]);
            }
        }
        else if (!string.IsNullOrWhiteSpace(record.CommitId))
        {
            reviewed.Add(record.CommitId);
        }

        var unreviewed = new List<string>(all.Count);
        for (var index = 0; index < all.Count; index++)
        {
            if (!reviewed.Contains(all[index]))
            {
                unreviewed.Add(all[index]);
            }
        }

        return unreviewed;
    }

    private static IReadOnlyList<string>? MergeReviewedShas(
        IReadOnlyList<string>? existing,
        IReadOnlyList<string>? added,
        string? commitId)
    {
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static void AddIfNew(List<string> target, HashSet<string> seenSet, string? sha)
        {
            if (!string.IsNullOrWhiteSpace(sha))
            {
                var trimmed = sha.Trim();
                if (seenSet.Add(trimmed))
                {
                    target.Add(trimmed);
                }
            }
        }

        if (existing is not null)
        {
            for (var index = 0; index < existing.Count; index++)
            {
                AddIfNew(merged, seen, existing[index]);
            }
        }

        if (added is not null)
        {
            for (var index = 0; index < added.Count; index++)
            {
                AddIfNew(merged, seen, added[index]);
            }
        }

        AddIfNew(merged, seen, commitId);
        return merged.Count == 0 ? null : merged;
    }

    /// <summary>
    /// How many finished non-approving reviews that step has had since it was last approved or forgotten; the auto-fix loop
    /// compares it with <see cref="ReviewFixPolicy.MaxRounds"/>. Call after <see cref="Record"/>. Returns
    /// <see cref="TerminalRounds"/> after auto-fix stopped for this verdict history.
    /// </summary>
    public int Rounds(string sessionId, string stepId) =>
        IsUsable(sessionId) && IsUsable(stepId) && rounds.TryGetValue((sessionId, stepId), out var count) ? count : 0;

    /// <summary>
    /// Notes that a review of that step is running, under the token its report will bring back. A blank session, step or token
    /// is ignored.
    /// </summary>
    public void MarkReviewPending(string sessionId, string stepId, string token)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId) || !IsUsable(token))
        {
            return;
        }

        pending[(sessionId, stepId, token)] = new StepReviewPending();
        OnReviewingChanged(sessionId);
    }

    /// <summary>Drops one running review's mark, whether it reported, failed or was stopped; unknown tokens are not an error.</summary>
    public void ClearReviewPending(string sessionId, string stepId, string token)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId) || !IsUsable(token))
        {
            return;
        }

        if (pending.TryRemove((sessionId, stepId, token), out _))
        {
            OnReviewingChanged(sessionId);
        }
    }

    /// <summary>
    /// Atomically reserves the pending review slot for <paramref name="sessionId"/> / <paramref name="stepId"/> before any
    /// async git work runs, preventing concurrent reviews of the same step from passing a racy check-then-act window.
    /// Returns false when another review of that step is already pending.
    /// </summary>
    public bool TryReserveReviewPending(string sessionId, string stepId, string token)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId) || !IsUsable(token))
        {
            return false;
        }

        lock (chainLock)
        {
            foreach (var key in pending.Keys)
            {
                if (string.Equals(key.SessionId, sessionId, StringComparison.Ordinal)
                    && string.Equals(key.StepId, stepId, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            pending[(sessionId, stepId, token)] = new StepReviewPending();
        }

        OnReviewingChanged(sessionId);
        return true;
    }

    /// <summary>
    /// The mark-drop a finished review uses: it removes the mark and says whether it was still there. A review whose mark is
    /// gone has lost the right to record its verdict - the step was forgotten (it left done, was reopened or removed) while the
    /// review was still reading, and the work has to be reviewed again. Without this a late report puts an approve back under a
    /// verdict the step no longer owns.
    /// </summary>
    public bool TryCompleteReview(string sessionId, string stepId, string token)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId) || !IsUsable(token))
        {
            return false;
        }

        var removed = pending.TryRemove((sessionId, stepId, token), out _);
        if (removed)
        {
            OnReviewingChanged(sessionId);
        }

        return removed;
    }

    /// <summary>Every step of <paramref name="sessionId"/> that currently has a review in flight (including one waiting on the plan gate).</summary>
    public IReadOnlyList<string> ReviewingStepIds(string sessionId)
    {
        if (!IsUsable(sessionId))
        {
            return [];
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in pending.Keys)
        {
            if (string.Equals(key.SessionId, sessionId, StringComparison.Ordinal))
            {
                ids.Add(key.StepId);
            }
        }

        var result = ids.ToArray();
        Array.Sort(result, StringComparer.Ordinal);
        return result;
    }

    /// <summary>
    /// Whether any review of that step is still running. More than one is possible when a caller ignored the answer and started
    /// a second review of the same step.
    /// </summary>
    public bool TryGetReviewPending(string sessionId, string stepId, out StepReviewPending running)
    {
        running = new StepReviewPending();
        if (!IsUsable(sessionId) || !IsUsable(stepId))
        {
            return false;
        }

        foreach (var (key, value) in pending)
        {
            if (string.Equals(key.SessionId, sessionId, StringComparison.Ordinal) && string.Equals(key.StepId, stepId, StringComparison.Ordinal))
            {
                running = value;
                return true;
            }
        }

        return false;
    }

    /// <summary>Drops the verdict of one step, so it needs another review before it can be done again.</summary>
    public void Forget(string sessionId, string stepId)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId))
        {
            return;
        }

        var clearedPending = false;
        lock (chainLock)
        {
            records.TryRemove((sessionId, stepId), out _);
            rounds.TryRemove((sessionId, stepId), out _);
            foreach (var key in pending.Keys)
            {
                // A running review of a step that was forgotten reports into nothing: its verdict is not that step's business
                // any more, and the mark would otherwise refuse the step's next completion forever.
                if (string.Equals(key.SessionId, sessionId, StringComparison.Ordinal) && string.Equals(key.StepId, stepId, StringComparison.Ordinal))
                {
                    clearedPending |= pending.TryRemove(key, out _);
                }
            }

            PersistLocked(sessionId, stepId, null);
        }

        if (clearedPending)
        {
            OnReviewingChanged(sessionId);
        }
    }

    /// <summary>
    /// Claims the one automatic re-review the last recorded verdict of that step is worth: true the first time for that verdict
    /// and false after, so a step whose fix is committed twice is re-reviewed once. A verdict is identified by the commit it was
    /// recorded against plus the moment it was recorded, which is what tells one request-changes round from the next.
    /// <para>Only a delivered, non-terminal fix round earns a re-review (<see cref="Rounds"/> is positive). The limit is read
    /// when the verdict grants the round, so lowering it later never strands a fix already asked for, while a terminal mark
    /// stays terminal when the limit is raised; an approval and a step with no rounds claim nothing.</para>
    /// <para>In memory only: a restart forgets the claim, and the cost of that is one extra review rather than a loop.</para>
    /// </summary>
    public bool TryClaimAutoRereview(string sessionId, string stepId)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId))
        {
            return false;
        }

        lock (chainLock)
        {
            if (!records.TryGetValue((sessionId, stepId), out var record) || record.Verdict == ReviewVerdict.Approve)
            {
                return false;
            }

            if (!rounds.TryGetValue((sessionId, stepId), out var usedRounds) || usedRounds <= 0)
            {
                return false;
            }

            var marker = (record.CommitId ?? string.Empty) + "@" + record.At.UtcTicks.ToString(CultureInfo.InvariantCulture);
            var key = (sessionId, stepId);
            if (autoRereviewed.TryGetValue(key, out var existing) && string.Equals(existing, marker, StringComparison.Ordinal))
            {
                return false;
            }

            autoRereviewed[key] = marker;
            return true;
        }
    }

    /// <summary>
    /// The last recorded verdict of that step, or null when it has none: never reviewed in this host, forgotten after the
    /// step left done, or a restarted host.
    /// </summary>
    public StepReviewRecord? Find(string sessionId, string stepId)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId))
        {
            return null;
        }

        return records.TryGetValue((sessionId, stepId), out var record) ? record : null;
    }

    private static bool IsUsable(string? value) => !string.IsNullOrWhiteSpace(value);

    private void OnReviewingChanged(string sessionId)
    {
        try
        {
            ReviewingChanged?.Invoke(sessionId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("review", $"the reviewing-state listener for session '{sessionId}' threw: {exception.Message}");
        }
    }
}
