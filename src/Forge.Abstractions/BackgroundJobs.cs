namespace Forge.Abstractions;

/// <summary>The kinds of background tool jobs Forge tracks as session background work.</summary>
public static class BackgroundJobKinds
{
    public const string Shell = "shell";

    public const string CodeMode = "codemode";
}

/// <summary>One background job's settled result, delivered to the owning session as a background receipt.</summary>
public sealed record BackgroundJobResult(bool IsError, string Body, string? Footer = null, bool SelfBounded = false);

/// <summary>The handle returned when a background job starts.</summary>
public sealed record BackgroundJobHandle(string Id, string Kind, string Description);

/// <summary>One running background job persisted for restart recovery.</summary>
public sealed record BackgroundJobRecord(
    string Id,
    string SessionId,
    string OwnerSessionId,
    string? AgentId,
    string Kind,
    string Description,
    DateTimeOffset StartedAt);

/// <summary>
/// Where background jobs outlive the process that started them. A store that does not implement it cannot report a
/// restart-cancelled job the next time its owner session resumes.
/// </summary>
public interface IBackgroundJobStore
{
    Task AddBackgroundJobAsync(BackgroundJobRecord record, CancellationToken ct);

    /// <summary>Removes the exact stored record, leaving a newer job that reuses its owner id untouched.</summary>
    Task RemoveBackgroundJobAsync(BackgroundJobRecord record, CancellationToken ct);

    /// <summary>
    /// Atomically appends the restart-cancelled receipt to the session that started the job and removes the stored record.
    /// Returns the message's sequence, or null when the record was already recovered by another resume.
    /// </summary>
    Task<long?> RecoverBackgroundJobAsync(BackgroundJobRecord record, ChatMessage message, CancellationToken ct);

    Task<IReadOnlyList<BackgroundJobRecord>> ListBackgroundJobsAsync(string ownerSessionId, CancellationToken ct);
}

/// <summary>Where one background job stands; a settled job keeps its result in <see cref="BackgroundJobSnapshot.Body"/>.</summary>
public enum BackgroundJobState
{
    Running,
    Completed,
    Error,
    Cancelled,
}

/// <summary>What one background job looked like at a point in time, for wait results and running lists.</summary>
public sealed record BackgroundJobSnapshot(
    string Id,
    string Kind,
    string Description,
    BackgroundJobState State,
    TimeSpan Elapsed,
    string? Body = null);

/// <summary>
/// The result of one wait call: the jobs that settled while it held them (their receipts are not sent again), the jobs still
/// running, and whether the wait budget ran out instead of a job finishing.
/// </summary>
public sealed record BackgroundJobWaitResult(
    IReadOnlyList<BackgroundJobSnapshot> Finished,
    IReadOnlyList<BackgroundJobSnapshot> Running,
    bool TimedOut);

/// <summary>How one cancel request ended.</summary>
public enum BackgroundJobCancelOutcome
{
    Cancelled,
    Finished,
    Missing,
}

/// <summary>
/// A tool's way to start work that outlives the tool call and the turn. The runner owns cancellation, progress, completion
/// notices and the wait/cancel handshakes; the tool only supplies the work delegate.
/// </summary>
public interface IBackgroundJobSink
{
    Task<BackgroundJobHandle> StartAsync(string kind, string description, Func<CancellationToken, Task<BackgroundJobResult>> run);

    /// <summary>Snapshots of this caller's running background jobs, oldest first.</summary>
    IReadOnlyList<BackgroundJobSnapshot> Running();

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for one of this caller's running background jobs to settle. A job that settles
    /// while the wait holds it is claimed by the wait: its result is returned inline and no background receipt is sent for it.
    /// Jobs still running when the wait ends keep their normal receipts.
    /// </summary>
    Task<BackgroundJobWaitResult> WaitAsync(TimeSpan timeout, CancellationToken ct);

    /// <summary>
    /// Cancels one running background job of this caller; a cancelled job sends no receipt, because this call's answer is the
    /// last word on it.
    /// </summary>
    BackgroundJobCancelOutcome Cancel(string jobId);
}
