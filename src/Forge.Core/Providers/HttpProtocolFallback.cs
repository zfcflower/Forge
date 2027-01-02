using System.Collections.Concurrent;
using System.Net;
using Forge.Logging;

namespace Forge.Core.Providers;

/// <summary>
/// Tracks per-endpoint HTTP/2 mid-stream drops and temporarily falls back to HTTP/1.1 when an endpoint repeatedly closes
/// HTTP/2 response streams prematurely (<see cref="HttpRequestError.ResponseEnded"/> or <see cref="HttpRequestError.HttpProtocolError"/>).
/// <para>
/// Hot path (healthy endpoint): a single dictionary emptiness check (or non-demoted volatile flag read) with zero allocations.
/// Demotion uses escalating cooldowns (15 min → 30 min → 60 min) with a single-flight half-open HTTP/2 probe once the
/// cooldown expires so concurrent requests do not stampede the endpoint.
/// </para>
/// </summary>
public sealed class HttpProtocolFallback
{
    public static HttpProtocolFallback Shared { get; } = new();

    internal const int FailureThreshold = 2;
    internal const int MaxEntries = 128;

    private static readonly TimeSpan[] CooldownSchedule =
    [
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromMinutes(60),
    ];

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<EndpointKey, EndpointState> _entries = new();
    private readonly Lock _evictGate = new();

    internal HttpProtocolFallback(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    internal readonly record struct ProtocolAttempt(Version Version, bool IsProbe);

    internal ProtocolAttempt Acquire(Uri uri, bool allowProbe = true)
    {
        if (_entries.IsEmpty)
        {
            return new ProtocolAttempt(HttpVersion.Version20, IsProbe: false);
        }

        var key = new EndpointKey(uri.Scheme, uri.Host, uri.Port);
        if (!_entries.TryGetValue(key, out var state) || Volatile.Read(ref state.Demoted) == 0)
        {
            return new ProtocolAttempt(HttpVersion.Version20, IsProbe: false);
        }

        lock (state.Gate)
        {
            if (state.Demoted == 0)
            {
                return new ProtocolAttempt(HttpVersion.Version20, IsProbe: false);
            }

            if (_time.GetElapsedTime(state.DemotedAtTimestamp) < state.Cooldown)
            {
                return new ProtocolAttempt(HttpVersion.Version11, IsProbe: false);
            }

            if (!allowProbe || state.ProbeInFlight)
            {
                return new ProtocolAttempt(HttpVersion.Version11, IsProbe: false);
            }

            state.ProbeInFlight = true;
            return new ProtocolAttempt(HttpVersion.Version20, IsProbe: true);
        }
    }

    internal void ReportStreamCompleted(Uri uri, Version responseVersion, ProtocolAttempt attempt)
    {
        if (!attempt.IsProbe && _entries.IsEmpty)
        {
            return;
        }

        var key = new EndpointKey(uri.Scheme, uri.Host, uri.Port);
        if (!_entries.TryGetValue(key, out var state))
        {
            return;
        }

        if (!attempt.IsProbe
            && Volatile.Read(ref state.ConsecutiveH2Failures) == 0
            && Volatile.Read(ref state.Demoted) == 0)
        {
            return;
        }

        lock (state.Gate)
        {
            if (responseVersion.Major >= 2)
            {
                if (!attempt.IsProbe && state.ProbeInFlight)
                {
                    // A pre-demotion HTTP/2 request succeeded while a probe is in flight; let the probe finish and decide.
                    state.ConsecutiveH2Failures = 0;
                    return;
                }

                var restored = state.Demoted != 0 || attempt.IsProbe;
                state.ConsecutiveH2Failures = 0;
                state.DemotionLevel = 0;
                state.Cooldown = TimeSpan.Zero;
                state.DemotedAtTimestamp = 0;
                Volatile.Write(ref state.Demoted, 0);
                state.ProbeInFlight = false;
                if (restored)
                {
                    ForgeLog.Info("provider", $"HTTP/2 probe succeeded for {key.Host}:{key.Port}; restored HTTP/2.");
                }
            }
            else if (attempt.IsProbe)
            {
                // Server negotiated HTTP/1.1 even when offered HTTP/2; clear demotion so normal requests proceed without probing.
                state.ConsecutiveH2Failures = 0;
                state.DemotionLevel = 0;
                state.Cooldown = TimeSpan.Zero;
                state.DemotedAtTimestamp = 0;
                Volatile.Write(ref state.Demoted, 0);
                state.ProbeInFlight = false;
            }
        }
    }

    internal void ReportStreamTransportFailure(Uri uri, Version responseVersion, ProtocolAttempt attempt, HttpRequestError error)
    {
        if (responseVersion.Major < 2 || error is not (HttpRequestError.ResponseEnded or HttpRequestError.HttpProtocolError))
        {
            if (attempt.IsProbe)
            {
                ReleaseProbe(uri, attempt);
            }

            return;
        }

        var key = new EndpointKey(uri.Scheme, uri.Host, uri.Port);
        var state = GetOrAddState(key);

        lock (state.Gate)
        {
            if (attempt.IsProbe)
            {
                state.ProbeInFlight = false;
                state.ConsecutiveH2Failures = 0;
                state.DemotionLevel = Math.Min(state.DemotionLevel + 1, CooldownSchedule.Length);
                state.Cooldown = CooldownFor(state.DemotionLevel);
                state.DemotedAtTimestamp = _time.GetTimestamp();
                Volatile.Write(ref state.Demoted, 1);
                ForgeLog.Warn(
                    "provider",
                    $"HTTP/2 probe failed ({error}) for {key.Host}:{key.Port}; keeping HTTP/1.1 for {state.Cooldown.TotalMinutes:0} min.");
                return;
            }

            if (state.Demoted != 0)
            {
                // Already demoted: concurrent in-flight HTTP/2 requests that fail during the same drop must not escalate cooldown.
                return;
            }

            state.ConsecutiveH2Failures++;
            if (state.ConsecutiveH2Failures >= FailureThreshold)
            {
                state.ConsecutiveH2Failures = 0;
                state.DemotionLevel = Math.Min(state.DemotionLevel + 1, CooldownSchedule.Length);
                state.Cooldown = CooldownFor(state.DemotionLevel);
                state.DemotedAtTimestamp = _time.GetTimestamp();
                Volatile.Write(ref state.Demoted, 1);
                ForgeLog.Warn(
                    "provider",
                    $"Endpoint {key.Host}:{key.Port} dropped HTTP/2 mid-stream {FailureThreshold} times in a row ({error}); falling back to HTTP/1.1 for {state.Cooldown.TotalMinutes:0} min.");
            }
        }
    }

    internal void ReleaseProbe(Uri uri, ProtocolAttempt attempt)
    {
        if (!attempt.IsProbe)
        {
            return;
        }

        var key = new EndpointKey(uri.Scheme, uri.Host, uri.Port);
        if (!_entries.TryGetValue(key, out var state))
        {
            return;
        }

        lock (state.Gate)
        {
            state.ProbeInFlight = false;
        }
    }

    public void Clear() => _entries.Clear();

    private EndpointState GetOrAddState(EndpointKey key)
    {
        if (_entries.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (_entries.Count >= MaxEntries)
        {
            EvictOne();
        }

        return _entries.GetOrAdd(key, _ => new EndpointState(_time.GetTimestamp()));
    }

    private void EvictOne()
    {
        lock (_evictGate)
        {
            if (_entries.Count < MaxEntries)
            {
                return;
            }

            EndpointKey? healthyKey = null;
            EndpointState? healthyState = null;
            EndpointKey? expiredKey = null;
            EndpointState? expiredState = null;
            EndpointKey? oldestKey = null;
            EndpointState? oldestState = null;
            var oldestStamp = long.MaxValue;

            foreach (var (k, s) in _entries)
            {
                lock (s.Gate)
                {
                    if (s.ProbeInFlight)
                    {
                        continue;
                    }

                    if (s.Demoted == 0 && s.ConsecutiveH2Failures == 0)
                    {
                        healthyKey = k;
                        healthyState = s;
                        break;
                    }

                    if (s.Demoted != 0 && _time.GetElapsedTime(s.DemotedAtTimestamp) >= s.Cooldown)
                    {
                        expiredKey = k;
                        expiredState = s;
                    }

                    var stamp = s.Demoted != 0 ? s.DemotedAtTimestamp : s.CreatedAtTimestamp;
                    if (stamp < oldestStamp)
                    {
                        oldestStamp = stamp;
                        oldestKey = k;
                        oldestState = s;
                    }
                }
            }

            var victimKey = healthyKey ?? expiredKey ?? oldestKey;
            var victimState = healthyState ?? expiredState ?? oldestState;
            if (victimKey is { } key && victimState is not null)
            {
                lock (victimState.Gate)
                {
                    if (!victimState.ProbeInFlight)
                    {
                        _entries.TryRemove(new KeyValuePair<EndpointKey, EndpointState>(key, victimState));
                    }
                }
            }
        }
    }

    private static TimeSpan CooldownFor(int level) =>
        CooldownSchedule[Math.Clamp(level - 1, 0, CooldownSchedule.Length - 1)];

    private readonly struct EndpointKey(string scheme, string host, int port) : IEquatable<EndpointKey>
    {
        public string Scheme { get; } = scheme;

        public string Host { get; } = host;

        public int Port { get; } = port;

        public bool Equals(EndpointKey other) =>
            Port == other.Port
            && string.Equals(Scheme, other.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is EndpointKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(Scheme),
                StringComparer.OrdinalIgnoreCase.GetHashCode(Host),
                Port);
    }

    private sealed class EndpointState(long createdAtTimestamp)
    {
        public readonly Lock Gate = new();
        public readonly long CreatedAtTimestamp = createdAtTimestamp;
        public int ConsecutiveH2Failures;
        public int DemotionLevel;
        public int Demoted;
        public long DemotedAtTimestamp;
        public TimeSpan Cooldown;
        public bool ProbeInFlight;
    }
}
