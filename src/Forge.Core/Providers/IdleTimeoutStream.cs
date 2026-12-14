namespace Forge.Core.Providers;

/// <summary>
/// Bounds how long a single read of a streamed response body may wait for the next chunk. An idle
/// expiry surfaces as <see cref="TimeoutException"/>; caller cancellation still surfaces as
/// <see cref="OperationCanceledException"/>. Reuses one <see cref="CancellationTokenSource"/> and
/// registration across sequential reads to avoid per-chunk allocations on hot SSE streams.
/// </summary>
internal sealed class IdleTimeoutStream : Stream
{
    private readonly Stream inner;
    private readonly TimeSpan idleTimeout;
    private readonly TimeProvider time;
    private readonly long startedAt;
    private long lastReadAt;
    private long bytesRead;
    private CancellationTokenSource? cts;
    private CancellationToken registeredToken;
    private CancellationTokenRegistration registration;

    public IdleTimeoutStream(Stream inner, TimeSpan idleTimeout, TimeProvider? time = null)
    {
        this.inner = inner;
        this.idleTimeout = idleTimeout;
        this.time = time ?? TimeProvider.System;
        startedAt = this.time.GetTimestamp();
        lastReadAt = startedAt;
    }

    internal long BytesRead => bytesRead;

    internal TimeSpan Elapsed => time.GetElapsedTime(startedAt);

    internal TimeSpan SinceLastRead => time.GetElapsedTime(lastReadAt);

    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (idleTimeout == Timeout.InfiniteTimeSpan || idleTimeout <= TimeSpan.Zero)
        {
            var direct = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            RecordRead(direct);
            return direct;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var activeCts = EnsureCts(cancellationToken);
        ITimer? customTimer = null;
        if (ReferenceEquals(time, TimeProvider.System))
        {
            activeCts.CancelAfter(idleTimeout);
        }
        else
        {
            customTimer = time.CreateTimer(CancelSource, activeCts, idleTimeout, Timeout.InfiniteTimeSpan);
        }

        try
        {
            var read = await inner.ReadAsync(buffer, activeCts.Token).ConfigureAwait(false);
            RecordRead(read);
            return read;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No response data arrived within {idleTimeout}.", exception);
        }
        finally
        {
            if (customTimer is not null)
            {
                customTimer.Dispose();
            }
            else if (!activeCts.IsCancellationRequested)
            {
                try
                {
                    activeCts.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                    // Stream was disposed concurrently while ReadAsync was unwinding.
                }
            }
        }
    }

    private void RecordRead(int count)
    {
        if (count > 0)
        {
            bytesRead += count;
            lastReadAt = time.GetTimestamp();
        }
    }

    private static void CancelSource(object? state)
    {
        try
        {
            ((CancellationTokenSource)state!).Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A custom TimeProvider callback can race with stream disposal after ReadAsync returned.
        }
    }

    private CancellationTokenSource EnsureCts(CancellationToken callerToken)
    {
        if (cts is null || !cts.TryReset())
        {
            DisposeCts();
            cts = new CancellationTokenSource();
            RegisterCaller(callerToken);
            return cts;
        }

        if (callerToken != registeredToken)
        {
            registration.Dispose();
            registration = default;
            RegisterCaller(callerToken);
        }

        return cts;
    }

    private void RegisterCaller(CancellationToken callerToken)
    {
        registeredToken = callerToken;
        if (callerToken.CanBeCanceled)
        {
            registration = callerToken.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), cts);
        }
    }

    private void DisposeCts()
    {
        registration.Dispose();
        registration = default;
        registeredToken = default;
        cts?.Dispose();
        cts = null;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeCts();
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        DisposeCts();
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
