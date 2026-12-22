using Forge.Abstractions;
using Forge.Logging;

namespace Forge.Acp;

/// <summary>
/// Which Forge session is being served by each ACP provider right now. One provider serves one root session at a time: its
/// data directory and login are shared state whose concurrency an agent has not been verified for, so a second session is
/// refused with a message instead of starting a second process on the same profile.
/// </summary>
public static class AcpOccupancy
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, ClaimEntry> Claimed = new(StringComparer.Ordinal);

    /// <summary>
    /// Takes the provider for <paramref name="sessionId"/> on behalf of <paramref name="owner"/>; false when another session
    /// holds it. Tracking individual owners keeps an asynchronous shutdown or an ephemeral title channel of the same session
    /// from releasing a live channel's claim.
    /// </summary>
    public static bool TryClaim(string providerId, string sessionId, object owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(owner);
        lock (Gate)
        {
            if (Claimed.TryGetValue(providerId, out var entry))
            {
                if (!string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
                {
                    return false;
                }

                entry.Owners.Add(owner);
                return true;
            }

            Claimed[providerId] = new ClaimEntry(sessionId, owner);
            return true;
        }
    }

    /// <summary>Releases <paramref name="owner"/>'s hold on the provider; drops the session claim once no owner remains.</summary>
    public static void Release(string providerId, object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (Gate)
        {
            if (Claimed.TryGetValue(providerId, out var entry)
                && entry.Owners.Remove(owner)
                && entry.Owners.Count == 0)
            {
                Claimed.Remove(providerId);
            }
        }
    }

    /// <summary>The session a provider is serving, or null when nobody holds it.</summary>
    public static string? HolderOf(string providerId)
    {
        lock (Gate)
        {
            return Claimed.TryGetValue(providerId, out var entry) ? entry.SessionId : null;
        }
    }

    /// <summary>Forgets every claim (tests; a process ends with its claims otherwise).</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Claimed.Clear();
        }
    }

    private sealed class ClaimEntry(string sessionId, object firstOwner)
    {
        public string SessionId { get; } = sessionId;

        public HashSet<object> Owners { get; } = new(ReferenceEqualityComparer.Instance) { firstOwner };
    }
}

/// <summary>
/// A request the agent refused or this client could not satisfy as asked (an unknown model or thinking level, a provider
/// already serving another session, an ACP session the agent could not create). The message is shown to the user as is; it
/// never contains a credential.
/// </summary>
public sealed class AcpRefusalException(string message) : Exception(message);
