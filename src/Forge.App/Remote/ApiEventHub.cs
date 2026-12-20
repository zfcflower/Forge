using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Forge.App.Remote;

/// <summary>One sequenced realtime event of the remote API; <see cref="DataJson"/> is the JSON object written under <c>data</c>.</summary>
internal sealed record ApiEvent(long Seq, string Type, string? SessionId, string DataJson, DateTimeOffset At);

/// <summary>A newly attached SSE subscriber: replay backlog (if the ring still holds it), resync flag, and live reader.</summary>
internal sealed record ApiEventSubscription(
    IReadOnlyList<ApiEvent> Backlog,
    bool NeedsResync,
    ChannelReader<ApiEvent> Reader,
    IDisposable Registration);

/// <summary>
/// Bounded in-process event journal and fan-out for SSE clients (#13/#17). Every event has a monotonic sequence; a client
/// reconnecting with <c>Last-Event-ID</c>/<c>after</c> gets the events still in the ring, or a <c>resync</c> marker when the
/// ring has already dropped past its cursor. Slow subscribers lose the oldest queued events (the gap tells them to resync)
/// instead of growing server memory; publishing with no subscribers is nearly free.
/// </summary>
internal sealed class ApiEventHub
{
    public const int DefaultCapacity = 4096;

    private readonly int capacity;
    private readonly Lock gate = new();
    private readonly Queue<ApiEvent> ring = new();
    private readonly List<Registration> registrations = [];
    private long sequence;
    private long oldestRetained = 1;
    private bool everSubscribed;

    public ApiEventHub(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        this.capacity = capacity;
    }

    public bool HasSubscribers
    {
        get
        {
            lock (gate)
            {
                return registrations.Count > 0;
            }
        }
    }

    /// <summary>
    /// True once a client has ever connected: from then on every event is journaled even while the phone is offline, so a
    /// reconnect carrying its last event id replays the gap instead of silently missing it. Before the first connection
    /// nothing is recorded for streaming agent events.
    /// </summary>
    public bool RecordsEvents
    {
        get
        {
            lock (gate)
            {
                return everSubscribed || registrations.Count > 0;
            }
        }
    }

    public long LatestSeq
    {
        get
        {
            lock (gate)
            {
                return sequence;
            }
        }
    }

    /// <summary>Publishes one event; <paramref name="writeData"/> writes the event's data object (or null for an empty object).</summary>
    public ApiEvent Publish(string type, string? sessionId, Action<Utf8JsonWriter>? writeData = null)
    {
        string dataJson;
        using (var buffer = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writeData?.Invoke(writer);
                writer.WriteEndObject();
            }

            dataJson = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }

        return PublishJson(type, sessionId, dataJson);
    }

    public ApiEvent PublishJson(string type, string? sessionId, string dataJson)
    {
        var now = DateTimeOffset.UtcNow;
        lock (gate)
        {
            var apiEvent = new ApiEvent(++sequence, type, sessionId, dataJson, now);
            ring.Enqueue(apiEvent);
            while (ring.Count > capacity)
            {
                ring.Dequeue();
                oldestRetained++;
            }

            foreach (var registration in registrations)
            {
                registration.Reader.TryWrite(apiEvent);
            }

            return apiEvent;
        }
    }

    /// <summary>Subscribes an SSE client from <paramref name="afterSeq"/> (null = only new events).</summary>
    public ApiEventSubscription Subscribe(long? afterSeq)
    {
        var channel = Channel.CreateBounded<ApiEvent>(
            new BoundedChannelOptions(1024)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
        lock (gate)
        {
            everSubscribed = true;
            var backlog = new List<ApiEvent>();
            var resync = false;
            if (afterSeq is { } cursor && cursor < sequence)
            {
                if (cursor + 1 < oldestRetained)
                {
                    resync = true;
                }
                else
                {
                    foreach (var item in ring)
                    {
                        if (item.Seq > cursor)
                        {
                            backlog.Add(item);
                        }
                    }
                }
            }
            else if (afterSeq is { } future && future > sequence)
            {
                resync = true;
            }

            var registration = new Registration(this, channel.Writer);
            registrations.Add(registration);
            return new ApiEventSubscription(backlog, resync, channel.Reader, registration);
        }
    }

    /// <summary>Formats one event as an SSE frame (<c>id: seq\nevent: type\ndata: {...}\n\n</c>).</summary>
    public static byte[] FormatSse(ApiEvent apiEvent)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("seq", apiEvent.Seq);
            writer.WriteString("type", apiEvent.Type);
            if (apiEvent.SessionId is null)
            {
                writer.WriteNull("sessionID");
            }
            else
            {
                writer.WriteString("sessionID", apiEvent.SessionId);
            }

            writer.WriteNumber("at", apiEvent.At.ToUnixTimeMilliseconds());
            writer.WritePropertyName("data");
            writer.WriteRawValue(apiEvent.DataJson, skipInputValidation: true);
            writer.WriteEndObject();
        }

        var header = Encoding.UTF8.GetBytes(
            "id: " + apiEvent.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n"
            + "event: " + apiEvent.Type + "\n"
            + "data: ");
        var frame = new byte[header.Length + (int)buffer.Length + 2];
        Buffer.BlockCopy(header, 0, frame, 0, header.Length);
        Buffer.BlockCopy(buffer.GetBuffer(), 0, frame, header.Length, (int)buffer.Length);
        frame[^2] = (byte)'\n';
        frame[^1] = (byte)'\n';
        return frame;
    }

    public static byte[] FormatSseResync(long latestSeq) =>
        Encoding.UTF8.GetBytes(
            "event: resync\ndata: {\"seq\":" + latestSeq.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}\n\n");

    private sealed class Registration(ApiEventHub hub, ChannelWriter<ApiEvent> reader) : IDisposable
    {
        public ChannelWriter<ApiEvent> Reader { get; } = reader;

        public void Dispose()
        {
            lock (hub.gate)
            {
                hub.registrations.Remove(this);
            }

            Reader.TryComplete();
        }
    }
}
