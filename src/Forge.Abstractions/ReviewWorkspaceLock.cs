namespace Forge.Abstractions;

/// <summary>
/// Serializes review writers that act on one workspace: the reviewer pipeline's filing + guide + verdict + ledger updates
/// and the review panel's mutations/sends. One workspace is one review store, so every transition that reads then writes
/// it runs under this lock.
/// </summary>
public interface IReviewWorkspaceLock
{
    Task<T> RunAsync<T>(string workspacePath, Func<Task<T>> action, CancellationToken ct = default);

    Task RunAsync(string workspacePath, Func<Task> action, CancellationToken ct = default);
}

/// <summary>
/// The shared keyed asynchronous lock behind <see cref="IReviewWorkspaceLock"/>. The key is the normalized workspace path
/// (case-insensitive on Windows), so every caller that knows the same worktree queues behind the same gate.
/// </summary>
public sealed class ReviewWorkspaceLock : IReviewWorkspaceLock
{
    private readonly Dictionary<string, Entry> entries = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Lock gate = new();

    public async Task<T> RunAsync<T>(string workspacePath, Func<Task<T>> action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        var key = KeyOf(workspacePath);
        var entry = Acquire(key);
        var entered = false;
        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
            return await action().ConfigureAwait(false);
        }
        finally
        {
            if (entered)
            {
                entry.Semaphore.Release();
            }

            Release(key, entry);
        }
    }

    public async Task RunAsync(string workspacePath, Func<Task> action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        await RunAsync<object?>(
                workspacePath,
                async () =>
                {
                    await action().ConfigureAwait(false);
                    return null;
                },
                ct)
            .ConfigureAwait(false);
    }

    private Entry Acquire(string key)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var entry))
            {
                entry = new Entry();
                entries[key] = entry;
            }

            entry.Users++;
            return entry;
        }
    }

    private void Release(string key, Entry entry)
    {
        SemaphoreSlim? dispose = null;
        lock (gate)
        {
            entry.Users--;
            if (entry.Users == 0 && entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
            {
                entries.Remove(key);
                dispose = entry.Semaphore;
            }
        }

        dispose?.Dispose();
    }

    /// <summary>The normalized workspace key shared by every review writer gate (and the review plan chain).</summary>
    public static string NormalizeKey(string? workspacePath) =>
        string.IsNullOrWhiteSpace(workspacePath)
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath.Trim()));

    private static string KeyOf(string? workspacePath) => NormalizeKey(workspacePath);

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int Users { get; set; }
    }
}
