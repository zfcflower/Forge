using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Abstractions.Logging;

namespace Forge.Core.Agents;

/// <summary>
/// Tracks background shell and Code Mode jobs of one host, delivers each completed result as a
/// <c>&lt;background-result&gt;</c> receipt and lists the running ones in compaction metadata. A <c>wait</c> call claims a
/// job that settles while it holds it, so that job's result returns inline and its receipt is not sent a second time.
/// </summary>
internal sealed class BackgroundJobTracker : IDisposable
{
    private const int MaxMetadataJobs = 20;
    private const int MaxCommandChars = 200;
    private const int MaxJobsPerOwner = 16;

    private readonly Lock gate = new();
    private readonly Dictionary<string, Job> jobs = new(StringComparer.Ordinal);
    private readonly Action<AgentEvent>? events;
    private readonly Func<string, ChatMessage, ValueTask> deliver;
    private readonly IBackgroundJobStore? store;
    private readonly IToolOutputStore? outputs;
    private readonly OutputBudget budget;
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long sequence;
    private bool disposed;

    public BackgroundJobTracker(
        Action<AgentEvent>? events,
        Func<string, ChatMessage, ValueTask> deliver,
        IBackgroundJobStore? store,
        IToolOutputStore? outputs,
        OutputBudget budget)
    {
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
        Func<CancellationToken, Task<BackgroundJobResult>> run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var id = string.Concat(kind, "-", Interlocked.Increment(ref sequence).ToString(CultureInfo.InvariantCulture));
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
                    DateTimeOffset.UtcNow),
                new CancellationTokenSource());
            jobs[id] = job;
            SignalChangedLocked();
        }

        if (store is not null)
        {
            try
            {
                await store.AddBackgroundJobAsync(job.Record, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                lock (gate)
                {
                    // A wait that started while the row was being written already holds this Job: settle it instead of
                    // leaving it Running with no run left to ever complete it.
                    job.Result = new BackgroundJobResult(
                        true,
                        job.Kind == BackgroundJobKinds.Shell ? "Command cancelled." : "Script cancelled.");
                    job.State = BackgroundJobState.Cancelled;
                    job.Snapshot = Snapshot(job, BackgroundJobState.Cancelled, job.Result);
                    job.SuppressDelivery = true;
                    job.DeliveryStarted = true;
                    if (jobs.TryGetValue(id, out var current) && ReferenceEquals(current, job))
                    {
                        jobs.Remove(id);
                    }

                    SignalChangedLocked();
                }

                job.Cancellation.Dispose();
                throw;
            }
        }

        Emit(new AgentBackgroundJobStarted(agentId ?? "root", id, kind, description, sessionId));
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

    private async Task RunAsync(Job job, Func<CancellationToken, Task<BackgroundJobResult>> run)
    {
        try
        {
            BackgroundJobResult result;
            BackgroundJobState state;
            try
            {
                result = await run(job.Cancellation.Token).ConfigureAwait(false);
                state = job.Cancellation.IsCancellationRequested
                    ? BackgroundJobState.Cancelled
                    : result.IsError ? BackgroundJobState.Error : BackgroundJobState.Completed;
            }
            catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
            {
                result = new BackgroundJobResult(true, job.Kind == BackgroundJobKinds.Shell ? "Command cancelled." : "Script cancelled.");
                state = BackgroundJobState.Cancelled;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                result = new BackgroundJobResult(true, exception.Message);
                state = BackgroundJobState.Error;
            }

            if (!result.SelfBounded && result.Body is { } body && OutputText.Exceeds(body, budget.InlineBytes, budget.MaxLines))
            {
                result = result with
                {
                    Body = await SpillNote.SpillTextAsync(body, budget, outputs, CancellationToken.None)
                        .ConfigureAwait(false),
                };
            }

            Emit(new AgentBackgroundJobFinished(
                job.AgentId ?? "root", job.Id, job.Kind, state is BackgroundJobState.Error or BackgroundJobState.Cancelled, job.Description));

            var snapshot = Snapshot(job, state, result);
            bool deliverNow;
            bool suppressDelivery;
            lock (gate)
            {
                job.State = state;
                job.Result = result;
                job.Snapshot = snapshot;
                suppressDelivery = job.SuppressDelivery;
                deliverNow = job.Waiters == 0 && !job.WaitClaimed && !suppressDelivery && !job.DeliveryStarted;
                if (deliverNow)
                {
                    job.DeliveryStarted = true;
                }

                SignalChangedLocked();
            }

            if (deliverNow)
            {
                // The stored row outlives a failed delivery so the next resume reports the result as restart-cancelled
                // instead of forgetting it entirely.
                if (await DeliverAsync(job, snapshot).ConfigureAwait(false))
                {
                    await RemoveStoredRowAsync(job).ConfigureAwait(false);
                }
            }
            else if (suppressDelivery)
            {
                await RemoveStoredRowAsync(job).ConfigureAwait(false);
            }
        }
        finally
        {
            // Keep the job registered until its receipt delivery attempt finished: HasOutstanding/CompactionMetadata/Stop
            // must still see it, and a host reload must not swap out the tracker while its result is on the way. A wait
            // that already holds this job keeps its own snapshot reference after the entry is removed.
            lock (gate)
            {
                if (jobs.TryGetValue(job.Id, out var current) && ReferenceEquals(current, job))
                {
                    jobs.Remove(job.Id);
                    SignalChangedLocked();
                }
            }

            job.Cancellation.Dispose();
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

    private async Task RemoveStoredRowsAsync(IReadOnlyList<Job> jobs)
    {
        foreach (var job in jobs)
        {
            await RemoveStoredRowAsync(job).ConfigureAwait(false);
        }
    }

    private async Task<BackgroundJobWaitResult> WaitCoreAsync(
        List<Job> watched,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var finished = new List<BackgroundJobSnapshot>();
        var claimed = new List<Job>();
        try
        {
            while (true)
            {
                BackgroundJobWaitResult? immediate = null;
                Task changedTask = Task.CompletedTask;
                lock (gate)
                {
                    var running = false;
                    foreach (var job in watched)
                    {
                        if (job.State == BackgroundJobState.Running)
                        {
                            running = true;
                            continue;
                        }

                        if (!job.WaitClaimed)
                        {
                            job.WaitClaimed = true;
                            claimed.Add(job);
                            finished.Add(job.Snapshot!);
                        }
                    }

                    if (finished.Count > 0)
                    {
                        immediate = new BackgroundJobWaitResult(finished, RunningSnapshotsLocked(watched), TimedOut: false);
                    }
                    else if (!running)
                    {
                        // Another wait that shared these jobs already claimed every one that settled: this wait has nothing
                        // left to wait for, and neither a receipt nor the other call's result belongs to it.
                        immediate = new BackgroundJobWaitResult([], [], TimedOut: false);
                    }
                    else
                    {
                        changedTask = changed.Task;
                    }
                }

                if (immediate is not null)
                {
                    return await FinishWaitAsync(claimed, immediate).ConfigureAwait(false);
                }

                try
                {
                    await changedTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // The wait budget ran out; report finished jobs that raced the timeout and every job still running.
                    lock (gate)
                    {
                        foreach (var job in watched)
                        {
                            if (job.State != BackgroundJobState.Running && !job.WaitClaimed)
                            {
                                job.WaitClaimed = true;
                                claimed.Add(job);
                                finished.Add(job.Snapshot!);
                            }
                        }

                        var running = RunningSnapshotsLocked(watched);
                        immediate = finished.Count > 0
                            ? new BackgroundJobWaitResult(finished, running, TimedOut: false)
                            : running.Count > 0
                                ? new BackgroundJobWaitResult([], running, TimedOut: true)
                                : new BackgroundJobWaitResult([], [], TimedOut: false);
                    }

                    return await FinishWaitAsync(claimed, immediate).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            List<Job> orphaned = [];
            lock (gate)
            {
                foreach (var job in watched)
                {
                    if (job.Waiters > 0)
                    {
                        job.Waiters--;
                    }

                    // A job that settled while this wait held it, but whose result the caller never received (its token
                    // cancelled the wait between settlement and claim), still owes its receipt: deliver it once now.
                    if (job.State != BackgroundJobState.Running
                        && !job.WaitClaimed
                        && !job.DeliveryStarted
                        && !job.SuppressDelivery
                        && job.Waiters == 0
                        && job.Snapshot is { } snapshot)
                    {
                        job.WaitClaimed = true;
                        job.DeliveryStarted = true;
                        orphaned.Add(job);
                    }
                }
            }

            foreach (var job in orphaned)
            {
                if (await DeliverAsync(job, job.Snapshot!).ConfigureAwait(false))
                {
                    await RemoveStoredRowAsync(job).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<BackgroundJobWaitResult> FinishWaitAsync(
        IReadOnlyList<Job> claimed,
        BackgroundJobWaitResult result)
    {
        // A job claimed by wait returns inline, so this is its one delivery: only after the claim succeeds may its stored
        // row go. A store failure is logged and leaves a row restart recovery can report instead of forgetting it.
        await RemoveStoredRowsAsync(claimed).ConfigureAwait(false);
        return result;
    }

    private static BackgroundJobSnapshot Snapshot(Job job, BackgroundJobState state, BackgroundJobResult result)
    {
        var body = result.Body ?? string.Empty;
        if (!string.IsNullOrEmpty(result.Footer))
        {
            body = body.Length == 0 ? result.Footer : body + "\n\n" + result.Footer;
        }

        return new BackgroundJobSnapshot(job.Id, job.Kind, job.Description, state, Stopwatch.GetElapsedTime(job.StartedAt), body);
    }

    private static BackgroundJobSnapshot RunningSnapshot(Job job) =>
        new(job.Id, job.Kind, job.Description, BackgroundJobState.Running, Stopwatch.GetElapsedTime(job.StartedAt));

    private static IReadOnlyList<BackgroundJobSnapshot> RunningSnapshotsLocked(List<Job> watched)
    {
        List<BackgroundJobSnapshot>? running = null;
        foreach (var job in watched)
        {
            if (job.State == BackgroundJobState.Running)
            {
                (running ??= []).Add(RunningSnapshot(job));
            }
        }

        return running ?? (IReadOnlyList<BackgroundJobSnapshot>)[];
    }

    private static string RenderReceipt(Job job, BackgroundJobSnapshot snapshot)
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

    /// <summary>OpenCode's synthetic labels: a shell result carries its command, a script result the word Script.</summary>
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

    private void SignalChangedLocked()
    {
        var previous = changed;
        changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    private static bool InScope(Job job, string sessionId, string ownerSessionId) =>
        string.Equals(job.SessionId, sessionId, StringComparison.Ordinal)
        || (string.Equals(sessionId, ownerSessionId, StringComparison.Ordinal)
            && string.Equals(job.OwnerSessionId, ownerSessionId, StringComparison.Ordinal));

    public IReadOnlyList<BackgroundJobSnapshot> Running(string sessionId, string ownerSessionId)
    {
        lock (gate)
        {
            List<BackgroundJobSnapshot>? running = null;
            foreach (var job in jobs.Values)
            {
                if (job.State == BackgroundJobState.Running && InScope(job, sessionId, ownerSessionId))
                {
                    (running ??= []).Add(RunningSnapshot(job));
                }
            }

            return running ?? (IReadOnlyList<BackgroundJobSnapshot>)[];
        }
    }

    public Task<BackgroundJobWaitResult> WaitAsync(string sessionId, string ownerSessionId, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        List<Job> watched;
        lock (gate)
        {
            watched = [];
            foreach (var job in jobs.Values)
            {
                if (job.State == BackgroundJobState.Running && InScope(job, sessionId, ownerSessionId))
                {
                    job.Waiters++;
                    watched.Add(job);
                }
            }
        }

        return watched.Count == 0
            ? Task.FromResult(new BackgroundJobWaitResult([], [], TimedOut: false))
            : WaitCoreAsync(watched, timeout, ct);
    }

    public BackgroundJobCancelOutcome Cancel(string sessionId, string ownerSessionId, string jobId)
    {
        Job? victim = null;
        BackgroundJobCancelOutcome outcome;
        lock (gate)
        {
            if (!jobs.TryGetValue(jobId, out var job) || !InScope(job, sessionId, ownerSessionId))
            {
                return BackgroundJobCancelOutcome.Missing;
            }

            if (job.State != BackgroundJobState.Running)
            {
                outcome = BackgroundJobCancelOutcome.Finished;
            }
            else
            {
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
                if (string.Equals(job.SessionId, sessionId, StringComparison.Ordinal)
                    || string.Equals(job.OwnerSessionId, sessionId, StringComparison.Ordinal))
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
                return jobs.Count > 0;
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
                if (job.State != BackgroundJobState.Running || !InScope(job, sessionId, ownerSessionId))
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
                if (job.State != BackgroundJobState.Running)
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
                if (ownerSessionId is not null
                    && !string.Equals(job.OwnerSessionId, ownerSessionId, StringComparison.Ordinal)
                    && !string.Equals(job.SessionId, ownerSessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!deliver)
                {
                    job.SuppressDelivery = true;
                }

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
        List<Job> remaining;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            foreach (var job in jobs.Values)
            {
                job.SuppressDelivery = true;
            }

            remaining = [.. jobs.Values];
            jobs.Clear();
            SignalChangedLocked();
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
        public Task<BackgroundJobHandle> StartAsync(string kind, string description, Func<CancellationToken, Task<BackgroundJobResult>> run) =>
            tracker.StartAsync(sessionId, ownerSessionId, agentId, kind, description, run);

        public IReadOnlyList<BackgroundJobSnapshot> Running() =>
            tracker.Running(sessionId, ownerSessionId);

        public Task<BackgroundJobWaitResult> WaitAsync(TimeSpan timeout, CancellationToken ct) =>
            tracker.WaitAsync(sessionId, ownerSessionId, timeout, ct);

        public BackgroundJobCancelOutcome Cancel(string jobId) =>
            tracker.Cancel(sessionId, ownerSessionId, jobId);
    }

    private sealed class Job(BackgroundJobRecord record, CancellationTokenSource cancellation)
    {
        public BackgroundJobRecord Record { get; } = record;

        public string Id => Record.Id;

        public string Kind => Record.Kind;

        public string Description => Record.Description;

        public string SessionId => Record.SessionId;

        public string OwnerSessionId => Record.OwnerSessionId;

        public string? AgentId => Record.AgentId;

        public long StartedAt { get; } = Stopwatch.GetTimestamp();

        public CancellationTokenSource Cancellation { get; } = cancellation;

        public BackgroundJobState State { get; set; }

        public BackgroundJobResult? Result { get; set; }

        public BackgroundJobSnapshot? Snapshot { get; set; }

        public int Waiters { get; set; }

        public bool WaitClaimed { get; set; }

        public bool DeliveryStarted { get; set; }

        public bool SuppressDelivery { get; set; }
    }
}
