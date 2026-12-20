using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Forge.Abstractions;

namespace Forge.App.Remote;

/// <summary>One one-time pairing code handed out by the desktop UI and redeemed by a phone.</summary>
internal sealed record PairingCodeInfo(
    string Code,
    string SuggestedName,
    RemoteDeviceScopes Scopes,
    DateTimeOffset ExpiresAt);

/// <summary>Result of redeeming a pairing code: the new device and the one-time plaintext token handed to the client.</summary>
internal sealed record PairedDevice(RemoteDevice Device, string Token);

/// <summary>
/// Device pairing and bearer authentication (#12). The local install token keeps full access for loopback tools; apps pair
/// with a short-lived one-time code and receive an independent device token stored only as a SHA-256 hash, so revocation
/// takes effect on the very next request.
/// </summary>
internal sealed class RemoteAuthService
{
    public static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(10);
    public const int MaxPairingFailures = 10;
    public static readonly TimeSpan PairingFailureWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan PairingLockout = TimeSpan.FromMinutes(5);

    private readonly IRemoteDeviceStore devices;
    private readonly byte[] localToken;
    private readonly Dictionary<string, PairingCodeInfo> codes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PairingAttemptState> pairingFailures = new(StringComparer.Ordinal);
    private readonly Lock gate = new();
    private readonly ConcurrentDictionary<string, long> lastTouches = new(StringComparer.Ordinal);

    private sealed class PairingAttemptState
    {
        public DateTimeOffset WindowStartedAt { get; init; }

        public int Failures { get; set; }

        public DateTimeOffset LockedUntil { get; set; }
    }

    public RemoteAuthService(IRemoteDeviceStore devices, string localToken)
    {
        this.devices = devices ?? throw new ArgumentNullException(nameof(devices));
        ArgumentException.ThrowIfNullOrWhiteSpace(localToken);
        this.localToken = Encoding.UTF8.GetBytes(localToken);
    }

    /// <summary>Creates a one-time pairing code with the requested scopes; expired codes are pruned first.</summary>
    public PairingCodeInfo CreatePairingCode(string suggestedName, RemoteDeviceScopes scopes)
    {
        var now = DateTimeOffset.UtcNow;
        var info = new PairingCodeInfo(
            RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture),
            string.IsNullOrWhiteSpace(suggestedName) ? "Phone" : suggestedName.Trim(),
            scopes == RemoteDeviceScopes.None ? RemoteDeviceScopes.Read | RemoteDeviceScopes.Chat | RemoteDeviceScopes.Approve : scopes,
            now + PairingLifetime);
        lock (gate)
        {
            foreach (var pair in codes.ToArray())
            {
                if (pair.Value.ExpiresAt <= now)
                {
                    codes.Remove(pair.Key);
                }
            }

            foreach (var pair in pairingFailures.ToArray())
            {
                if (pair.Value.LockedUntil <= now && now - pair.Value.WindowStartedAt > PairingFailureWindow)
                {
                    pairingFailures.Remove(pair.Key);
                }
            }

            // Six digits: replace an older code with the same value rather than keeping two live codes for one phone.
            codes[info.Code] = info;
        }

        return info;
    }

    /// <summary>
    /// Redeems one pairing code for a device token. Each source may try at most <see cref="MaxPairingFailures"/> wrong
    /// codes per window before it is locked out for <see cref="PairingLockout"/>; a blocked source does not consume a
    /// live code.
    /// </summary>
    public async Task<PairedDevice?> PairAsync(
        string code,
        string? deviceName,
        string? pushToken,
        string? pushPlatform,
        string source,
        CancellationToken ct)
    {
        PairingCodeInfo? info = null;
        var now = DateTimeOffset.UtcNow;
        var sourceKey = string.IsNullOrWhiteSpace(source) ? "unknown" : source.Trim();
        lock (gate)
        {
            pairingFailures.TryGetValue(sourceKey, out var attempt);
            if (attempt is not null && attempt.LockedUntil > now)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(code) && codes.TryGetValue(code.Trim(), out var found))
            {
                codes.Remove(code.Trim());
                if (found.ExpiresAt > now)
                {
                    info = found;
                }
            }

            if (info is null)
            {
                if (attempt is null)
                {
                    attempt = new PairingAttemptState { WindowStartedAt = now };
                    pairingFailures[sourceKey] = attempt;
                }
                else if (now - attempt.WindowStartedAt > PairingFailureWindow)
                {
                    attempt = new PairingAttemptState { WindowStartedAt = now };
                    pairingFailures[sourceKey] = attempt;
                }

                attempt.Failures++;
                if (attempt.Failures >= MaxPairingFailures)
                {
                    attempt.LockedUntil = now + PairingLockout;
                }
            }
            else
            {
                pairingFailures.Remove(sourceKey);
            }
        }

        if (info is null)
        {
            return null;
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var device = new RemoteDevice(
            Guid.NewGuid().ToString("n"),
            string.IsNullOrWhiteSpace(deviceName) ? info.SuggestedName : deviceName.Trim(),
            HashToken(token),
            info.Scopes,
            now,
            PushToken: string.IsNullOrWhiteSpace(pushToken) ? null : pushToken.Trim(),
            PushPlatform: string.IsNullOrWhiteSpace(pushPlatform) ? null : pushPlatform.Trim());
        await devices.CreateAsync(device, ct).ConfigureAwait(false);
        return new PairedDevice(device, token);
    }

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    /// <summary>Resolves a bearer token to a principal; null when the token is wrong, unknown or revoked.</summary>
    public async Task<RemotePrincipal?> AuthenticateAsync(string presentedToken, CancellationToken ct)
    {
        var tokenBytes = Encoding.UTF8.GetBytes(presentedToken);
        if (tokenBytes.Length == localToken.Length && CryptographicOperations.FixedTimeEquals(tokenBytes, localToken))
        {
            return new RemotePrincipal("local", "Local API token", RemoteDeviceScopes.All, IsLocalToken: true);
        }

        var hash = HashToken(presentedToken);
        var device = await devices.FindByTokenHashAsync(hash, ct).ConfigureAwait(false);
        if (device is null || !device.IsActive)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var nowTicks = now.UtcTicks;
        if (!lastTouches.TryGetValue(device.Id, out var touched) || nowTicks - touched > TimeSpan.TicksPerMinute)
        {
            lastTouches[device.Id] = nowTicks;
            await devices.TouchDeviceAsync(device.Id, now, ct).ConfigureAwait(false);
        }

        return new RemotePrincipal(device.Id, device.Name, device.Scopes, IsLocalToken: false);
    }
}
