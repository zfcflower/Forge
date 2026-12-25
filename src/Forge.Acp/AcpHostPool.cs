using Forge.Abstractions;
using Forge.Acp.Protocol;
using Forge.Logging;

namespace Forge.Acp;

/// <summary>
/// Application-scoped pool of shared <see cref="AcpHost"/> instances keyed by ACP provider id.
/// Replaces the static single-session <c>AcpOccupancy</c> lock: multiple root sessions, sub-agents, probes, and title
/// completions share one process per provider id, while configuration edits or sign-ins roll the host over cleanly via
/// <see cref="Invalidate"/>.
/// </summary>
public sealed class AcpHostPool : IAsyncDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, AcpHost> hosts = new(StringComparer.Ordinal);
    private readonly HashSet<AcpHost> retiringHosts = new(ReferenceEqualityComparer.Instance);
    private readonly Func<AcpHostOptions, Func<Action<AcpServerMessage>, CancellationToken, Task<AcpClient>>>? connectFactory;
    private int disposed;

    public AcpHostPool()
        : this(connectFactory: null)
    {
    }

    internal AcpHostPool(
        Func<AcpHostOptions, Func<Action<AcpServerMessage>, CancellationToken, Task<AcpClient>>>? connectFactory) =>
        this.connectFactory = connectFactory;

    /// <summary>
    /// Returns the active <see cref="AcpHost"/> for <paramref name="options"/>'s provider id, creating one when absent or
    /// rolling over to a fresh host when the launch configuration fingerprint changed.
    /// </summary>
    public AcpHost GetOrCreate(AcpHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ProviderId);
        var fingerprint = new AcpHostFingerprint(options);
        AcpHost? toRetire = null;
        AcpHost selected;

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (hosts.TryGetValue(options.ProviderId, out var existing))
            {
                if (!existing.IsRetiring && !existing.IsDisposed && existing.Fingerprint.Equals(fingerprint))
                {
                    return existing;
                }

                hosts.Remove(options.ProviderId);
                if (!existing.IsDisposed)
                {
                    retiringHosts.Add(existing);
                    toRetire = existing;
                }
            }

            selected = CreateHost(options);
            hosts[options.ProviderId] = selected;
        }

        toRetire?.Retire();
        return selected;
    }

    /// <summary>
    /// Returns an existing non-retiring <see cref="AcpHost"/> only if one already matches <paramref name="options"/>'s
    /// provider id and launch fingerprint; never retires an existing host or creates a new pooled entry.
    /// </summary>
    public bool TryGetMatching(AcpHostOptions options, out AcpHost? host)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ProviderId))
        {
            host = null;
            return false;
        }

        var fingerprint = new AcpHostFingerprint(options);
        lock (gate)
        {
            if (Volatile.Read(ref disposed) == 0
                && hosts.TryGetValue(options.ProviderId, out var existing)
                && !existing.IsRetiring
                && !existing.IsDisposed
                && existing.Fingerprint.Equals(fingerprint))
            {
                host = existing;
                return true;
            }
        }

        host = null;
        return false;
    }

    /// <summary>
    /// Creates an unpooled transient <see cref="AcpHost"/> (used to test an unsaved provider draft in the editor without
    /// retiring the currently saved provider's live host).
    /// </summary>
    public AcpHost CreateTransientHost(AcpHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var connect = connectFactory?.Invoke(options);
        return new AcpHost(options, connect, onReclaimed: null);
    }

    /// <summary>Opens a lightweight <see cref="AcpSessionHandle"/> on the pooled host for <paramref name="hostOptions"/>.</summary>
    public AcpSessionHandle OpenSession(
        AcpHostOptions hostOptions,
        AcpSessionHandleOptions sessionOptions,
        IProviderSessionStore? store = null,
        Func<CancellationToken, Task<string?>>? transcriptSummary = null)
    {
        ArgumentNullException.ThrowIfNull(hostOptions);
        ArgumentNullException.ThrowIfNull(sessionOptions);

        // Retry once if the host raced into retirement between GetOrCreate and OpenSession.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var host = GetOrCreate(hostOptions);
            try
            {
                return host.OpenSession(sessionOptions, store, transcriptSummary);
            }
            catch (InvalidOperationException) when (attempt == 0 && (host.IsRetiring || host.IsDisposed))
            {
            }
        }

        return GetOrCreate(hostOptions).OpenSession(sessionOptions, store, transcriptSummary);
    }

    /// <summary>
    /// Marks any active host for <paramref name="providerId"/> as retiring (rolling replacement on provider edit, removal,
    /// or completed authentication). In-flight turns finish cleanly and the next request starts a fresh host.
    /// </summary>
    public void Invalidate(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        AcpHost? toRetire = null;
        lock (gate)
        {
            if (hosts.Remove(providerId, out var existing) && !existing.IsDisposed)
            {
                retiringHosts.Add(existing);
                toRetire = existing;
            }
        }

        toRetire?.Retire();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        List<AcpHost> toDispose;
        lock (gate)
        {
            toDispose = new List<AcpHost>(hosts.Count + retiringHosts.Count);
            toDispose.AddRange(hosts.Values);
            toDispose.AddRange(retiringHosts);
            hosts.Clear();
            retiringHosts.Clear();
        }

        if (toDispose.Count == 0)
        {
            return;
        }

        await Task.WhenAll(toDispose.Select(DisposeHostQuietlyAsync)).ConfigureAwait(false);
    }

    private AcpHost CreateHost(AcpHostOptions options)
    {
        var connect = connectFactory?.Invoke(options);
        return new AcpHost(options, connect, OnHostReclaimed);
    }

    private void OnHostReclaimed(AcpHost host)
    {
        lock (gate)
        {
            retiringHosts.Remove(host);
            if (host.IsDisposed
                && hosts.TryGetValue(host.ProviderId, out var current)
                && ReferenceEquals(current, host))
            {
                hosts.Remove(host.ProviderId);
            }
        }
    }

    private static async Task DisposeHostQuietlyAsync(AcpHost host)
    {
        try
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"{host.ProviderId}: failed to dispose ACP host during pool shutdown: {exception.Message}");
        }
    }
}
