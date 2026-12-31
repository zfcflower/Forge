using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Logging;

namespace Forge.Core.Agents;

/// <summary>
/// Tracks background shell and Code Mode jobs of one session runtime, delivers each completed result as a
/// <c>&lt;background-result&gt;</c> receipt, exposes live snapshots for the job panel, and journals running jobs for
/// restart recovery. One tracker outlives the agent hosts rebuilt by a prompt reload; it is owned by the session runtime
/// and disposed only when the session itself ends.
/// </summary>
public sealed class BackgroundJobTracker : IDisposable
{
    private const int MaxMetadataJobs = 20;
    private const int MaxCommandChars = 200;
    private const int MaxJobsPerOwner = 16;
    private const int MaxTailChars = 16 * 1024;

    private readonly Lock gate = new();
    private readonly Dictionary<string, Job> jobs = new(StringComparer.Ordinal);
    private readonly Action<AgentEvent>? events;
    private readonly Func<string, ChatMessage, ValueTask> deliver;
    private readonly IBackgroundJobStore? store;
    private readonly IToolOutputStore? outputs;
    private readonly Func<OutputBudget> budget;
    private long sequence;
    private bool disposed;

    /// <summary>Raised (on any thread) when a job leaves the live set, with the session that owned it; the session shell uses it to release a closed tab once idle and the window to redraw the session's running mark.</summary>
    public event Action<string>? MembershipChanged;

    public BackgroundJobTracker(
        Action<AgentEvent>? events,
        Func<string, ChatMessage, ValueTask> deliver,
        IBackgroundJobStore? store,
        IToolOutputStore? outputs,
        OutputBudget budget)
        : this(events, deliver, store, outputs, () => budget)
    {
    }

    public BackgroundJobTracker(
        Action<AgentEvent>? events,
        Func<string, ChatMessage, ValueTask> deliver,
        IBackgroundJobStore? store,
        IToolOutputStore? outputs,
        Func<OutputBudget> budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        this.events = events;
        this.deliver = deliver;
        this.store = store;
        this.outputs = outputs;
        this.budget = budget;
    }

    public IBackgroundJobSink SinkFor(string sessionId, string ownerSessionId, string? agentId) =>
        new ScopedSink(this, sessionId, ownerSessionId, agentId);

    private async Task<BackgroundJobHandle> StartAsync(
        string sessionId,
        string ownerSessionId,
        string? agentId,
        string kind,
        string description,
        BackgroundJobLaunch launch,
        Func<Action<string>, CancellationToken, Task<BackgroundJobResult>> run)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(run);
        var id = string.Concat(kind, "-", Interlocked.Increment(ref sequence).ToString(CultureInfo.InvariantCulture));
        var startedAt = DateTimeOffset.UtcNow;
        Job job;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var owned = 0;
            foreach (var existing in jobs.Values)
            {
                if (string.Equals(existing.OwnerSessionId, ownerSessionId, StringComparison.Ordinal))
                {
                    owned++;
                }
            }

            if (owned >= MaxJobsPerOwner)
            {
                throw new InvalidOperationException(
                    $"This session already has {MaxJobsPerOwner} background jobs running; wait for one to finish before starting another.");
            }

            job = new Job(
                new BackgroundJobRecord(
                    id,
                    sessionId,
                    ownerSessionId,
                    agentId,
                    kind,
                    description,
                    startedAt)
                {
                    CallId = launch.CallId,
                    WorkingDirectory = launch.WorkingDirectory,
                    ArgumentsJson = launch.ArgumentsJson,
                },
                new CancellationTokenSource());
            jobs[id] = job;
        }

        if (store is not null)
        {
            try
            {
                await store.AddBackgroundJobAsync(job.Record, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                var removed = false;
                lock (gate)
                {
                    job.SuppressDelivery = true;
                    if (jobs.TryGetValue(id, out var current) && ReferenceEquals(current, job))
                    {
                        jobs.Remove(id);
                        removed = true;
                    }
                }

                job.Cancellation.Dispose();
                if (removed)
                {
                    NotifyMembershipChanged(job);
                }

                throw;
            }
        }

        // The store write is the start's commit point: until it lands a snapshot or a cancel must not see the job. After
        // it lands, re-check the gate so a teardown that raced the write never emits Started or launches a run.
        bool published;
        bool disposedBeforePublish;
        lock (gate)
        {
            disposedBeforePublish = disposed;
            published = !disposed && jobs.TryGetValue(id, out var current) && ReferenceEquals(current, job);
            if (published)
            {
                job.Exposed = true;
            }
        }

        if (!published)
        {
            job.SuppressDelivery = true;
            await RemoveStoredRowAsync(job).ConfigureAwait(false);
            job.Cancellation.Dispose();
            ObjectDisposedException.ThrowIf(disposedBeforePublish, this);
            throw new InvalidOperationException("The background job was stopped before it started.");
        }

        Emit(new AgentBackgroundJobStarted(
            agentId ?? "root",
            id,
            kind,
            description,
            sessionId,
            ownerSessionId,
            launch.CallId,
            startedAt));
        _ = Task.Run(() => RunAsync(job, run), CancellationToken.None);
        return new BackgroundJobHandle(id, kind, description);
    }

    private void Emit(AgentEvent value)
    {
        if (events is null)
        {
            return;
        }

        try
        {
            events(value);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("background-job", $"background job event {value.GetType().Name} was not delivered: {exception.Message}");
        }
    }

    private void ReportOutput(Job job, string? tail)
    {
        if (tail is null)
        {
            return;
        }

        var bounded = tail.Length <= MaxTailChars ? tail : TrimTail(tail, MaxTailChars);
        lock (gate)
        {
            if (disposed || job.State != BackgroundJobState.Running || string.Equals(job.Tail, bounded, StringComparison.Ordinal))
            {
                return;
            }

            job.Tail = bounded;
        }

        Emit(new AgentBackgroundJobProgress(
            job.AgentId ?? "root",
            job.Id,
            job.Kind,
            job.Description,
            job.SessionId,
            job.OwnerSessionId,
            bounded));
    }

    private static string TrimTail(string text, int maxChars)
    {
        var start = text.Length - maxChars;
        if (start < text.Length && char.IsLowSurrogate(text[start]))
        {
            start++;
        }

        return text[start..];
    }

    private async Task RunAsync(Job job, Func<Action<string>, CancellationToken, Task<BackgroundJobResult>> run)
    {
        try
        {
            BackgroundJobResult result;
            try
            {
                result = await run(tail => ReportOutput(job, tail), job.Cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
            {
                result = new BackgroundJobResult(true, job.Kind == BackgroundJobKinds.Shell ? "Command cancelled." : "Script cancelled.");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                result = new BackgroundJobResult(true, exception.Message);
            }

            // Once the run has returned it is finished: mark the terminal state under the gate before any async spill or
            // delivery work, so a cancel/stop that arrives later sees Finished instead of suppressing a completed result.
            BackgroundJobState state;
            lock (gate)
            {
                state = job.CancellationRequested || job.Cancellation.IsCancellationRequested
                    ? BackgroundJobState.Cancelled
                    : result.IsError ? BackgroundJobState.Error : BackgroundJobState.Completed;
                job.State = state;
            }

            var activeBudget = budget();
            if (!result.SelfBounded && result.Body is { } body && OutputText.Exceeds(body, activeBudget.InlineBytes, activeBudget.MaxLines))
            {
                result = result with
                {
                    Body = await SpillNote.SpillTextAsync(body, activeBudget, outputs, CancellationToken.None)
                        .ConfigureAwait(false),
                };
            }

            var snapshot = Snapshot(job, state, result);
            bool suppressDelivery;
            bool keepRecord;
            lock (gate)
            {
                job.Result = result;
                job.Snapshot = snapshot;
                suppressDelivery = job.SuppressDelivery;
                keepRecord = job.KeepRecord;
            }

            if (keepRecord)
            {
                // The runtime is going away: the job's process is cancelled but its row stays, as the record of work the
                // next startup runs again. No finished event and no receipt - nobody is reading.
                return;
            }

            Emit(new AgentBackgroundJobFinished(
                job.AgentId ?? "root",
                job.Id,
                job.Kind,
                state is BackgroundJobState.Error or BackgroundJobState.Cancelled,
                job.Description,
                job.SessionId,
                job.OwnerSessionId,
                job.CallId,
                state,
                snapshot.Elapsed,
                snapshot.Body));

            if (suppressDelivery)
            {
                await RemoveStoredRowAsync(job).ConfigureAwait(false);
                return;
            }

            // The stored row outlives a failed delivery so the next resume reports the result as restart-cancelled
            // instead of forgetting it entirely.
            if (await DeliverAsync(job, snapshot).ConfigureAwait(false))
            {
                await RemoveStoredRowAsync(job).ConfigureAwait(false);
            }
        }
        finally
        {
            var removed = false;
            lock (gate)
            {
                if (jobs.TryGetValue(job.Id, out var current) && ReferenceEquals(current, job))
                {
                    jobs.Remove(job.Id);
                    removed = true;
                }
            }

            job.Cancellation.Dispose();
            if (removed)
            {
                NotifyMembershipChanged(job);
            }
        }
    }

    private void NotifyMembershipChanged(Job job)
    {
        if (MembershipChanged is not { } changed)
        {
            return;
        }

        try
        {
            changed(string.IsNullOrEmpty(job.OwnerSessionId) ? job.SessionId : job.OwnerSessionId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("background-job", $"background job membership notification failed: {exception.Message}");
        }
    }

    private async Task<bool> DeliverAsync(Job job, BackgroundJobSnapshot snapshot)
    {
        var text = RenderReceipt(job, snapshot);
        try
        {
            await deliver(job.SessionId, ChatMessage.Synthetic(text, description: SyntheticDescription(job.Record), source: job.Kind))
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Log the whole receipt: the model was promised this text, and a failure that logs only the exception message
            // leaves nothing to recover the result from. The stored row stays for restart recovery.
            ForgeLog.Error("background-job", $"the background result of '{job.Id}' was not delivered: {exception.Message}\n{text}", exception);
            return false;
        }
    }

    private async Task RemoveStoredRowAsync(Job job)
    {
        if (store is null)
        {
            return;
        }

        try
        {
            await store.RemoveBackgroundJobAsync(job.Record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("background-job", $"the stored row of '{job.Id}' could not be removed: {exception.Message}");
        }
    }

    private static BackgroundJobSnapshot Snapshot(Job job, BackgroundJobState state, BackgroundJobResult result)
    {
        var body = result.Body ?? string.Empty;
        if (!string.IsNullOrEmpty(result.Footer))
        {
            body = body.Length == 0 ? result.Footer : body + "\n\n" + result.Footer;
        }

        return new BackgroundJobSnapshot(
            job.Id,
            job.Kind,
            job.Description,
            state,
            Stopwatch.GetElapsedTime(job.StartedAt),
            body)
        {
            SessionId = job.SessionId,
            OwnerSessionId = job.OwnerSessionId,
            AgentId = job.AgentId,
            CallId = job.CallId,
            StartedAt = job.Record.StartedAt,
        };
    }

    private static BackgroundJobSnapshot RunningSnapshot(Job job) =>
        new(job.Id, job.Kind, job.Description, BackgroundJobState.Running, Stopwatch.GetElapsedTime(job.StartedAt))
        {
            SessionId = job.SessionId,
            OwnerSessionId = job.OwnerSessionId,
            AgentId = job.AgentId,
            CallId = job.CallId,
            StartedAt = job.Record.StartedAt,
            Tail = job.Tail,
        };

    internal static string RenderReceipt(Job job, BackgroundJobSnapshot snapshot)
    {
        var state = snapshot.State switch
        {
            BackgroundJobState.Completed => "completed",
            BackgroundJobState.Error => "error",
            BackgroundJobState.Cancelled => "cancelled",
            _ => "running",
        };
        return RenderReceipt(job.Kind, job.Id, job.Description, state, snapshot.Body);
    }

    internal static ChatMessage RecoveredReceipt(BackgroundJobRecord record)
    {
        var body = record.Kind == BackgroundJobKinds.Shell
            ? "Command cancelled because the app restarted."
            : "Script cancelled because the app restarted.";
        var text = RenderReceipt(record.Kind, record.Id, record.Description, "cancelled", body);
        return ChatMessage.Synthetic(text, description: SyntheticDescription(record), source: record.Kind);
    }

    private static string SyntheticDescription(BackgroundJobRecord record) =>
        record.Kind == BackgroundJobKinds.CodeMode ? "Script" : record.Description;

    private static string RenderReceipt(string kind, string id, string? commandDescription, string state, string? body)
    {
        var builder = new StringBuilder(256 + (body?.Length ?? 0));
        builder.Append("<background-result kind=\"").Append(EscapeAttribute(kind)).Append("\" id=\"").Append(EscapeAttribute(id))
            .Append("\" state=\"").Append(state).Append('"');
        if (kind == BackgroundJobKinds.Shell && commandDescription is not null)
        {
            builder.Append(" command=\"").Append(BoundedEscapedAttribute(commandDescription)).Append('"');
        }

        builder.Append(">\n");
        var content = body ?? string.Empty;
        if (content.Length == 0)
        {
            content = state == "completed" ? "(no output)" : state == "error" ? "Background job failed." : "Background job cancelled.";
        }

        builder.Append(HarnessMarkers.Defuse(content)).Append("\n</background-result>");
        return builder.ToString();
    }

    private const int MaxReceiptCommandBytes = 4 * 1024;

    private static string BoundedEscapedAttribute(string value)
    {
        var full = EscapeAttribute(value);
        if (OutputText.ByteCount(full) <= MaxReceiptCommandBytes)
        {
            return full;
        }

        // Bound the escaped text, not the raw command: markup characters expand up to six bytes each.
        var budget = MaxReceiptCommandBytes - 3;
        var builder = new StringBuilder(MaxReceiptCommandBytes);
        var used = 0;
        for (var index = 0; index < value.Length;)
        {
            var c = value[index];
            var escape = c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\r' or '\n' => " ",
                _ => null,
            };
            var consumed = escape is null
                && char.IsHighSurrogate(c)
                && index + 1 < value.Length
                && char.IsLowSurrogate(value[index + 1])
                    ? 2
                    : 1;
            var bytes = escape is not null ? escape.Length : OutputText.ByteCount(value.AsSpan(index, consumed));
            if (used + bytes > budget)
            {
                break;
            }

            if (escape is not null)
            {
                builder.Append(escape);
            }
            else
            {
                builder.Append(value.AsSpan(index, consumed));
            }

            used += bytes;
            index += consumed;
        }

        builder.Append('…');
        return builder.ToString();
    }

    private static string EscapeAttribute(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            builder.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\r' or '\n' => ' ',
                _ => c,
            });
        }

        return builder.ToString();
    }

    private static bool InScope(Job job, string sessionId, string ownerSessionId) =>
        string.Equals(job.SessionId, sessionId, StringComparison.Ordinal)
        || (string.Equals(sessionId, ownerSessionId, StringComparison.Ordinal)
            && string.Equals(job.OwnerSessionId, ownerSessionId, StringComparison.Ordinal));

    /// <summary>Snapshots of every tracked job owned by <paramref name="ownerSessionId"/>, oldest first; for a reopened view.</summary>
    public IReadOnlyList<BackgroundJobSnapshot> SnapshotJobs(string ownerSessionId)
    {
        lock (gate)
        {
            List<BackgroundJobSnapshot>? list = null;
            foreach (var job in jobs.Values)
            {
                if (!job.Exposed
                    || !string.Equals(job.OwnerSessionId, ownerSessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (job.State == BackgroundJobState.Running)
                {
                    (list ??= []).Add(RunningSnapshot(job));
                }
                else if (job.Snapshot is { } settled)
                {
                    // A settled job stays in the map until its receipt delivery finishes; a tab reopened in that window
                    // must still see it, since the Started/Finished events already passed its empty sink.
                    (list ??= []).Add(settled);
                }
            }

            if (list is null)
            {
                return [];
            }

            // The map's enumeration order is not start order (a settled job leaves the map and a new one reuses its slot),
            // so the snapshots are ordered here: a reopened view seeds its start sequence from this list.
            list.Sort(static (left, right) =>
            {
                var byStart = left.StartedAt.CompareTo(right.StartedAt);
                return byStart != 0 ? byStart : string.CompareOrdinal(left.Id, right.Id);
            });
            return list;
        }
    }

    /// <summary>True while the exact job id is live in this tracker; used to skip restart recovery for a live job.</summary>
    public bool IsLive(string jobId)
    {
        lock (gate)
        {
            return jobs.ContainsKey(jobId);
        }
    }

    public BackgroundJobCancelOutcome Cancel(string sessionId, string ownerSessionId, string jobId)
    {
        Job? victim = null;
        BackgroundJobCancelOutcome outcome;
        lock (gate)
        {
            if (!jobs.TryGetValue(jobId, out var job) || !job.Exposed || !InScope(job, sessionId, ownerSessionId))
            {
                return BackgroundJobCancelOutcome.Missing;
            }

            if (job.State != BackgroundJobState.Running)
            {
                outcome = BackgroundJobCancelOutcome.Finished;
            }
            else
            {
                job.CancellationRequested = true;
                job.SuppressDelivery = true;
                victim = job;
                outcome = BackgroundJobCancelOutcome.Cancelled;
            }
        }

        if (victim is not null)
        {
            CancelJob(victim);
        }

        return outcome;
    }

    private static void CancelJob(Job job)
    {
        try
        {
            job.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The job settled and disposed its token just as the cancellation was being issued; it is already finished.
        }
        catch (AggregateException exception)
        {
            // One cancellation callback throwing must not leave the remaining jobs of the stop request running.
            ForgeLog.Warn("background-job", $"cancellation callback failed for '{job.Id}': {exception.Message}");
        }
    }

    public bool HasOutstanding(string sessionId)
    {
        lock (gate)
        {
            foreach (var job in jobs.Values)
            {
                if (job.Exposed
                    && (string.Equals(job.SessionId, sessionId, StringComparison.Ordinal)
                        || string.Equals(job.OwnerSessionId, sessionId, StringComparison.Ordinal)))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public bool HasAnyOutstanding
    {
        get
        {
            lock (gate)
            {
                foreach (var job in jobs.Values)
                {
                    if (job.Exposed)
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }

    /// <summary>One line per running job in the scope, for a background receipt's still-running list.</summary>
    public IReadOnlyList<string> RunningLines(string sessionId, string ownerSessionId)
    {
        List<string>? lines = null;
        lock (gate)
        {
            foreach (var job in jobs.Values)
            {
                if (!job.Exposed || job.State != BackgroundJobState.Running || !InScope(job, sessionId, ownerSessionId))
                {
                    continue;
                }

                lines ??= [];
                lines.Add(job.Kind == BackgroundJobKinds.Shell
                    ? $"- shell ({job.Id}): {CleanCommand(job.Description)}"
                    : $"- Code Mode script ({job.Id})");
            }
        }

        return lines ?? (IReadOnlyList<string>)[];
    }

    public string? CompactionMetadata(string sessionId)
    {
        List<Job>? running = null;
        lock (gate)
        {
            foreach (var job in jobs.Values)
            {
                if (!job.Exposed || job.State != BackgroundJobState.Running)
                {
                    continue;
                }

                if (!string.Equals(job.SessionId, sessionId, StringComparison.Ordinal)
                    || job.Kind is not (BackgroundJobKinds.Shell or BackgroundJobKinds.CodeMode))
                {
                    continue;
                }

                (running ??= []).Add(job);
                if (running.Count == MaxMetadataJobs)
                {
                    break;
                }
            }
        }

        if (running is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("background");
            foreach (var job in running)
            {
                writer.WriteStartObject();
                writer.WriteString("kind", job.Kind);
                if (job.Kind == BackgroundJobKinds.Shell)
                {
                    writer.WriteString("shellID", job.Id);
                    writer.WriteString("command", CleanCommand(job.Description));
                }
                else
                {
                    writer.WriteString("jobID", job.Id);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string CleanCommand(string command)
    {
        var cleaned = string.Join(' ', command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return cleaned.Length <= MaxCommandChars ? cleaned : string.Concat(cleaned.AsSpan(0, MaxCommandChars - 1), "…");
    }

    public int Stop(string? ownerSessionId, bool deliver)
    {
        List<Job> victims = [];
        lock (gate)
        {
            foreach (var job in jobs.Values)
            {
                if (job.State != BackgroundJobState.Running
                    || (ownerSessionId is not null
                        && !string.Equals(job.OwnerSessionId, ownerSessionId, StringComparison.Ordinal)
                        && !string.Equals(job.SessionId, ownerSessionId, StringComparison.Ordinal)))
                {
                    continue;
                }

                if (!deliver)
                {
                    // A stop with no receipt is the runtime going away: the row stays so the next startup runs the work again.
                    job.KeepRecord = true;
                }

                job.CancellationRequested = true;
                victims.Add(job);
            }
        }

        var stopped = 0;
        foreach (var job in victims)
        {
            CancelJob(job);
            stopped++;
        }

        return stopped;
    }

    public void Dispose()
    {
        List<Job> remaining = [];
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            foreach (var job in jobs.Values)
            {
                if (job.State == BackgroundJobState.Running)
                {
                    job.CancellationRequested = true;
                    job.KeepRecord = true;
                    remaining.Add(job);
                }
            }

            jobs.Clear();
        }

        foreach (var job in remaining)
        {
            CancelJob(job);
        }
    }

    private sealed class ScopedSink(
        BackgroundJobTracker tracker,
        string sessionId,
        string ownerSessionId,
        string? agentId) : IBackgroundJobSink
    {
        public Task<BackgroundJobHandle> StartAsync(
            string kind,
            string description,
            BackgroundJobLaunch launch,
            Func<Action<string>, CancellationToken, Task<BackgroundJobResult>> run) =>
            tracker.StartAsync(sessionId, ownerSessionId, agentId, kind, description, launch, run);

        public BackgroundJobCancelOutcome Cancel(string jobId) =>
            tracker.Cancel(sessionId, ownerSessionId, jobId);
    }

    internal sealed class Job(BackgroundJobRecord record, CancellationTokenSource cancellation)
    {
        public BackgroundJobRecord Record { get; } = record;

        public string Id => Record.Id;

        public string Kind => Record.Kind;

        public string Description => Record.Description;

        public string SessionId => Record.SessionId;

        public string OwnerSessionId => Record.OwnerSessionId;

        public string? AgentId => Record.AgentId;

        public string? CallId => Record.CallId;

        public bool Exposed { get; set; }

        public bool CancellationRequested { get; set; }

        public long StartedAt { get; } = Stopwatch.GetTimestamp();

        public CancellationTokenSource Cancellation { get; } = cancellation;

        public BackgroundJobState State { get; set; }

        public BackgroundJobResult? Result { get; set; }

        public BackgroundJobSnapshot? Snapshot { get; set; }

        public string? Tail { get; set; }

        /// <summary>Cancelled because the caller stopped it: no receipt, and the stored row is removed.</summary>
        public bool SuppressDelivery { get; set; }

        /// <summary>Cancelled because the runtime is going away: no receipt, and the stored row stays for the next startup.</summary>
        public bool KeepRecord { get; set; }
    }
}
