using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Forge.Abstractions;

namespace Forge.Core.Tools;

/// <summary>Whether the step's worktree holds changes the gate has to judge.</summary>
public enum StepChangeState
{
    /// <summary>
    /// Nothing of this step's own to judge: a general <c>scratch/</c> session, a sub-agent session (it shares its parent's
    /// worktree, so the parent's own steps own those changes), or a folder that is not a git repository. These sessions
    /// never commit a step, so the gate has nothing to require from them.
    /// </summary>
    NotApplicable,

    /// <summary><c>git status</c> is empty, untracked files included, so the step left no uncommitted change behind.</summary>
    Clean,

    /// <summary>The worktree has uncommitted changes: the step's code is written but not committed.</summary>
    Dirty,

    /// <summary>The probe could not answer (git failed, or the session's path could not be resolved); the gate fails closed.</summary>
    Unknown,
}

/// <summary>
/// The probe's answer; <see cref="Detail"/> carries the reason when the state is <see cref="StepChangeState.Unknown"/> (or
/// anything the caller should tell the model). <see cref="Tree"/> is the content fingerprint of the whole worktree
/// (tracked and untracked, ignore rules honoured) for <see cref="StepChangeState.Clean"/> and
/// <see cref="StepChangeState.Dirty"/> answers; it is null for the others.
/// </summary>
public sealed record StepChangeProbe(StepChangeState State, string? Detail = null, string? Tree = null);

/// <summary>
/// The only git capability the step gate holds. Core has no git: the app implements this over its own git layer and hands
/// it to <c>AgentHostOptions.StepChanges</c>. A host without an implementation has no gate.
/// </summary>
public interface IStepChangeProbe
{
    /// <summary>
    /// Reads whether <paramref name="sessionId"/>'s step worktree holds changes the gate has to judge. Expected failures
    /// come back as <see cref="StepChangeState.Unknown"/> with a model-readable detail; only cancellation throws.
    /// </summary>
    /// <param name="sessionId">The session whose worktree the step belongs to.</param>
    /// <param name="workingDirectory">The calling session's own directory, for a probe that has no session-side worktree to look at.</param>
    /// <param name="ct">Cancels the probe; a cancellation throws instead of answering.</param>
    Task<StepChangeProbe> ProbeAsync(string sessionId, string workingDirectory, CancellationToken ct);
}

/// <summary>
/// One step's last review verdict, kept per host and persisted through <see cref="IStepReviewStore"/>; the plan panel shows it
/// read-only beside the step. <see cref="Tree"/> is the
/// content fingerprint of the worktree the reviewer was shown; null when it could not be taken, which no later check accepts.
/// </summary>
public sealed record StepReviewRecord(
    ReviewVerdict Verdict,
    string? CommitId,
    DateTimeOffset At,
    string? Tree = null,
    IReadOnlyList<string>? ReviewedShas = null);

/// <summary>One persisted ledger entry: a step's last verdict and its count of non-approving rounds.</summary>
public sealed record StepReviewEntry(string StepId, StepReviewRecord Record, int Rounds);

/// <summary>
/// One review that is running and has not reported yet. <see cref="Tree"/> is the worktree fingerprint its package was built
/// from; a verdict it brings later is bound to that content, so a gate that sees a different fingerprint knows the running
/// review will not cover it.
/// </summary>
public sealed record StepReviewPending(string? Tree);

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
/// <see cref="MarkReviewPending"/> while it runs, records its verdict when it ends, the gate reads that verdict when the step is
/// marked done, and a step that leaves done forgets its entry, so its fix has to be reviewed again. Memory is the authority
/// while the host runs. With a <see cref="IStepReviewStore"/> every change is
/// also written behind, in order, and <see cref="EnsureLoadedAsync"/> brings a session's stored entries in before they are
/// read, so a restarted host keeps its verdicts; without one a restart knows none and every step is reviewed once more,
/// which is the safe side. Reviews in flight are memory only - a run does not outlive the process that drives it. Thread-safe.
/// </summary>
public sealed class StepReviewLedger
{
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
                if (entry.Rounds > 0)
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
        string? tree = null,
        IReadOnlyList<string>? reviewedShas = null)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId))
        {
            return;
        }

        var normalizedCommit = string.IsNullOrWhiteSpace(commitId) ? null : commitId.Trim();
        var normalizedTree = string.IsNullOrWhiteSpace(tree) ? null : tree.Trim();

        // The memory change and the queued write happen under one lock, so the database sees the same order as memory.
        lock (chainLock)
        {
            records.TryGetValue((sessionId, stepId), out var previous);
            var mergedShas = MergeReviewedShas(previous?.ReviewedShas, reviewedShas, normalizedCommit);
            var record = new StepReviewRecord(
                verdict,
                normalizedCommit,
                DateTimeOffset.UtcNow,
                normalizedTree,
                mergedShas);
            records[(sessionId, stepId)] = record;
            int count;
            if (verdict == ReviewVerdict.Approve)
            {
                rounds.TryRemove((sessionId, stepId), out _);
                count = 0;
            }
            else
            {
                count = rounds.AddOrUpdate((sessionId, stepId), 1, static (_, existing) => existing + 1);
            }

            PersistLocked(sessionId, stepId, new StepReviewEntry(stepId, record, count));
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
    /// compares it with <see cref="ReviewFixPolicy.MaxRounds"/>. Call after <see cref="Record"/>.
    /// </summary>
    public int Rounds(string sessionId, string stepId) =>
        IsUsable(sessionId) && IsUsable(stepId) && rounds.TryGetValue((sessionId, stepId), out var count) ? count : 0;

    /// <summary>
    /// Notes that a review of that step is running, under the token its report will bring back. The gate reads this between the
    /// spawn and the verdict so it can say "wait for the report" instead of "there is no verdict yet", which would make the
    /// model start a second review of the same content. A blank session, step or token is ignored.
    /// </summary>
    public void MarkReviewPending(string sessionId, string stepId, string token, string? tree)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId) || !IsUsable(token))
        {
            return;
        }

        pending[(sessionId, stepId, token)] = new StepReviewPending(string.IsNullOrWhiteSpace(tree) ? null : tree);
    }

    /// <summary>Drops one running review's mark, whether it reported, failed or was stopped; unknown tokens are not an error.</summary>
    public void ClearReviewPending(string sessionId, string stepId, string token)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId) || !IsUsable(token))
        {
            return;
        }

        pending.TryRemove((sessionId, stepId, token), out _);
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

            pending[(sessionId, stepId, token)] = new StepReviewPending(null);
            return true;
        }
    }

    /// <summary>Binds the captured worktree fingerprint onto an already-reserved pending review token.</summary>
    public void UpdateReviewPendingTree(string sessionId, string stepId, string token, string? tree)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId) || !IsUsable(token))
        {
            return;
        }

        lock (chainLock)
        {
            var key = (sessionId, stepId, token);
            if (pending.ContainsKey(key))
            {
                pending[key] = new StepReviewPending(string.IsNullOrWhiteSpace(tree) ? null : tree);
            }
        }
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

        return pending.TryRemove((sessionId, stepId, token), out _);
    }

    /// <summary>
    /// Whether any review of that step is still running, and what the first one was built from. More than one is possible when a
    /// caller ignored the gate's wording and started a second review of the same step.
    /// </summary>
    public bool TryGetReviewPending(string sessionId, string stepId, out StepReviewPending running)
    {
        running = new StepReviewPending(null);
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
                    pending.TryRemove(key, out _);
                }
            }

            PersistLocked(sessionId, stepId, null);
        }
    }

    /// <summary>
    /// Claims the one automatic re-review the last recorded verdict of that step is worth: true the first time for that verdict
    /// and false after, so a step whose fix is committed twice is re-reviewed once. A verdict is identified by the commit it was
    /// recorded against plus the moment it was recorded, which is what tells one request-changes round from the next.
    /// <para>In memory only: a restart forgets the claim, and the cost of that is one extra review rather than a loop, because a
    /// round whose verdict is an approve claims nothing at all.</para>
    /// </summary>
    public bool TryClaimAutoRereview(string sessionId, string stepId, int maxAutoCycles = 3)
    {
        if (!IsUsable(sessionId) || !IsUsable(stepId))
        {
            return false;
        }

        var cap = Math.Max(1, maxAutoCycles);
        lock (chainLock)
        {
            if (!records.TryGetValue((sessionId, stepId), out var record) || record.Verdict == ReviewVerdict.Approve)
            {
                return false;
            }

            if (rounds.TryGetValue((sessionId, stepId), out var usedRounds) && usedRounds >= cap)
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
}

/// <summary>
/// The gate's verdict for one attempt to mark a step done. <see cref="Reason"/> says why the step was refused and
/// <see cref="NextStep"/> what the model has to do instead; both are model-facing English text, never localized.
/// </summary>
public sealed record StepGateDecision(bool Allowed, string? Reason = null, string? NextStep = null)
{
    /// <summary>The step may be marked done.</summary>
    public static StepGateDecision Allow { get; } = new(true);
}

/// <summary>
/// The mechanical gate on marking a checklist step done: a step that changed code needs an approving review verdict and a
/// real verification, while a step that changed nothing is let through. Expected refusals are
/// <see cref="StepGateDecision"/> values, never exceptions; only cancellation propagates.
/// <para>Rules, in order. The gate is off when <c>enabled</c> is false or when there is no probe (a host without a git
/// evidence source has no gate). A probe answer of <see cref="StepChangeState.NotApplicable"/> lets the step through, an
/// <see cref="StepChangeState.Unknown"/> refuses (fail closed), and a <see cref="StepChangeState.Clean"/> worktree lets a
/// step through only when the step has no commit of its own - it then changed no code at all. Everything else (a dirty
/// worktree, or a step that already committed) needs an <see cref="ReviewVerdict.Approve"/> entry in the
/// <see cref="StepReviewLedger"/> and a verification that says more than "not verified".</para>
/// <para>Content binding. A verdict is recorded together with the worktree fingerprint the reviewer was shown
/// (<see cref="StepChangeProbe.Tree"/>), and the gate accepts it only while the worktree still has that fingerprint: a change
/// after the review, committed or not, makes the verdict stale and the step needs another review. A step that went in
/// progress also carries the fingerprint it started from (<see cref="TodoItem.BaselineTree"/>, taken by
/// <see cref="CaptureBaselineAsync"/>): a worktree equal to it changed nothing, whatever git status says, and a clean
/// worktree that differs from it holds code committed outside the step's own commit, which is then gated like any other.</para>
/// <para>Remaining limits. A step that was never put in progress has no baseline and is judged by git status and its own commit
/// only. The ledger is stored (<see cref="IStepReviewStore"/>), so a restarted host keeps its verdicts. A file the build or the tests write into the
/// worktree after the review (outside the ignore rules) changes the fingerprint and makes the verdict stale. A review that is
/// still running (<see cref="StepReviewLedger.MarkReviewPending"/>) refuses the step with "wait for its report" rather than
/// with "there is no verdict", so the tool that starts reviews can return before the reviewer does.</para>
/// <para>Open findings. A verdict and a finding are two conditions, not two truths: the verdict proves somebody read this
/// content, the findings prove the problems that reading reported are closed. A step with an open blocking or major review
/// finding (<see cref="IReviewFindings"/>) is therefore refused even on an approving verdict, and the refusal names each one
/// so the model or a person can resolve or dismiss it. A host without that seam has no such condition.</para>
/// </summary>
public sealed class StepGate
{
    /// <summary>The one verification value that carries no evidence: it is the form's placeholder, not a result.</summary>
    private const string NotVerified = "not verified";

    private const int ShortCommitLength = 7;

    /// <summary>How many open findings a refusal lists before it counts the rest.</summary>
    private const int MaxListedFindings = 5;

    private readonly IStepChangeProbe? probe;
    private readonly Func<bool>? enabled;
    private readonly IReviewFindings? findings;

    /// <param name="ledger">Where the step review verdicts live; shared with the host's review entry.</param>
    /// <param name="probe">The git evidence source; null means this host has no gate.</param>
    /// <param name="enabled">Reads the "step completion requires a review" preference (<c>stepReviewRequired</c>) on every check; null means the gate is on whenever <paramref name="probe"/> is set.</param>
    /// <param name="findings">
    /// The step's unresolved blocking review findings; null means this host has no such condition, which is what a host
    /// without <c>reviews.db</c> (a script, a test) gets. Only read once every other condition has passed.
    /// </param>
    public StepGate(
        StepReviewLedger ledger,
        IStepChangeProbe? probe = null,
        Func<bool>? enabled = null,
        IReviewFindings? findings = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        Ledger = ledger;
        this.probe = probe;
        this.enabled = enabled;
        this.findings = findings;
    }

    /// <summary>The verdicts this gate reads; the host hands the same instance to the review entry.</summary>
    public StepReviewLedger Ledger { get; }

    /// <summary>
    /// The worktree fingerprint to store as the baseline of a step that is going in progress, or null when the gate is off,
    /// has no probe, or the probe cannot tell (not applicable, unknown, an exception): a step without a baseline is judged by
    /// the older rules. Only cancellation throws.
    /// </summary>
    public async Task<string?> CaptureBaselineAsync(string sessionId, string workingDirectory, CancellationToken ct)
    {
        if (probe is null || (enabled is not null && !enabled()))
        {
            return null;
        }

        try
        {
            var answer = await probe.ProbeAsync(sessionId, workingDirectory, ct).ConfigureAwait(false);
            return answer.State is StepChangeState.Clean or StepChangeState.Dirty ? answer.Tree : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Judges one attempt to mark <paramref name="step"/> done. <paramref name="verification"/> is the value the step will
    /// hold after this call - the argument of the update, or the stored one when the call does not set it; null or blank
    /// counts as no evidence. <paramref name="workingDirectory"/> is the calling session's directory, used by the probe for
    /// the cases where the session has no worktree of its own.
    /// <para>The open-findings condition (<see cref="IReviewFindings"/>) is read last, after the verdict, its fingerprint and
    /// the verification, and only when the step has an id. A store that exists but cannot answer is a question the gate cannot
    /// resolve, so the step is refused with what broke - failing open would quietly drop the one condition that reads what a
    /// review found. A host without the seam has no such condition at all and refuses and allows exactly as it did before.</para>
    /// </summary>
    public async Task<StepGateDecision> CheckAsync(
        TodoItem step,
        string? verification,
        string workingDirectory,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(step);

        if (enabled is not null && !enabled())
        {
            return StepGateDecision.Allow;
        }

        if (probe is null)
        {
            return StepGateDecision.Allow;
        }

        StepChangeProbe change;
        try
        {
            change = await probe.ProbeAsync(step.SessionId, workingDirectory, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A probe that throws is a probe that could not tell: the same answer as an explicit Unknown, and the message
            // is the only thing the model can act on.
            change = new StepChangeProbe(StepChangeState.Unknown, exception.Message);
        }

        switch (change.State)
        {
            case StepChangeState.NotApplicable:
                return StepGateDecision.Allow;
            case StepChangeState.Unknown:
                return Unproven(change.Detail);
            case StepChangeState.Clean when string.IsNullOrWhiteSpace(step.CommitId) && step.BaselineTree is null:
                // No uncommitted work is attributed to this step and it owns no commit of its own, so there is nothing here to
                // review or verify. That is the intended path for a check, an analysis or a plan edit - and, by the same rule,
                // for a step without a baseline whose code was committed outside the step machinery; see the class-level limits.
                return StepGateDecision.Allow;
        }

        if (change.State == StepChangeState.Clean && step.BaselineTree is { } baseline && change.Tree is { } current && string.Equals(baseline, current, StringComparison.Ordinal))
        {
            // Clean and exactly what it was when the step started: nothing of this step is left to judge. A Dirty worktree never
            // takes this shortcut: edits made before the step started are in the baseline, and the step's commit would take them in.
            return StepGateDecision.Allow;
        }

        var changeText = DescribeChange(change.State, step);
        await Ledger.EnsureLoadedAsync(step.SessionId, ct).ConfigureAwait(false);
        if (Ledger.TryGetReviewPending(step.SessionId, step.Id, out var running))
        {
            // A review that is still running is not the same answer as "never reviewed": telling the model to review the
            // step now would start a second review of content the first one already covers.
            var changedSince = running.Tree is { } started
                && change.Tree is { } now
                && !string.Equals(started, now, StringComparison.Ordinal);
            return new StepGateDecision(
                false,
                $"Step #{step.Id} cannot be marked done yet: {changeText}, and its review is still running.",
                changedSince
                    ? "That review was started against content that has changed since, so its verdict will not cover what is here now: its report arrives as a `<background-result kind=\"subagent\">` message; when it lands, review the step again (spawn_agent with kind Reviewer and review.stepId) against the current content."
                    : "That review's report arrives as a `<background-result kind=\"subagent\">` message - it carries the report block with the verdict; when it lands, act on what it reports and mark the step done again; do not start a second review of the same content.");
        }

        var record = Ledger.Find(step.SessionId, step.Id);
        if (record is null)
        {
            return new StepGateDecision(
                false,
                $"Step #{step.Id} cannot be marked done yet: {changeText}, and the step has no review verdict.",
                "Call spawn_agent with {\"kind\":\"Reviewer\",\"task\":\"<what this step is supposed to do>\",\"review\":{\"stepId\":\"" + step.Id + "\"}}, act on its findings, and mark the step done only once its report block's verdict is \"approve\".");
        }

        if (record.Verdict != ReviewVerdict.Approve)
        {
            return new StepGateDecision(
                false,
                $"Step #{step.Id} cannot be marked done yet: {changeText}, and its last review is not an approval ({DescribeVerdict(record.Verdict)}).",
                "Fix what that review reported in the working tree (do not commit manually — marking the step done commits it), resolve fixed findings with review_comment_resolve, then review the step again with spawn_agent (same review.stepId); only an approve verdict lets the step be done.");
        }

        if (record.Tree is null || change.Tree is null || !string.Equals(record.Tree, change.Tree, StringComparison.Ordinal))
        {
            return new StepGateDecision(
                false,
                $"Step #{step.Id} cannot be marked done yet: {changeText}, and the worktree is no longer what its approving review saw"
                + (record.Tree is null ? " (that review recorded no content fingerprint)." : " (the content changed after the review)."),
                "Review the step again with spawn_agent (same review.stepId) so the review covers the current content, act on its findings, and mark the step done only once its report block's verdict is \"approve\".");
        }

        if (!IsVerified(verification))
        {
            return new StepGateDecision(
                false,
                $"Step #{step.Id} cannot be marked done yet: {changeText}, and its verification is missing or still says \"{NotVerified}\".",
                "Run the project's own checks (build, tests, lint), then pass what you ran and what came back as check → result in the verification argument of this update, and mark the step done again.");
        }

        if (findings is not null && !string.IsNullOrWhiteSpace(step.Id))
        {
            IReadOnlyList<BlockingReviewFinding> open;
            try
            {
                open = await findings.OpenBlockingAsync(step.SessionId, step.Id, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                // The seam exists, so this host has review findings to consult; a store that cannot answer leaves the one
                // question the gate asked unanswered, and an unanswered question is a refusal. (A host without the seam is a
                // different case and never reaches here - it has no condition at all.)
                return new StepGateDecision(
                    false,
                    $"Step #{step.Id} cannot be marked done yet: its open review findings could not be read ({exception.Message}).",
                    "Repair the review store (reviews.db) or reopen the review panel, then call update with status done again.");
            }

            if (open.Count > 0)
            {
                return BlockedByFindings(step, open);
            }
        }

        return StepGateDecision.Allow;
    }

    /// <summary>
    /// The refusal of a step whose review left findings open: the verdict proved somebody read this content, the findings
    /// prove what that reading reported is not closed yet. Names each open finding by its review comment id and, at most
    /// <see cref="MaxListedFindings"/> of them, counts the rest.
    /// </summary>
    private static StepGateDecision BlockedByFindings(TodoItem step, IReadOnlyList<BlockingReviewFinding> open)
    {
        var listed = Math.Min(open.Count, MaxListedFindings);
        var reason = new StringBuilder(64 + (listed * 48));
        reason.Append("Step #").Append(step.Id).Append(" cannot be marked done yet: ")
            .Append(open.Count.ToString(CultureInfo.InvariantCulture))
            .Append(open.Count == 1 ? " open review finding:" : " open review findings:");
        for (var index = 0; index < listed; index++)
        {
            reason.Append('\n').Append(DescribeFinding(open[index]));
        }

        if (open.Count > listed)
        {
            reason.Append("\n... and ").Append((open.Count - listed).ToString(CultureInfo.InvariantCulture)).Append(" more");
        }

        return new StepGateDecision(
            false,
            reason.ToString(),
            "Resolve them first: review_comment_resolve with apply closes one you fixed; push_back records why you disagree but leaves it open until a person decides, so the step stays blocked. A person can also dismiss one in the review panel. An approving verdict alone does not close a finding.");
    }

    /// <summary>One open finding as the model can act on it: its review comment id and where it points.</summary>
    private static string DescribeFinding(BlockingReviewFinding finding)
    {
        var text = new StringBuilder(48);
        text.Append("rc/").Append(finding.Id.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(finding.Path))
        {
            text.Append(" @ ").Append(finding.Path.Trim());
            if (finding.StartLine is { } line)
            {
                text.Append(':').Append(line.ToString(CultureInfo.InvariantCulture));
            }
        }

        return text.ToString();
    }

    /// <summary>The refusal of a probe that could not tell whether the step changed code: fail closed, and say what broke.</summary>
    private static StepGateDecision Unproven(string? detail) =>
        new(
            false,
            "Step refused: the gate could not tell whether this step changed code"
            + (string.IsNullOrWhiteSpace(detail) ? "." : ": " + detail.Trim()),
            "Repair the git problem named above (for example a broken repository, an unreadable worktree or a git that does not run), then call update with status done again.");

    /// <summary>Which evidence made the step gateable: uncommitted work, or the step's own commit.</summary>
    private static string DescribeChange(StepChangeState state, TodoItem step)
    {
        if (state == StepChangeState.Dirty)
        {
            return "the step's worktree has uncommitted changes";
        }

        if (string.IsNullOrWhiteSpace(step.CommitId))
        {
            return "the worktree content differs from where the step started, although nothing is uncommitted (code committed outside the step's own commit)";
        }

        var commit = step.CommitId ?? string.Empty;
        return "the step has its own commit " + commit[..Math.Min(ShortCommitLength, commit.Length)];
    }

    /// <summary>The actual verdict of the last review, named the way the reviewer wrote it.</summary>
    private static string DescribeVerdict(ReviewVerdict verdict) => verdict switch
    {
        ReviewVerdict.Approve => "verdict: approve",
        ReviewVerdict.RequestChanges => "verdict: request changes",
        _ => "no valid verdict",
    };

    /// <summary>
    /// Whether <paramref name="verification"/> carries evidence. The form's placeholder counts as none, with or without a
    /// closing period and in any casing. Public because the same judgement is what the review panel's "finish round" receipt
    /// tells a person: the gate reads it on the next completion attempt, and a receipt that says nothing would leave them
    /// waiting on a step that cannot complete.
    /// </summary>
    public static bool IsVerified(string? verification)
    {
        if (string.IsNullOrWhiteSpace(verification))
        {
            return false;
        }

        var value = verification.Trim().TrimEnd('.').TrimEnd();
        return !string.Equals(value, NotVerified, StringComparison.OrdinalIgnoreCase);
    }
}