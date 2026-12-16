using Forge.Abstractions;
using Forge.Abstractions.Logging;

namespace Forge.Acp;

/// <summary>
/// Which Forge session is being served by each ACP provider right now. One provider serves one root session at a time: its
/// data directory and login are shared state whose concurrency an agent has not been verified for, so a second session is
/// refused with a message instead of starting a second process on the same profile.
/// </summary>
public static class AcpOccupancy
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, string> Claimed = new(StringComparer.Ordinal);

    /// <summary>Takes the provider for <paramref name="sessionId"/>; false when another session holds it.</summary>
    public static bool TryClaim(string providerId, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (Gate)
        {
            if (Claimed.TryGetValue(providerId, out var holder) && !string.Equals(holder, sessionId, StringComparison.Ordinal))
            {
                return false;
            }

            Claimed[providerId] = sessionId;
            return true;
        }
    }

    /// <summary>Releases the provider when <paramref name="sessionId"/> is the holder.</summary>
    public static void Release(string providerId, string sessionId)
    {
        lock (Gate)
        {
            if (Claimed.TryGetValue(providerId, out var holder) && string.Equals(holder, sessionId, StringComparison.Ordinal))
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
            return Claimed.TryGetValue(providerId, out var holder) ? holder : null;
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
}

/// <summary>
/// A request the agent refused or this client could not satisfy as asked (an unknown model or thinking level, a provider
/// already serving another session, an ACP session the agent could not create). The message is shown to the user as is; it
/// never contains a credential.
/// </summary>
public sealed class AcpRefusalException(string message) : Exception(message);
