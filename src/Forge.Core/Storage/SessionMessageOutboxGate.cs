using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Logging;

namespace Forge.Core.Storage;

/// <summary>
/// Serializes delivery attempts on one durable session-message outbox across the live host's immediate report path, its idle
/// flush and the backend's startup/attach replay. A row whose delivery was accepted but whose removal failed stays marked
/// so later flushes retry the delete instead of handing the same message to the window twice.
/// </summary>
public static class SessionMessageOutboxGate
{
    private static readonly ConditionalWeakTable<ISessionMessageOutbox, State> States = new();

    public static async Task<IDisposable> LockAsync(ISessionMessageOutbox outbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        var state = StateOf(outbox);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        return new Release(state.Gate);
    }

    /// <summary>Whether the message was already accepted by the window and only its row removal is still pending.</summary>
    public static bool WasDelivered(ISessionMessageOutbox outbox, string id) =>
        States.TryGetValue(outbox, out var state) && state.Delivered.ContainsKey(id);

    /// <summary>
    /// Removes one outbox row, retrying transient failures; when the row still cannot be deleted after an accepted delivery
    /// it stays marked delivered so the next flush retries the delete instead of delivering the message a second time.
    /// </summary>
    public static async Task<bool> TryRemoveAsync(ISessionMessageOutbox outbox, string id, bool delivered = true)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var state = StateOf(outbox);
        Exception? failure = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                _ = await outbox.RemovePendingAsync(id, CancellationToken.None).ConfigureAwait(false);
                state.Delivered.TryRemove(id, out _);
                return true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failure = exception;
            }
        }

        if (delivered)
        {
            state.Delivered[id] = 0;
        }

        ForgeLog.Warn(
            "message-outbox",
            delivered
                ? $"outbox row '{id}' could not be removed after its delivery; a later flush will retry the delete: {failure!.Message}"
                : $"obsolete outbox row '{id}' could not be removed; a later flush will retry the delete: {failure!.Message}");
        return false;
    }

    private static State StateOf(ISessionMessageOutbox outbox) =>
        States.GetValue(outbox, static _ => new State());

    private sealed class State
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public ConcurrentDictionary<string, byte> Delivered { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Release(SemaphoreSlim gate) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}
