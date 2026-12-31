using System.ComponentModel;
using System.Diagnostics;

namespace Forge.Abstractions;

/// <summary>
/// The process that wrote one durable "still running" record: its pid and the moment that process started. A pid alone is
/// not an identity - the operating system hands the same number out again - so the start moment is what tells the owner
/// that wrote the record apart from a later process that merely got its number.
/// </summary>
public readonly record struct RunOwner(int ProcessId, long ProcessStartedAt)
{
    /// <summary>This process, as every write made now records its owner.</summary>
    public static RunOwner Current { get; } = new(Environment.ProcessId, OwnStartTicks());

    /// <summary>
    /// Whether the recorded owner is still alive: its pid names a running process that started at the recorded moment.
    /// A pid that is gone, or whose start cannot be read, reads as not alive - a record whose owner cannot be confirmed
    /// is treated like one whose owner died, so a stale claim is never held in place forever.
    /// </summary>
    public bool IsAlive() => IsAlive(ProcessId, ProcessStartedAt);

    /// <summary>Whether one owner is still running: the process exists and started at the recorded moment.</summary>
    public static bool IsAlive(int processId, long processStartedAt)
    {
        if (processId <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            return process.StartTime.ToUniversalTime().Ticks == processStartedAt;
        }
        catch (Exception exception) when (exception is
            ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // ArgumentException: no process has that pid. InvalidOperationException: it exited between the lookup and the
            // question. Win32Exception: its start time cannot be read (another user's, or a protected, process). An owner
            // that cannot be confirmed alive is not alive, the same answer a dead pid gives.
            return false;
        }
    }

    private static long OwnStartTicks()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    }
}

/// <summary>What one durable run claim stands for.</summary>
public enum RunClaimKind
{
    /// <summary>A session's own agent turn is running; <see cref="RunClaim.Scope"/> is that session.</summary>
    Turn,

    /// <summary>A spawned sub-agent run is in flight (queued or running); <see cref="RunClaim.Scope"/> is its child session.</summary>
    SubAgent,

    /// <summary>A background job (shell command or Code Mode script) is running; <see cref="RunClaim.Scope"/> is the owning session and <see cref="RunClaim.Target"/> the job id.</summary>
    Job,
}

/// <summary>
/// One durable "this work is running right now" record (<c>run_claims</c>): written when the work starts, kept for as
/// long as the process that runs it may still be doing it, and deleted when the work really ended - the agent's own
/// terminal outcome or the user stopping it - never because the application closed. A claim whose owner process died is
/// what the next startup resumes.
/// </summary>
/// <param name="Scope">
/// The session the claim hangs off: the running session for a turn or a sub-agent (the child's own session id), the
/// owning session for a job.
/// </param>
/// <param name="Target">The job id for a job; empty for a turn or a sub-agent, whose scope is their whole identity.</param>
/// <param name="ResumeAttempts">
/// How many restarts already claimed this record to resume it; reset when the record is released. A record retried past
/// the resume budget is given up instead of being resumed forever.
/// </param>
public sealed record RunClaim(
    RunClaimKind Kind,
    string Scope,
    string Target,
    RunOwner Owner,
    DateTimeOffset StartedAt,
    int ResumeAttempts);
