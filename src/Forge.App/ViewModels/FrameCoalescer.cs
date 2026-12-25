using System.Collections.Concurrent;
using Avalonia.Threading;

namespace Forge.App.ViewModels;

/// <summary>
/// Coalesces work items produced on any thread into at most one UI-thread flush per dispatcher pass. Producers enqueue
/// into a lock-free queue; only the first item schedules a dispatcher callback, which then drains everything accumulated
/// so far in FIFO order. A bounded per-flush item count keeps one burst from occupying the UI thread, and disposal drops
/// whatever has not been processed yet.
/// </summary>
internal sealed class FrameCoalescer<T>
{
    /// <summary>Upper bound of items a single flush handles; the remainder waits for the next dispatcher pass.</summary>
    public const int MaxItemsPerFlush = 2048;

    private readonly ConcurrentQueue<T> queue = new();
    private readonly Action<T> handler;
    private readonly Action? flushOnce;
    private readonly Action flush;
    private int flushScheduled;
    private int disposed;

    public FrameCoalescer(Action<T> handler, Action? flushOnce = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        this.handler = handler;
        this.flushOnce = flushOnce;
        flush = Flush;
    }

    /// <summary>Enqueues one item; it is handled on the UI thread in the next coalesced flush, in enqueue order.</summary>
    public void Enqueue(T item)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        queue.Enqueue(item);
        Schedule();
    }

    /// <summary>Stops scheduling and drops every queued item; a flush already in flight becomes a no-op.</summary>
    public void Dispose()
    {
        Interlocked.Exchange(ref disposed, 1);
        while (queue.TryDequeue(out _))
        {
        }

        Interlocked.Exchange(ref flushScheduled, 0);
    }

    /// <summary>
    /// Handles everything queued so far right now, on the calling thread, instead of waiting for the dispatcher pass: a
    /// turn's end arrives as the run's normal-priority continuation, ahead of the background pass its last text delta was
    /// posted to, and a card closed before that delta lands opens a second answer block for the rest of the sentence. The
    /// scheduled pass stays scheduled and finds the queue empty. Same per-call bound as a pass.
    /// </summary>
    public void Drain()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        flushOnce?.Invoke();
        var processed = 0;
        while (processed < MaxItemsPerFlush && queue.TryDequeue(out var item))
        {
            handler(item);
            processed++;
        }

        flushOnce?.Invoke();
    }

    private void Schedule()
    {
        if (Interlocked.Exchange(ref flushScheduled, 1) == 0)
        {
            Dispatcher.UIThread.Post(flush, DispatcherPriority.Background);
        }
    }

    private void Flush()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref flushScheduled, 0);
        flushOnce?.Invoke();

        var processed = 0;
        while (processed < MaxItemsPerFlush && queue.TryDequeue(out var item))
        {
            handler(item);
            processed++;
        }

        // Items that arrived while this pass ran, or the remainder above the cap, wait for the next pass. Text buffered
        // after the last item is drawn now, never before the items that preceded it in this pass.
        if (Volatile.Read(ref disposed) == 0)
        {
            flushOnce?.Invoke();
            if (!queue.IsEmpty)
            {
                Schedule();
            }
        }
    }
}
