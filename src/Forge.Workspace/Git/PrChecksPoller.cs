namespace Forge.Workspace;

/// <summary>
/// How a wait on a pull request's checks ended. Everything except <see cref="TimedOut"/> and <see cref="Failed"/> is a
/// verdict reached from one observation of the checks and the merge state; the poller never syncs, rebases, re-runs or
/// merges anything – it only reports.
/// </summary>
public enum PrWaitOutcome
{
    /// <summary>Readiness Ready and every check passed (skipped and neutral count as passed).</summary>
    Ready,

    /// <summary>At least one check failed or was cancelled. Reported as soon as it is seen, even while other checks still run.</summary>
    ChecksFailed,

    /// <summary>Checks settled and the base branch has moved ahead (readiness Behind).</summary>
    Behind,

    /// <summary>Checks settled and the branch conflicts with the base (readiness Conflicting).</summary>
    Conflicting,

    /// <summary>Checks settled and a requirement other than the checks is unmet (readiness Blocked), e.g. a required review.</summary>
    Blocked,

    /// <summary>Checks settled and the pull request is a draft.</summary>
    Draft,

    /// <summary>No checks were reported on several consecutive polls and nothing else is wrong: the pull request has no CI.</summary>
    NoCi,

    /// <summary>The pull request was merged or closed while waiting, so there is nothing left to wait for.</summary>
    NotOpen,

    /// <summary>The maximum wait elapsed with checks still running or the readiness still Unknown.</summary>
    TimedOut,

    /// <summary>The platform could not be read (auth, network, its tool missing) on several consecutive polls.</summary>
    Failed,
}

/// <summary>Timing and confirmation counts of one wait. The defaults are the product defaults; the settings page overrides them.</summary>
public sealed record PrChecksPollerOptions
{
    /// <summary>Time between two polls. Must be positive.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Longest total wait, measured from the first poll. Must be positive.</summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How many consecutive successful polls must report no checks at all before the wait concludes there is no CI
    /// (a fresh head may simply not have registered its workflows yet). At least 1.
    /// </summary>
    public int NoChecksConfirmations { get; init; } = 3;
}

/// <summary>
/// One reading of a pull request: its checks and its merge state, read together. The two platform calls are not atomic,
/// so a check that finished between them can make the pair momentarily inconsistent; the next poll corrects it.
/// </summary>
public sealed record PrChecksObservation(PrChecksSnapshot Checks, PrMergeState MergeState, DateTimeOffset ObservedAt)
{
    /// <summary>Checks that failed or were cancelled. A cancelled check never counts as passed.</summary>
    public IReadOnlyList<PrCheck> FailingChecks => Select(IsFailing);

    /// <summary>Checks that have not settled: pending, queued, running, or in a state this build cannot classify.</summary>
    public IReadOnlyList<PrCheck> PendingChecks => Select(IsPending);

    /// <summary>Checks that passed or were skipped / neutral / stale (all of which count as passed).</summary>
    public int PassedCount => Checks.Count(PrCheckBucket.Pass) + Checks.Count(PrCheckBucket.Skipping);

    /// <summary>Checks the platform reported as skipped, neutral or stale (a subset of <see cref="PassedCount"/>).</summary>
    public int SkippedCount => Checks.Count(PrCheckBucket.Skipping);

    internal static bool IsFailing(PrCheck check) => check.Bucket is PrCheckBucket.Fail or PrCheckBucket.Cancel;

    internal static bool IsPending(PrCheck check) => check.Bucket is PrCheckBucket.Pending or PrCheckBucket.Unknown;

    private List<PrCheck> Select(Func<PrCheck, bool> predicate)
    {
        var selected = new List<PrCheck>();
        foreach (var check in Checks.Checks)
        {
            if (predicate(check))
            {
                selected.Add(check);
            }
        }

        return selected;
    }
}

/// <summary>
/// The end of a wait. <see cref="Observation"/> is the last successful reading (null only when no read ever succeeded);
/// <see cref="Failure"/> is the failure of the most recent poll when that poll failed – always set for
/// <see cref="PrWaitOutcome.Failed"/>, and possibly set for <see cref="PrWaitOutcome.TimedOut"/> when the last reads failed.
/// </summary>
public sealed record PrWaitResult(
    PrWaitOutcome Outcome,
    PrChecksObservation? Observation,
    int Polls,
    TimeSpan Elapsed,
    GitRemoteResult? Failure = null,
    PrFailureReason FailureReason = PrFailureReason.None)
{
    /// <summary>The failing checks of the last observation, with the log handles <c>pr_ci_log</c> needs.</summary>
    public IReadOnlyList<PrCheck> FailedChecks => Observation?.FailingChecks ?? [];
}

/// <summary>
/// Polls the checks and merge state of a pull request until they settle. Shared by the <c>pr_checks</c> tool (wait mode)
/// and the App's checks panel (which reads through <see cref="ObserveAsync"/> and takes its verdict from
/// <see cref="Verdict"/>), so both reach the same verdict from the same observations. Stateless between calls and safe to
/// use from several threads at once; every delay goes through the injected <see cref="TimeProvider"/>.
/// </summary>
/// <remarks>
/// Outcome rules, evaluated on every successful poll in this order:
/// <list type="number">
/// <item>Merge state <c>Merged</c> or <c>Closed</c> → <see cref="PrWaitOutcome.NotOpen"/>.</item>
/// <item>Any check with bucket <c>Fail</c> or <c>Cancel</c> → <see cref="PrWaitOutcome.ChecksFailed"/> at once.</item>
/// <item>
/// No checks at all: keep waiting until <see cref="PrChecksPollerOptions.NoChecksConfirmations"/> consecutive successful
/// polls reported none (a failed read resets the count); after that the empty list counts as settled.
/// </item>
/// <item>
/// Otherwise any check with bucket <c>Pending</c> or <c>Unknown</c> → keep waiting (an unclassifiable check is never
/// treated as passed). A check passes when its bucket is <c>Pass</c> or <c>Skipping</c> (skipped, neutral, stale).
/// </item>
/// <item>
/// Checks settled (all passed, or none and confirmed): readiness Conflicting → <c>Conflicting</c>; Behind →
/// <c>Behind</c>; the draft flag → <c>Draft</c>; Blocked → <c>Blocked</c>; Unknown → keep waiting; Ready → <c>Ready</c>
/// (<c>NoCi</c> when there are no checks).
/// </item>
/// </list>
/// A failed read is retried on the next tick; <see cref="MaxConsecutiveFailures"/> in a row (or the platform CLI not
/// being installed at all) end the wait with <see cref="PrWaitOutcome.Failed"/>. When <see cref="PrChecksPollerOptions.MaxWait"/>
/// has elapsed the wait ends with <see cref="PrWaitOutcome.TimedOut"/> after one last poll at the deadline. Cancellation
/// throws <see cref="OperationCanceledException"/>. The review decision never changes the outcome (a missing required
/// review already shows up as Blocked); it is part of the observation for the caller to report.
/// </remarks>
public sealed class PrChecksPoller
{
    /// <summary>Consecutive failed reads after which a wait gives up.</summary>
    public const int MaxConsecutiveFailures = 3;

    private readonly IPrPlatform platform;
    private readonly TimeProvider time;

    public PrChecksPoller(IPrPlatform platform, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(time);
        this.platform = platform;
        this.time = time;
    }

    /// <summary>
    /// The verdict one reading supports, or null when it is not determined yet (checks still running, readiness still
    /// Unknown, or an empty list that could still be a workflow that has not registered – the app's panel shows a snapshot
    /// with this, the wait modes go through <see cref="WaitAsync"/>). A snapshot never concludes "no CI": that needs the
    /// consecutive empty reads only <see cref="WaitAsync"/> counts.
    /// </summary>
    public static PrWaitOutcome? Verdict(PrChecksObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        return Evaluate(observation, 0, int.MaxValue);
    }

    /// <summary>
    /// The verdict of one reading in a series a caller counts itself: <paramref name="noChecksStreak"/> is how many
    /// consecutive successful reads (this one included) reported no checks, so the app's checks panel reaches "no CI" after
    /// the same <paramref name="noChecksConfirmations"/> empty reads <see cref="WaitAsync"/> needs, and by the same rule.
    /// </summary>
    public static PrWaitOutcome? Verdict(PrChecksObservation observation, int noChecksStreak, int noChecksConfirmations)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentOutOfRangeException.ThrowIfNegative(noChecksStreak);
        ArgumentOutOfRangeException.ThrowIfLessThan(noChecksConfirmations, 1);
        return Evaluate(observation, noChecksStreak, noChecksConfirmations);
    }

    /// <summary>
    /// One reading: the checks and the merge state, requested concurrently. Expected failures (auth, network, missing
    /// pull request) come back as a failed result – the first failing call wins; only cancellation throws.
    /// </summary>
    public async Task<PrResult<PrChecksObservation>> ObserveAsync(
        string workingDirectory,
        int number,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);

        var checksTask = platform.GetChecksAsync(workingDirectory, number, ct);
        var mergeTask = platform.GetMergeStateAsync(workingDirectory, number, ct);
        await Task.WhenAll(checksTask, mergeTask).ConfigureAwait(false);

        var checks = await checksTask.ConfigureAwait(false);
        var merge = await mergeTask.ConfigureAwait(false);

        if (!checks.Success || checks.Value is null)
        {
            return Forward(checks, "Could not read the checks.");
        }

        if (!merge.Success || merge.Value is null)
        {
            return Forward(merge, "Could not read the merge readiness.");
        }

        return PrResult.Ok<PrChecksObservation>(new PrChecksObservation(checks.Value, merge.Value, time.GetUtcNow()));
    }

    /// <summary>
    /// Waits until the pull request's checks reach a verdict (see the type remarks), reporting every successful reading to
    /// <paramref name="progress"/>. The first poll happens immediately.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The number or an option is out of range.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task<PrWaitResult> WaitAsync(
        string workingDirectory,
        int number,
        PrChecksPollerOptions options,
        IProgress<PrChecksObservation>? progress,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MaxWait, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.NoChecksConfirmations, 1);

        var started = time.GetTimestamp();
        PrChecksObservation? last = null;
        GitRemoteResult? lastFailure = null;
        var lastFailureReason = PrFailureReason.None;
        var consecutiveFailures = 0;
        var noChecksStreak = 0;

        for (var polls = 1; ; polls++)
        {
            ct.ThrowIfCancellationRequested();

            var read = await ObserveAsync(workingDirectory, number, ct).ConfigureAwait(false);
            if (read.Success && read.Value is { } observation)
            {
                consecutiveFailures = 0;
                lastFailure = null;
                lastFailureReason = PrFailureReason.None;
                last = observation;
                noChecksStreak = observation.Checks.NoneReported ? noChecksStreak + 1 : 0;
                progress?.Report(observation);

                if (Evaluate(observation, noChecksStreak, options.NoChecksConfirmations) is { } outcome)
                {
                    return new PrWaitResult(outcome, observation, polls, time.GetElapsedTime(started));
                }
            }
            else
            {
                // A failed read says nothing about the checks, so it also breaks a run of "no checks" confirmations:
                // the claim "this repository has no CI" needs consecutive successful reads.
                consecutiveFailures++;
                noChecksStreak = 0;
                lastFailure = read.Status;
                lastFailureReason = read.Reason;

                if (consecutiveFailures >= MaxConsecutiveFailures || read.Reason == PrFailureReason.PlatformNotInstalled)
                {
                    return new PrWaitResult(
                        PrWaitOutcome.Failed,
                        last,
                        polls,
                        time.GetElapsedTime(started),
                        lastFailure,
                        lastFailureReason);
                }
            }

            var remaining = options.MaxWait - time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                return new PrWaitResult(
                    PrWaitOutcome.TimedOut,
                    last,
                    polls,
                    time.GetElapsedTime(started),
                    lastFailure,
                    lastFailureReason);
            }

            await Task.Delay(remaining < options.Interval ? remaining : options.Interval, time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The verdict for one observation, or null when the answer is not determined yet and the wait must go on. A snapshot
    /// caller passes <paramref name="noChecksStreak"/> 0 so an empty list is never concluded to mean "no CI".
    /// </summary>
    internal static PrWaitOutcome? Evaluate(PrChecksObservation observation, int noChecksStreak, int noChecksConfirmations)
    {
        var merge = observation.MergeState;
        if (merge.State is PrState.Merged or PrState.Closed)
        {
            return PrWaitOutcome.NotOpen;
        }

        var failing = 0;
        var pending = 0;
        foreach (var check in observation.Checks.Checks)
        {
            if (PrChecksObservation.IsFailing(check))
            {
                failing++;
            }
            else if (PrChecksObservation.IsPending(check))
            {
                pending++;
            }
        }

        if (failing > 0)
        {
            return PrWaitOutcome.ChecksFailed;
        }

        var noChecks = observation.Checks.NoneReported;
        if (noChecks ? noChecksStreak < noChecksConfirmations : pending > 0)
        {
            return null;
        }

        switch (merge.Readiness)
        {
            case PrMergeReadiness.Conflicting:
                return PrWaitOutcome.Conflicting;
            case PrMergeReadiness.Behind:
                return PrWaitOutcome.Behind;
        }

        if (merge.IsDraft)
        {
            return PrWaitOutcome.Draft;
        }

        return merge.Readiness switch
        {
            PrMergeReadiness.Blocked => PrWaitOutcome.Blocked,
            PrMergeReadiness.Ready => noChecks ? PrWaitOutcome.NoCi : PrWaitOutcome.Ready,
            _ => null,
        };
    }

    private static PrResult<PrChecksObservation> Forward<T>(PrResult<T> failed, string fallbackMessage)
    {
        var status = failed.Status;
        return status.Success
            ? PrResult.Fail<PrChecksObservation>(GitRemoteFailureKind.Other, fallbackMessage + " The platform returned no value.")
            : PrResult.Fail<PrChecksObservation>(status.Failure, status.Message, status.StandardError, failed.Reason);
    }
}
