namespace Forge.PluginRuntime;

/// <summary>
/// Asynchronous multi-reader/single-writer gate for one plugin: tool and command invocations share read leases and run
/// concurrently (bounded by the worker supervisor), while disable/delete/version mutations take a write lease and wait
/// for every in-flight invocation to finish. Waiters are served in FIFO order, so a waiting mutation also holds back
/// new invocations instead of starving behind a stream of calls.
/// </summary>
internal sealed class PluginExecutionGate
{
    private readonly Lock sync = new();
    private readonly LinkedList<Waiter> waiters = new();
    private int activeReaders;
    private bool writerActive;

    public ValueTask<PluginGateLease> EnterReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (!writerActive && waiters.Count == 0)
            {
                activeReaders++;
                return ValueTask.FromResult(new PluginGateLease(this, isWriter: false));
            }
        }

        return EnterSlowAsync(isWriter: false, ct);
    }

    public ValueTask<PluginGateLease> EnterWriteAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (!writerActive && activeReaders == 0 && waiters.Count == 0)
            {
                writerActive = true;
                return ValueTask.FromResult(new PluginGateLease(this, isWriter: true));
            }
        }

        return EnterSlowAsync(isWriter: true, ct);
    }

    private async ValueTask<PluginGateLease> EnterSlowAsync(bool isWriter, CancellationToken ct)
    {
        var waiter = new Waiter(isWriter);
        lock (sync)
        {
            waiter.Node = waiters.AddLast(waiter);
        }

        try
        {
            await waiter.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
            return new PluginGateLease(this, isWriter);
        }
        catch (OperationCanceledException)
        {
            var granted = false;
            lock (sync)
            {
                if (waiter.Node.List is not null)
                {
                    waiters.Remove(waiter.Node);
                    waiter.Canceled = true;
                    PumpLocked();
                }
                else if (waiter.Granted)
                {
                    granted = true;
                }
            }

            if (granted)
            {
                Release(isWriter);
            }

            throw;
        }
    }

    private void PumpLocked()
    {
        while (waiters.First is { } node)
        {
            var head = node.Value;
            if (head.Canceled)
            {
                waiters.RemoveFirst();
                continue;
            }

            if (head.IsWriter)
            {
                if (writerActive || activeReaders > 0)
                {
                    return;
                }

                waiters.RemoveFirst();
                writerActive = true;
                head.Granted = true;
                head.Completion.TrySetResult();
                return;
            }

            if (writerActive)
            {
                return;
            }

            waiters.RemoveFirst();
            activeReaders++;
            head.Granted = true;
            head.Completion.TrySetResult();
        }
    }

    internal void Release(bool writer)
    {
        lock (sync)
        {
            if (writer)
            {
                writerActive = false;
            }
            else
            {
                activeReaders--;
            }

            PumpLocked();
        }
    }

    private sealed class Waiter(bool isWriter)
    {
        public bool IsWriter { get; } = isWriter;

        public LinkedListNode<Waiter>? Node { get; set; }

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Granted { get; set; }

        public bool Canceled { get; set; }
    }
}

internal readonly struct PluginGateLease(PluginExecutionGate gate, bool isWriter) : IDisposable
{
    private readonly PluginExecutionGate? gate = gate;

    public void Dispose() => gate?.Release(isWriter);
}
