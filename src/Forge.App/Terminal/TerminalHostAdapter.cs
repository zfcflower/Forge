using System.Threading.Channels;
using Forge.Abstractions;
using Forge.App.Logging;
using Forge.TerminalHost;
using ZLogger;

namespace Forge.App.Terminal;

/// <summary>
/// Bridges the app's <see cref="ITerminalHost"/> contract onto <see cref="TerminalHostService"/>. The service reports
/// output and exit through an <see cref="ITerminalHostListener"/>; this adapter turns each started terminal into an
/// <see cref="ITerminalSession"/> whose output channel carries copies of the PTY bytes and whose exit task completes
/// after the final chunk has been queued.
/// </summary>
internal sealed class TerminalHostAdapter : ITerminalHost, IAsyncDisposable
{
    private const long MaxEarlyBytes = 1024 * 1024;
    private const int MaxEarlyTerminals = 32;
    private const int OutputQueueChunks = 16;
    private const int OutputChunkBytes = 64 * 1024;

    private readonly TerminalHostService service;
    private readonly Lock gate = new();
    private readonly Dictionary<string, AdapterSession> sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EarlyTerminal> early = new(StringComparer.Ordinal);
    private long earlyBytes;
    private int disposed;

    public TerminalHostAdapter()
    {
        service = new TerminalHostService(new Listener(this));
    }

    public async ValueTask<ITerminalSession> StartAsync(TerminalStartRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var result = service.Start(new TerminalStartOptions(
            request.WorkingDirectory,
            request.Size.Columns,
            request.Size.Rows,
            string.IsNullOrWhiteSpace(request.Shell) ? null : request.Shell,
            request.Arguments,
            request.Environment));

        var session = new AdapterSession(this, result.TerminalId);
        var registered = false;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) == 0)
            {
                // Replay the early bytes while the adapter gate is held and before publishing the session: a callback
                // that arrives for this id has to wait for the gate, so it cannot overtake the buffered output or exit.
                if (early.Remove(result.TerminalId, out var buffered))
                {
                    earlyBytes -= buffered.Bytes;
                    session.SeedOutput(buffered.Chunks);
                    if (buffered.HasExit)
                    {
                        session.OnExit(buffered.ExitCode);
                    }
                }

                sessions[result.TerminalId] = session;
                registered = true;
            }
        }

        if (!registered)
        {
            await service.StopAsync(result.TerminalId).ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(TerminalHostAdapter));
        }

        return session;
    }

    internal void Write(string terminalId, ReadOnlyMemory<byte> data)
    {
        if (Volatile.Read(ref disposed) == 0)
        {
            service.WriteInput(terminalId, data);
        }
    }

    internal void Resize(string terminalId, int columns, int rows)
    {
        if (Volatile.Read(ref disposed) == 0)
        {
            service.Resize(terminalId, columns, rows);
        }
    }

    internal bool HasForegroundChild(string terminalId) =>
        Volatile.Read(ref disposed) == 0 && service.HasForegroundChild(terminalId);

    internal async ValueTask StopAsync(string terminalId)
    {
        if (Volatile.Read(ref disposed) == 0)
        {
            await service.StopAsync(terminalId).ConfigureAwait(false);
        }
    }

    internal void Release(AdapterSession session)
    {
        lock (gate)
        {
            if (sessions.TryGetValue(session.Id, out var registered) && ReferenceEquals(registered, session))
            {
                sessions.Remove(session.Id);
            }
        }
    }

    private async ValueTask OnOutputAsync(TerminalOutput output, CancellationToken ct)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        // The PTY reader reuses its buffer as soon as this callback returns, so the queued copy is required. The
        // callback awaits the bounded channel, which keeps at most OutputQueueChunks chunks in flight and blocks the
        // PTY reader when the consumer falls behind.
        var copy = output.Data.ToArray();
        AdapterSession? session;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            sessions.TryGetValue(output.TerminalId, out session);
            if (session is null)
            {
                BufferEarly(output.TerminalId, copy);
                return;
            }
        }

        await session.WriteOutputAsync(copy, ct).ConfigureAwait(false);
    }

    private ValueTask OnExitAsync(TerminalExit exit)
    {
        AdapterSession? session;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return ValueTask.CompletedTask;
            }

            sessions.TryGetValue(exit.TerminalId, out session);
            if (session is null)
            {
                if (early.TryGetValue(exit.TerminalId, out var buffered))
                {
                    buffered.HasExit = true;
                    buffered.ExitCode = exit.ExitCode;
                }
                else if (early.Count < MaxEarlyTerminals)
                {
                    early[exit.TerminalId] = new EarlyTerminal { HasExit = true, ExitCode = exit.ExitCode };
                }
                else
                {
                    AppLogs.Terminal.ZLogWarning($"terminal '{exit.TerminalId}' exited before it was registered and the early buffer is full");
                }

                return ValueTask.CompletedTask;
            }
        }

        session.OnExit(exit.ExitCode);
        return ValueTask.CompletedTask;
    }

    private void BufferEarly(string terminalId, byte[] data)
    {
        if (!early.TryGetValue(terminalId, out var buffered))
        {
            if (early.Count >= MaxEarlyTerminals)
            {
                AppLogs.Terminal.ZLogWarning($"terminal '{terminalId}' produced output before it was registered and the early buffer is full");
                return;
            }

            buffered = new EarlyTerminal();
            early[terminalId] = buffered;
        }

        if (earlyBytes + data.Length > MaxEarlyBytes)
        {
            AppLogs.Terminal.ZLogWarning($"terminal '{terminalId}' produced more than {MaxEarlyBytes} bytes before it was registered; the chunk was dropped");
            return;
        }

        buffered.Chunks.Add(data);
        buffered.Bytes += data.Length;
        earlyBytes += data.Length;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        AdapterSession[] active;
        lock (gate)
        {
            active = [.. sessions.Values];
            sessions.Clear();
            early.Clear();
            earlyBytes = 0;
        }

        try
        {
            await service.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            foreach (var session in active)
            {
                session.OnExit(-1);
            }
        }
    }

    private sealed class Listener(TerminalHostAdapter owner) : ITerminalHostListener
    {
        public ValueTask OnOutputAsync(TerminalOutput output, CancellationToken ct) => owner.OnOutputAsync(output, ct);

        public ValueTask OnExitAsync(TerminalExit exit, CancellationToken ct) => owner.OnExitAsync(exit);
    }

    private sealed class EarlyTerminal
    {
        public List<byte[]> Chunks { get; } = [];

        public long Bytes { get; set; }

        public bool HasExit { get; set; }

        public int ExitCode { get; set; }
    }

    internal sealed class AdapterSession(TerminalHostAdapter owner, string id) : ITerminalSession
    {
        private readonly Channel<ReadOnlyMemory<byte>> output = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(OutputQueueChunks)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false,
            });
        private readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock gate = new();
        private bool running = true;
        private int disposed;

        public string Id { get; } = id;

        public ChannelReader<ReadOnlyMemory<byte>> Output => output.Reader;

        public Task<int> Exited => exited.Task;

        /// <summary>
        /// Seeds output that arrived before registration. The caller holds the adapter gate and the early buffer is
        /// capped at 1 MiB, so merging into full read-sized chunks fits the bounded channel without waiting.
        /// </summary>
        internal void SeedOutput(IReadOnlyList<byte[]> chunks)
        {
            if (chunks.Count <= OutputQueueChunks)
            {
                foreach (var chunk in chunks)
                {
                    if (chunk.Length > 0)
                    {
                        _ = output.Writer.TryWrite(chunk);
                    }
                }

                return;
            }

            byte[]? pending = null;
            var pendingLength = 0;
            foreach (var chunk in chunks)
            {
                var offset = 0;
                while (offset < chunk.Length)
                {
                    var take = Math.Min(OutputChunkBytes - pendingLength, chunk.Length - offset);
                    if (pending is null)
                    {
                        pending = new byte[OutputChunkBytes];
                    }

                    Buffer.BlockCopy(chunk, offset, pending, pendingLength, take);
                    pendingLength += take;
                    offset += take;
                    if (pendingLength == OutputChunkBytes)
                    {
                        _ = output.Writer.TryWrite(pending);
                        pending = null;
                        pendingLength = 0;
                    }
                }
            }

            if (pendingLength > 0)
            {
                _ = output.Writer.TryWrite(pending!.AsMemory(0, pendingLength));
            }
        }

        internal async ValueTask WriteOutputAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            lock (gate)
            {
                if (!running)
                {
                    return;
                }
            }

            try
            {
                await output.Writer.WriteAsync(data, ct).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                // The terminal exited or was stopped between the running check and the queued write.
            }
        }

        internal void OnExit(int exitCode)
        {
            lock (gate)
            {
                if (!running)
                {
                    return;
                }

                running = false;
                output.Writer.TryComplete();
            }

            exited.TrySetResult(exitCode);
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (input.IsEmpty || !IsRunning)
            {
                return ValueTask.CompletedTask;
            }

            owner.Write(Id, input);
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(TerminalSize size, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsRunning)
            {
                return ValueTask.CompletedTask;
            }

            owner.Resize(Id, size.Columns, size.Rows);
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> HasForegroundProcessAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(IsRunning && owner.HasForegroundChild(Id));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await owner.StopAsync(Id).ConfigureAwait(false);
            }
            finally
            {
                OnExit(-1);
                owner.Release(this);
            }
        }

        private bool IsRunning
        {
            get
            {
                lock (gate)
                {
                    return running;
                }
            }
        }
    }
}
