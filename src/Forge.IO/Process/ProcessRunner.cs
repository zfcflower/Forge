using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.IO.Tools;

namespace Forge.IO;

/// <summary>
/// Starts one process and captures both output streams as bytes, with a hard cap per stream, a wall clock bound, and a
/// killed process tree when the bound is hit. Output above a cap is counted and dropped while still being read, so a child
/// that writes a gigabyte neither grows this process's heap nor blocks on a full pipe; the bytes are decoded once at the end.
/// <para>A start failure (a missing executable, a missing working directory, an access denial) is a result ending in
/// <see cref="ProcessEndReason.NotStarted"/> with the reason in <see cref="ProcessResult.Stderr"/>, not an exception: callers of this
/// class are tool implementations that must answer the model with an error result instead of unwinding the agent loop.
/// Cancellation is the one exception that escapes, and only after the process tree is gone; a timeout returns
/// <see cref="ProcessEndReason.TimedOut"/> with whatever output was captured. A run that ends in the same instant its
/// timeout fires is reported as timed out, because “was the kill too late or exactly on time” has no observable answer.</para>
/// <para>Standard input is redirected and closed as soon as the process starts: a command that waits for input ends at
/// once instead of hanging until the timeout, which is what an agent's non-interactive call must do.</para>
/// </summary>
public sealed class ProcessRunner : IProcessRunner, IDisposable
{
    /// <summary>The exit code of a run that never started (<see cref="ProcessEndReason.NotStarted"/>) or whose exit code could
    /// not be read. Only the end reason tells a start failure apart from a process that really exited with <c>-1</c>.</summary>
    public const int StartFailedExitCode = -1;

    private const int ReadChunkBytes = 64 * 1024;
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PumpGrace = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PumpCancelGrace = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Repository-location and discovery variables never inherited by a child: each one would point git at a repository,
    /// index, object store or discovery boundary other than the working directory's. The list is deliberately the same as
    /// <c>GitCli</c>'s (that class cannot be referenced from here — the dependency runs the other way) so a <c>shell</c>
    /// command running git sees the worktree, not the harness that launched Forge. A caller that needs one of them passes
    /// it explicitly through <see cref="ProcessRequest.Environment"/>, which is applied afterwards.
    /// </summary>
    private static readonly string[] InheritedRepositoryVariables =
    [
        "GIT_DIR",
        "GIT_WORK_TREE",
        "GIT_COMMON_DIR",
        "GIT_INDEX_FILE",
        "GIT_OBJECT_DIRECTORY",
        "GIT_ALTERNATE_OBJECT_DIRECTORIES",
        "GIT_NAMESPACE",
        "GIT_PREFIX",
        "GIT_CEILING_DIRECTORIES",
        "GIT_DISCOVERY_ACROSS_FILESYSTEM",
    ];

    private readonly SemaphoreSlim gate;

    /// <summary>A runner that lets <see cref="ToolOptions.Default"/>'s number of processes run at once.</summary>
    public ProcessRunner()
        : this(ToolOptions.Default.MaxConcurrentProcesses)
    {
    }

    /// <summary>A runner with its own process-wide concurrency bound.</summary>
    /// <param name="maxConcurrentProcesses">How many runs may be in flight; the rest wait, and the wait counts as duration.</param>
    public ProcessRunner(int maxConcurrentProcesses)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentProcesses, 1);
        gate = new SemaphoreSlim(maxConcurrentProcesses, maxConcurrentProcesses);
    }

    /// <inheritdoc />
    public async Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Started before the gate so the duration a caller sees includes time spent queued behind other processes.
        var stopwatch = Stopwatch.StartNew();
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunAsync(request, stopwatch, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Releases the concurrency gate. The gate is waited on asynchronously only, so this frees no kernel
    /// resource by itself; it exists so an owner with a discrete lifetime (a test fixture, a tool set built per run) can
    /// close the runner explicitly instead of relying on the process outliving it.</summary>
    public void Dispose() => gate.Dispose();

    private static async Task<ProcessResult> RunAsync(ProcessRequest request, Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        Process process;
        try
        {
            process = Process.Start(CreateStartInfo(request))
                ?? throw new InvalidOperationException($"'{request.FileName}' did not start.");
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException
            or ArgumentException or NotSupportedException or IOException)
        {
            return StartFailure(request, exception, stopwatch);
        }

        var stdout = new ProcessOutputCollector(request.MaxStdoutBytes);
        var stderr = new ProcessOutputCollector(request.MaxStderrBytes);
        using (process)
        using (var pumpStop = new CancellationTokenSource())
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            CloseInput(process);
            // Process.Dispose leaves a redirected stream the caller has read open, and on Windows its overlapped pipe handle
            // roots itself once read, so it is never finalized either: the run disposes both.
            using var stdoutPipe = process.StandardOutput;
            using var stderrPipe = process.StandardError;

            if (request.Timeout != Timeout.InfiniteTimeSpan)
            {
                // A zero or negative bound means "do not wait"; CancelAfter rejects anything below -1 ms.
                linked.CancelAfter(request.Timeout > TimeSpan.Zero ? request.Timeout : TimeSpan.Zero);
            }

            using var tail = request.OnOutput is { } onOutput
                ? new ProcessOutputTail(onOutput, request.OutputTailChars, request.OutputInterval)
                : null;
            using var fullOut = FullOutputSink.Create(request.StdoutOutputPath, request.FullOutputMaxBytes, request.MaxStdoutBytes);
            using var fullErr = FullOutputSink.Create(request.StderrOutputPath, request.FullOutputMaxBytes, request.MaxStderrBytes);
            var pumps = Task.WhenAll(
                PumpAsync(process.StandardOutput.BaseStream, stdout, fullOut, tail, pumpStop.Token),
                PumpAsync(process.StandardError.BaseStream, stderr, fullErr, tail, pumpStop.Token));
            // The registration kills the tree as soon as the timeout or the caller fires, which also unblocks a wait that
            // is already in progress; the wait below then reports the cancellation.
            using var killOnCancel = linked.Token.Register(static state => TryKill((Process)state!), process);

            var killed = false;
            ProcessExitStatus? status = null;
            try
            {
                // The handle, not the Process, is what reports the signal on POSIX: an exit code alone cannot tell a
                // SIGKILL from a program that exited with 137. Cancellation is the same as before - the registration above
                // has already killed the tree by the time this throws.
                status = await process.SafeHandle.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                killed = true;
            }

            // The registration can kill the process before WaitForExitAsync observes the token, so the token decides.
            killed |= linked.IsCancellationRequested;
            if (killed)
            {
                // Wait until the exit is really visible; the tree kill was already requested above.
                TryKill(process);
                status = await WaitForExitQuietlyAsync(process, ExitGrace).ConfigureAwait(false) ?? status;
            }

            // A child that leaves a grandchild holding the pipe keeps stdout open past its own exit; the grace period is
            // what stops that from hanging the tool call. When a pump did outlive both budgets its collector is abandoned
            // first: that stops the pump from writing into the buffer, which is what makes returning the pooled array safe
            // even though the pump task may still be unwinding.
            var pumpsDone = await FinishPumpsAsync(pumps, pumpStop).ConfigureAwait(false);

            // A pump that ended on a read error saw output it never captured: the result says so instead of reporting a short
            // stream as the whole of it. An abandoned pump is not read here - its task is still unwinding, and a timeout or a
            // signal already tells the caller the run did not end by itself.
            var stdoutIncomplete = pumpsDone && pumps.Result[0] == PumpEnd.ReadError;
            var stderrIncomplete = pumpsDone && pumps.Result[1] == PumpEnd.ReadError;

            try
            {
                var capturedOut = stdout.Capture();
                var capturedError = stderr.Capture();
                if (!pumpsDone)
                {
                    stdout.Abandon();
                    stderr.Abandon();
                }

                // The caller's cancellation wins over the timeout: after the tree is gone the call is simply cancelled.
                // FullOutputSink.Dispose removes any file it opened but never delivered to a result.
                cancellationToken.ThrowIfCancellationRequested();

                var exitCode = status?.ExitCode ?? ExitCodeOf(process);
                var stdoutFile = fullOut?.Capture();
                if (stdoutIncomplete && stdoutFile is not null)
                {
                    stdoutFile = stdoutFile with { Complete = false };
                }

                var stderrFile = fullErr?.Capture();
                if (stderrIncomplete && stderrFile is not null)
                {
                    stderrFile = stderrFile with { Complete = false };
                }

                return new ProcessResult(
                    exitCode,
                    capturedOut.Text,
                    capturedError.Text,
                    capturedOut.TotalBytes,
                    capturedError.TotalBytes,
                    capturedOut.Truncated,
                    capturedError.Truncated,
                    killed ? ProcessEndReason.TimedOut : ProcessEndReason.Exited,
                    stopwatch.Elapsed,
                    status?.Signal,
                    stdoutIncomplete,
                    stderrIncomplete,
                    stdoutFile,
                    stderrFile);
            }
            finally
            {
                stdout.Release();
                stderr.Release();
            }
        }
    }

    private static ProcessStartInfo CreateStartInfo(ProcessRequest request)
    {
        var info = new ProcessStartInfo
        {
            FileName = request.FileName,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (var argument in request.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var name in InheritedRepositoryVariables)
        {
            info.Environment.Remove(name);
        }

        if (request.Environment is { } environment)
        {
            foreach (var pair in environment)
            {
                if (pair.Value is null)
                {
                    info.Environment.Remove(pair.Key);
                }
                else
                {
                    info.Environment[pair.Key] = pair.Value;
                }
            }
        }

        return info;
    }

    private static void CloseInput(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException or NotSupportedException)
        {
            // The child is ending; a stdin that will not close ends with its process.
        }
    }

    private static ProcessResult StartFailure(ProcessRequest request, Exception exception, Stopwatch stopwatch)
    {
        var message = $"Could not start '{request.FileName}': {exception.Message}";
        return new ProcessResult(
            StartFailedExitCode,
            string.Empty,
            message,
            0,
            Encoding.UTF8.GetByteCount(message),
            StdoutTruncated: false,
            StderrTruncated: false,
            ProcessEndReason.NotStarted,
            stopwatch.Elapsed);
    }

    /// <summary>Reads a stream to its end into <paramref name="capture"/>; never throws, because a killed process makes the
    /// pipe fail in platform specific ways and a failed pump must not turn into a failed tool call. It reports how it ended, so
    /// a read error can be told apart from end of stream (see <see cref="ProcessResult.StdoutIncomplete"/>) instead of being
    /// lost in a short capture that looks complete.</summary>
    private static async Task<PumpEnd> PumpAsync(
        Stream stream,
        ProcessOutputCollector capture,
        FullOutputSink? full,
        ProcessOutputTail? tail,
        CancellationToken cancellationToken)
    {
        var decoder = tail is null ? null : ProcessTextDecoding.CreateDecoder();
        var buffer = ArrayPool<byte>.Shared.Rent(ReadChunkBytes);
        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(0, ReadChunkBytes), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return PumpEnd.Stopped;
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException
                    or InvalidOperationException or NotSupportedException)
                {
                    return PumpEnd.ReadError;
                }

                if (read == 0)
                {
                    return PumpEnd.EndOfStream;
                }

                capture.Append(buffer.AsSpan(0, read));
                full?.Append(buffer.AsSpan(0, read));
                tail?.Append(decoder!, buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// One stream's complete output written to <see cref="ProcessRequest.StdoutOutputPath"/> or
    /// <see cref="ProcessRequest.StderrOutputPath"/> while the child runs, so the
    /// answer's inline cap bounds only the answer: a build log the model may later need is on disk in full, and the tool
    /// can name it. Nothing is created until the stream outgrows what the answer already carries: a command whose whole
    /// output fits inline leaves no file behind, because a path to a copy of the text the reader already has is noise. Past
    /// that point the file opens and is filled from its first byte (the bytes held while waiting are written first), and a
    /// write that fails stops the file - the run goes on, the capture still answers, and the file reports itself partial
    /// instead of pretending to be the whole output.
    /// </summary>
    private sealed class FullOutputSink : IDisposable
    {
        private readonly string path;
        private readonly int limit;
        private readonly int inlineBudget;

        /// <summary>What the answer reports, replaced on every change; a pump may outlive the run that asked for it.</summary>
        private readonly Lock gate = new();

        private FileStream? stream;
        private long written;
        private long seen;
        private byte[]? pending;
        private int pendingCount;
        private bool complete = true;
        private bool failed;
        private bool closed;
        private bool opened;
        private bool captured;

        private FullOutputSink(string path, int limit, int inlineBudget)
        {
            this.path = path;
            this.limit = limit;
            this.inlineBudget = inlineBudget;
        }

        /// <summary>The sink for one stream, or null when the caller asked for no file. <paramref name="inlineBudget"/> is
        /// what the answer itself keeps, so a stream that never reaches it needs no file.</summary>
        public static FullOutputSink? Create(string? path, int maxBytes, int inlineBudget) =>
            path is { Length: > 0 }
                ? new FullOutputSink(path, Math.Max(1, maxBytes), Math.Max(0, inlineBudget))
                : null;

        /// <summary>Writes what the stream produced, up to the ceiling; past it the file stays a prefix and says so. Below the
        /// inline budget nothing is written anywhere but a buffer, so a short stream leaves no file at all.</summary>
        public void Append(ReadOnlySpan<byte> chunk)
        {
            lock (gate)
            {
                // A pump can outlive the run (a grandchild keeps the pipe open past the wait budget), and the run has already
                // closed the file it announced. Reopening here would truncate that file, so a late write is simply dropped.
                if (failed || closed)
                {
                    return;
                }

                seen += chunk.Length;
                if (stream is null)
                {
                    if (seen <= Math.Min(inlineBudget, limit))
                    {
                        Hold(chunk);
                        return;
                    }

                    // The stream outgrew what the answer carries: the file starts here and still starts at byte zero.
                    if (!TryOpen())
                    {
                        return;
                    }

                    FlushHeld();

                    // A flush that failed closed the file for good: this chunk has nowhere to go, and the run still answers from
                    // the collector. Falling through would dereference the stream Close() just dropped.
                    if (failed || closed)
                    {
                        return;
                    }
                }

                if (written >= limit)
                {
                    // The ceiling was reached and the child is still writing: the file is a prefix by construction.
                    complete = false;
                    return;
                }

                try
                {
                    var room = (int)Math.Min(chunk.Length, limit - written);
                    stream!.Write(chunk[..room]);
                    written += room;
                    if (room < chunk.Length)
                    {
                        complete = false;
                    }
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException)
                {
                    complete = false;
                    Close();
                    ForgeLog.Info("process.fulloutput", $"stopped writing '{path}': {exception.Message}");
                }
            }
        }

        /// <summary>Keeps the bytes a stream produced before it outgrew the answer, so the file can still begin at its first
        /// byte. Bounded by the inline budget, which is the answer's own cap: a short stream costs one copy of what the answer
        /// keeps and nothing else, and while a long one crosses the budget both exist - the price of a file that starts at
        /// byte zero.</summary>
        private void Hold(ReadOnlySpan<byte> chunk)
        {
            var needed = pendingCount + chunk.Length;
            if (pending is null || pending.Length < needed)
            {
                var target = Math.Min(inlineBudget, Math.Max(needed, (pending?.Length ?? 0) * 2));
                var grown = new byte[Math.Max(target, needed)];
                pending?.AsSpan(0, pendingCount).CopyTo(grown);
                pending = grown;
            }

            chunk.CopyTo(pending.AsSpan(pendingCount));
            pendingCount += chunk.Length;
        }

        /// <summary>Writes what was held, then lets it go: the file replaces the buffer.</summary>
        private void FlushHeld()
        {
            if (pending is null || pendingCount == 0)
            {
                return;
            }

            try
            {
                var room = (int)Math.Min(pendingCount, limit - written);
                stream!.Write(pending.AsSpan(0, room));
                written += room;
                if (room < pendingCount)
                {
                    complete = false;
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException)
            {
                complete = false;
                Close();
                ForgeLog.Info("process.fulloutput", $"stopped writing '{path}': {exception.Message}");
            }

            pending = null;
            pendingCount = 0;
        }

        /// <summary>The file as the result reports it, or null when nothing was written at all.</summary>
        public FullOutputFile? Capture()
        {
            lock (gate)
            {
                Close();
                pending = null;
                pendingCount = 0;
                if (written == 0)
                {
                    if (opened)
                    {
                        TryDeleteUncaptured();
                        opened = false;
                    }

                    return null;
                }

                captured = true;
                return new FullOutputFile(path, written, complete);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                Close();
                if (!captured && opened)
                {
                    TryDeleteUncaptured();
                }
            }
        }

        private void TryDeleteUncaptured()
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                ForgeLog.Warn("process.fulloutput", $"could not remove uncaptured output '{path}': {exception.Message}");
            }
        }

        private bool TryOpen()
        {
            try
            {
                if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
                {
                    Directory.CreateDirectory(directory);
                }

                stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 64 * 1024);
                opened = true;
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException
                or ArgumentException)
            {
                // No file is a degraded answer, not a failed run: the capture still answers and the caller simply has no path
                // to print. Tried once, not per chunk, and reported where the rest of the process failures are.
                failed = true;
                ForgeLog.Info("process.fulloutput", $"could not create '{path}': {exception.Message}");
                return false;
            }
        }

        /// <summary>Closes the file for good: a late write from a straggling pump then has nowhere to go instead of reopening it.</summary>
        private void Close()
        {
            closed = true;
            var open = stream;
            stream = null;
            if (open is null)
            {
                return;
            }

            try
            {
                open.Flush();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                complete = false;
                ForgeLog.Info("process.fulloutput", $"could not flush '{path}': {exception.Message}");
            }
            finally
            {
                try
                {
                    open.Dispose();
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException)
                {
                    complete = false;
                    ForgeLog.Info("process.fulloutput", $"could not close '{path}': {exception.Message}");
                }
            }
        }
    }

    /// <summary>How one stream's pump ended: at end of stream, on a read error, or because the run was stopped.</summary>
    private enum PumpEnd
    {
        EndOfStream,
        ReadError,
        Stopped,
    }

    /// <summary>Waits a bounded time for both pumps; on expiry cancels their reads (an orphaned grandchild can hold the
    /// pipe open forever) and waits once more. Returns false when a pump outlived both bounds.</summary>
    private static async Task<bool> FinishPumpsAsync(Task pumps, CancellationTokenSource pumpStop)
    {
        if (pumps.IsCompleted)
        {
            return true;
        }

        try
        {
            await pumps.WaitAsync(PumpGrace).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
        }

        try
        {
            pumpStop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            await pumps.WaitAsync(PumpCancelGrace).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static async Task<ProcessExitStatus?> WaitForExitQuietlyAsync(Process process, TimeSpan grace)
    {
        using var bounded = new CancellationTokenSource(grace);
        try
        {
            return await process.SafeHandle.WaitForExitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or ObjectDisposedException)
        {
            // Still running after the grace period, or never started / already disposed: the caller reports what it has.
            return null;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException
            or Win32Exception or ObjectDisposedException or AggregateException)
        {
            // The process died between the check and the kill; the caller's exit-code wait is the outcome.
        }
    }

    private static int ExitCodeOf(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return StartFailedExitCode;
        }
    }
}
