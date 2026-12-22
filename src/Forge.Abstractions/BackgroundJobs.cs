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

/// <summary>What one background job looked like at a point in time, for the job panel and a reopened session tab.</summary>
public sealed record BackgroundJobSnapshot(
    string Id,
    string Kind,
    string Description,
    BackgroundJobState State,
    TimeSpan Elapsed,
    string? Body = null)
{
    /// <summary>The session that started the job (a child session id when a sub-agent started it).</summary>
    public string SessionId { get; init; } = string.Empty;

    /// <summary>The main session that owns the job tree; the job panel groups by it.</summary>
    public string OwnerSessionId { get; init; } = string.Empty;

    /// <summary>The agent instance that started the job, or null for the root agent.</summary>
    public string? AgentId { get; init; }

    /// <summary>The tool call that started the job, used to attach its transcript segment.</summary>
    public string? CallId { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    /// <summary>The bounded live output tail while the job runs; null once settled (see <see cref="Body"/>).</summary>
    public string? Tail { get; init; }
}

/// <summary>How one cancel request ended.</summary>
public enum BackgroundJobCancelOutcome
{
    Cancelled,
    Finished,
    Missing,
}

/// <summary>
/// A tool's way to start work that outlives the tool call and the turn. The runner owns cancellation, progress, completion
/// notices and the restart journal; the tool only supplies the work delegate.
/// </summary>
public interface IBackgroundJobSink
{
    Task<BackgroundJobHandle> StartAsync(string kind, string description, Func<CancellationToken, Task<BackgroundJobResult>> run);

    /// <summary>
    /// Starts a job whose output tail is forwarded through <c>report</c> as the tool produces bounded snapshots.
    /// <paramref name="callId"/> is the tool call that started it, so the transcript can attach the job's segment.
    /// </summary>
    Task<BackgroundJobHandle> StartAsync(
        string kind,
        string description,
        string? callId,
        Func<Action<string>, CancellationToken, Task<BackgroundJobResult>> run) =>
        StartAsync(kind, description, token => run(static _ => { }, token));

    /// <summary>
    /// Cancels one running background job of this caller; a cancelled job sends no receipt, because this call's answer is the
    /// last word on it.
    /// </summary>
    BackgroundJobCancelOutcome Cancel(string jobId);
}
