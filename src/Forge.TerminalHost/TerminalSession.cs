using System.Buffers;
using System.Threading.Channels;
using Forge.Abstractions.Logging;

namespace Forge.TerminalHost;

/// <summary>
/// One running terminal on the host side: it owns the pseudo-terminal, the reader that turns PTY output into output
/// callbacks, the serialized input writer, and the single shutdown path that drains the output, kills the whole process
/// tree and then delivers the id's exit event.
/// <para>
/// Flow control, and the invariants of this file:
/// </para>
/// <list type="bullet">
/// <item>The listener's output callback is awaited before the reader reads the PTY again, so a slow callback stops the
/// reader and the child's writes block exactly like they would on a real terminal. No byte is buffered between reads.</item>
/// <item>No byte is ever dropped while the terminal is open, and none when the shell exits on its own: its tail is
/// delivered before the exit event, bounded by <see cref="NaturalDrainWindow"/>. The only discarded output is what is
/// still unsent when the terminal is stopped or the host is closing - the reader then only drains so the console can
/// close.</item>
/// <item>One read is one callback: the buffer is 64 KiB and nothing merges or splits it, so the byte order the reader saw
/// is the byte order the sequence numbers describe.</item>
/// <item>Input is queued per terminal in a bounded channel and written by one task in order; the caller never blocks on a
/// PTY write.</item>
/// <item>A failed or timed-out callback ends the terminal instead of being swallowed: the listener is not consuming, so
/// keeping the terminal alive would only block the window and leak the process tree.</item>
/// </list>
/// </summary>
internal sealed class TerminalSession
{
    /// <summary>Size of one PTY read, and therefore of one output callback.</summary>
    internal const int ReadChunkBytes = TerminalProcessOwnership.PtyReadChunkBytes;

    /// <summary>How long one listener callback may take before the terminal treats the listener as unusable.</summary>
    private static readonly TimeSpan SendWindow = TimeSpan.FromSeconds(15);

    /// <summary>How long the reader gets to reach end of file once the tree is dead and the console is closing.</summary>
    private static readonly TimeSpan DrainWindow = TimeSpan.FromSeconds(5);

    /// <summary>How long a shell that exited on its own gets to have its remaining output delivered before the rest is
    /// dropped and logged. An explicit stop or a closing host skips this and drops at once.</summary>
    private static readonly TimeSpan NaturalDrainWindow = TimeSpan.FromSeconds(30);

    /// <summary>How many input chunks one terminal may queue before a further chunk is refused instead of growing the
    /// queue without bound. The refusal drops that chunk (a keystroke flood of over 1024 unread chunks), never part of one.</summary>
    private const int InputQueueChunks = 1024;

    private readonly ITerminalHostListener listener;
    private readonly TerminalCleanupTracker cleanup;
    private readonly TerminalStopSignal stop;
    private readonly TerminalProcessOwnership.PtyProcess process;
    private readonly Action<TerminalSession>? finished;
    private readonly Channel<byte[]> input = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(InputQueueChunks)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
    private readonly TaskCompletionSource readerFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task inputWriter;
    private readonly Thread reader;
    private readonly Lock gate = new();
    private long sequence;
    /// <summary>Set once the terminal is closing for a reason other than the shell exiting by itself: unsent output is
    /// discarded from here on. A shell's natural exit does not set it - its tail is still delivered.</summary>
    private volatile bool draining;
    private readonly TaskCompletionSource discardRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool naturalExit;
    private Task? completion;

    internal TerminalSession(
        string id,
        TerminalProcessOwnership.PtyProcess process,
        ITerminalHostListener listener,
        TerminalCleanupTracker cleanup,
        TerminalStopSignal stop,
        Action<TerminalSession>? finished = null)
    {
        Id = id;
        this.process = process;
        this.listener = listener;
        this.cleanup = cleanup;
        this.stop = stop;
        this.finished = finished;

        // A blocked read cannot be interrupted portably, and the reader must never hold a thread-pool slot while an idle
        // shell waits at its prompt: each terminal gets one dedicated background thread, which ends when the PTY reaches
        // end of file (the shell exiting, or the tree being killed).
        reader = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = "terminal-reader-" + id,
        };
        reader.Start();
        inputWriter = Task.Run(WriteInputAsync);
        _ = Task.Run(WatchAsync);
    }

    internal string Id { get; }

    /// <summary>The shell's process id, reported to the caller for its own diagnostics.</summary>
    internal int ProcessId => process.ProcessId;

    /// <summary>Completes once the terminal is over: output drained, process tree gone and the exit event delivered.
    /// Never faults.</summary>
    internal Task Completion
    {
        get
        {
            lock (gate)
            {
                return completion ??= Task.Run(RunAsync);
            }
        }
    }

    /// <summary>Queues input for the PTY. Returns <c>false</c> when the queue is full or the terminal is closing, in which
    /// case the bytes are dropped - a flood of keystrokes is not worth blocking the caller for.</summary>
    internal bool WriteInput(byte[] data) => !draining && input.Writer.TryWrite(data);

    /// <summary>Sizes the terminal. False is not an error the caller reports: the terminal may have exited in the meantime
    /// and resize answers success either way.</summary>
    internal bool Resize(int columns, int rows) => process.TryResize(columns, rows, out _);

    /// <summary>True while the shell has a live child; false after exit or when the native query cannot answer.</summary>
    internal bool HasForegroundChild() => !draining && process.HasForegroundChild();

    /// <summary>Stops the terminal and waits until it is over, including the exit event. Idempotent: every caller awaits
    /// the same single-flight shutdown.</summary>
    internal Task StopAsync()
    {
        Discard();
        return Completion;
    }

    /// <summary>Switches the output from "deliver" to "read and drop". Idempotent; also upgrades a natural-exit drain
    /// that is already running.</summary>
    private void Discard()
    {
        draining = true;
        discardRequested.TrySetResult();
    }

    private async Task WatchAsync()
    {
        // The shell exiting on its own is what starts the shutdown of a terminal nobody stopped: the reader stays blocked
        // until the console is closed, so end of file cannot be the trigger on Windows.
        try
        {
            await process.ExitCode.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // A terminal whose exit code cannot be observed is still over; the shutdown path logs what it cannot verify.
            ForgeLog.Warn("terminal.watch", $"the exit of terminal '{Id}' could not be observed: {exception.Message}", exception);
        }

        // Only the first trigger decides the mode: a stop that already started the shutdown keeps the drop semantics.
        Task run;
        lock (gate)
        {
            if (completion is null)
            {
                naturalExit = !draining;
                completion = Task.Run(RunAsync);
            }

            run = completion;
        }

        await run.ConfigureAwait(false);
    }

    private void ReadLoop()
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReadChunkBytes);
        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = process.OutputStream.Read(buffer, 0, ReadChunkBytes);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException)
                {
                    // A POSIX master reports end of file as EIO once the last slave is closed, which surfaces as an
                    // IOException; a disposed stream means the shutdown path already released the terminal.
                    read = 0;
                }

                if (read <= 0)
                {
                    break;
                }

                if (draining)
                {
                    continue;
                }

                if (!SendOutput(buffer.AsMemory(0, read)))
                {
                    // The callback could not complete, so the listener is not consuming output: keeping the terminal
                    // alive would only leak the process tree.
                    Discard();
                    _ = Completion;
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            readerFinished.TrySetResult();
        }
    }

    /// <summary>Delivers one read as one output callback. The bytes are the reader's own buffer slice; the reader waits
    /// for the callback, so the buffer outlives it and is never copied.</summary>
    private bool SendOutput(ReadOnlyMemory<byte> data)
    {
        var output = new TerminalOutput(Id, sequence, data);
        sequence++;
        if (stop.IsStopping)
        {
            return false;
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(SendWindow);
            var pending = listener.OnOutputAsync(output, deadline.Token);
            if (pending.IsCompletedSuccessfully)
            {
                pending.GetAwaiter().GetResult();
                return true;
            }

            pending.AsTask().WaitAsync(deadline.Token).GetAwaiter().GetResult();
            return true;
        }
        catch (OperationCanceledException) when (stop.IsStopping)
        {
            // The host is stopping: the callback was cancelled by the shutdown, not failed.
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("terminal.output", $"terminal '{Id}' output listener failed: {exception.Message}", exception);
            return false;
        }
    }

    private async Task SendExitAsync(int exitCode)
    {
        if (stop.IsStopping)
        {
            return;
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(SendWindow);
            var pending = listener.OnExitAsync(new TerminalExit(Id, exitCode), deadline.Token);
            if (pending.IsCompletedSuccessfully)
            {
                pending.GetAwaiter().GetResult();
                return;
            }

            await pending.AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsStopping)
        {
            // Shutdown cancelled the exit callback; not a failure.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("terminal.exit", $"terminal '{Id}' exit listener failed: {exception.Message}", exception);
        }
    }

    private async Task WriteInputAsync()
    {
        try
        {
            while (await input.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (input.Reader.TryRead(out var chunk))
                {
                    try
                    {
                        await process.InputStream.WriteAsync(chunk, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException)
                    {
                        // The shell or its terminal is gone; further input has nowhere to go.
                        ForgeLog.Warn("terminal.input", $"input to terminal '{Id}' could not be written: {exception.Message}", exception);
                        return;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // The terminal's pipe is closed or closing; the input loop ends with it, exactly as shutdown intends.
            ForgeLog.Warn("terminal.input", $"the input channel of terminal '{Id}' failed: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// The single shutdown path, in the order the contract requires: stop delivering and keep draining so the console can
    /// close, kill the whole tree, wait until the process is really gone, release the console, wait for the reader to
    /// reach end of file, and only then deliver the terminal's exit event. Every step is bounded and every step it
    /// could not verify is recorded in the cleanup tracker instead of being reported as success.
    /// </summary>
    private async Task RunAsync()
    {
        try
        {
            int exitCode;
            bool natural;
            lock (gate)
            {
                natural = naturalExit;
            }

            if (!natural)
            {
                Discard();
            }

            using var overall = new CancellationTokenSource();
            var overallDeadline = natural ? Task.Delay(NaturalDrainWindow, overall.Token) : null;

            input.Writer.TryComplete();

            // Windows requires the pseudo console's output pipe to be drained while the console is closing; the reader keeps
            // running and discarding until it sees end of file. On POSIX the same drain reaches the EIO the kernel reports
            // once the slaves are gone.
            var killProblem = process.KillTree();
            exitCode = await WaitForExitAsync().ConfigureAwait(false);

            // Now - and not before - the console may be released: closing it while a client is still attached is what the
            // ConPTY documentation warns about, and on POSIX there is nothing to release.
            var closing = Task.Run(process.CloseConsole);
            await AwaitDrainAsync(closing, overallDeadline, null).ConfigureAwait(false);
            await AwaitDrainAsync(readerFinished.Task, overallDeadline, "reach end of file").ConfigureAwait(false);
            overall.Cancel();

            await SendExitAsync(exitCode).ConfigureAwait(false);

            // A kill/sweep problem is recorded on its own merits, never gated on the exit code being unobservable. On
            // POSIX the shell's own exit code is routinely observable (128+signal, so >= 0) while the session sweep still
            // found job-control descendants that survived the kill; that residue has to reach the cleanup tracker instead
            // of being hidden behind a shell that happened to exit cleanly. WaitForExitAsync separately records a wait
            // that timed out, so a kill problem and an unobservable exit are two honest entries, not a double report.
            if (killProblem is not null)
            {
                cleanup.Record(
                    $"the process tree of terminal '{Id}' (pid {ProcessId}) could not be verified as stopped: {killProblem}");
            }
        }
        catch (Exception exception)
        {
            cleanup.Record($"terminal '{Id}' could not be closed cleanly", exception);
        }
        finally
        {
            try
            {
                process.Dispose();
            }
            catch (Exception exception)
            {
                cleanup.Record($"the pseudo-terminal of terminal '{Id}' could not be released", exception);
            }

            await AwaitInputWriterAsync().ConfigureAwait(false);
            finished?.Invoke(this);
        }
    }

    /// <summary>
    /// Waits for one shutdown step. After a natural exit the reader is still delivering the shell's tail under listener
    /// back-pressure, so the step may take as long as the listener needs - up to the overall deadline, or until a stop
    /// turns the drain into a drop. Past either, the rest of the output is dropped, logged, and the step gets
    /// <see cref="DrainWindow"/> more to finish (the reader then discards at full speed).
    /// </summary>
    private async Task AwaitDrainAsync(Task step, Task? overallDeadline, string? what)
    {
        if (overallDeadline is not null && !draining)
        {
            var first = await Task.WhenAny(step, discardRequested.Task, overallDeadline).ConfigureAwait(false);
            if (first == step)
            {
                await step.ConfigureAwait(false);
                return;
            }

            if (first == overallDeadline)
            {
                cleanup.Record(
                    $"the output of terminal '{Id}' (pid {ProcessId}) was not fully delivered within "
                    + $"{NaturalDrainWindow.TotalSeconds:0} s after its shell exited; the remaining output was dropped");
            }

            Discard();
        }

        if (what is null)
        {
            // Releasing the console is never abandoned: it is called again by Dispose, which must not race it.
            await step.ConfigureAwait(false);
            return;
        }

        try
        {
            await step.WaitAsync(DrainWindow).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            cleanup.Record(
                $"terminal '{Id}' (pid {ProcessId}) did not {what} within {DrainWindow.TotalSeconds:0} s after its "
                + "process tree was killed; the remaining output was dropped");
        }
    }

    private async Task<int> WaitForExitAsync()
    {
        try
        {
            return await process.ExitCode.WaitAsync(TerminalProcessOwnership.PtyExitWindow).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Still running after the kill: that is exactly the case the cleanup tracker exists for. Reporting a failure
            // exit code keeps the event honest instead of claiming an observed 0.
            cleanup.Record(
                $"terminal '{Id}' (pid {ProcessId}) was still running {TerminalProcessOwnership.PtyExitWindow.TotalSeconds:0} s "
                + "after its process tree was killed; the host cannot verify that the tree is gone");
            return -1;
        }
    }

    private async Task AwaitInputWriterAsync()
    {
        try
        {
            await inputWriter.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Best effort: the writer only blocks on a PTY that no longer accepts input, and it dies with the process.
            ForgeLog.Warn("terminal.input", $"the input writer of terminal '{Id}' did not finish: {exception.Message}", exception);
        }
    }
}
