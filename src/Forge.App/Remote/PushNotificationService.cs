using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Forge.Abstractions;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Remote;

/// <summary>
/// Durable notification feed and offline push fan-out (#26). Every notification is recorded in the store and published on
/// the SSE hub for online clients; devices that registered a push token additionally receive a best-effort relay POST
/// when <c>FORGE_PUSH_RELAY</c> names a relay URL, respecting per-device mute and a per-minute throttle so one session's
/// event burst cannot flood a phone.
/// </summary>
internal sealed class PushNotificationService : IAsyncDisposable
{
    public const string RelayVariable = "FORGE_PUSH_RELAY";
    private const int MaxPushesPerMinutePerDevice = 30;

    private readonly INotificationFeedStore feed;
    private readonly IRemoteDeviceStore devices;
    private readonly ApiEventHub hub;
    private readonly HttpClient? http;
    private readonly string? relayUrl;
    private readonly Channel<PushJob> queue = Channel.CreateBounded<PushJob>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest,
    });
    private readonly ConcurrentDictionary<string, Queue<long>> pushWindows = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private bool disposed;

    public PushNotificationService(INotificationFeedStore feed, IRemoteDeviceStore devices, ApiEventHub hub)
    {
        this.feed = feed ?? throw new ArgumentNullException(nameof(feed));
        this.devices = devices ?? throw new ArgumentNullException(nameof(devices));
        this.hub = hub ?? throw new ArgumentNullException(nameof(hub));
        var relay = Environment.GetEnvironmentVariable(RelayVariable);
        if (!string.IsNullOrWhiteSpace(relay) && Uri.TryCreate(relay.Trim(), UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https")
        {
            relayUrl = uri.ToString();
            http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        }

        worker = Task.Run(() => RunAsync(stop.Token), CancellationToken.None);
    }

    public async Task<RemoteNotification> NotifyAsync(
        string? sessionId,
        string kind,
        string title,
        string body,
        string? dedupeKey,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        var now = DateTimeOffset.UtcNow;
        var notification = await feed.AddAsync(sessionId, kind, title ?? string.Empty, body ?? string.Empty, dedupeKey, now, ct)
            .ConfigureAwait(false);
        if (hub.RecordsEvents)
        {
            hub.Publish(
                "notification",
                sessionId,
                writer =>
                {
                    writer.WriteNumber("id", notification.Id);
                    writer.WriteString("kind", notification.Kind);
                    writer.WriteString("title", notification.Title);
                    writer.WriteString("body", notification.Body);
                    writer.WriteNumber("createdAt", notification.CreatedAt.ToUnixTimeMilliseconds());
                    if (notification.DedupeKey is not null)
                    {
                        writer.WriteString("dedupeKey", notification.DedupeKey);
                    }
                });
        }

        if (relayUrl is not null)
        {
            queue.Writer.TryWrite(new PushJob(notification));
        }

        return notification;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var job in queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await FanOutAsync(job.Notification, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
                {
                    AppLogs.Approval.ZLogWarning($"push fan-out for notification {job.Notification.Id} failed: {exception.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task FanOutAsync(RemoteNotification notification, CancellationToken ct)
    {
        if (relayUrl is null || http is null)
        {
            return;
        }

        var all = await devices.ListDevicesAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        foreach (var device in all)
        {
            if (!device.IsActive || string.IsNullOrWhiteSpace(device.PushToken) || device.MutedUntil is { } muted && muted > now)
            {
                continue;
            }

            if (!AllowPush(device.Id, now))
            {
                continue;
            }

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("token", device.PushToken);
                writer.WriteString("platform", device.PushPlatform ?? string.Empty);
                writer.WriteStartObject("notification");
                writer.WriteNumber("id", notification.Id);
                writer.WriteString("kind", notification.Kind);
                if (notification.SessionId is not null)
                {
                    writer.WriteString("sessionId", notification.SessionId);
                }

                writer.WriteString("title", notification.Title);
                writer.WriteString("body", notification.Body);
                writer.WriteNumber("createdAt", notification.CreatedAt.ToUnixTimeMilliseconds());
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, relayUrl)
            {
                Content = new ByteArrayContent(buffer.GetBuffer(), 0, (int)buffer.Length),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            try
            {
                using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    AppLogs.Approval.ZLogWarning($"push relay rejected notification {notification.Id} for device {device.Id}: {(int)response.StatusCode}");
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                AppLogs.Approval.ZLogWarning($"push relay unreachable for notification {notification.Id}: {exception.Message}");
            }
        }
    }

    private bool AllowPush(string deviceId, DateTimeOffset now)
    {
        lock (pushWindows)
        {
            if (!pushWindows.TryGetValue(deviceId, out var window))
            {
                window = new Queue<long>();
                pushWindows[deviceId] = window;
            }

            var cutoff = (now - TimeSpan.FromMinutes(1)).UtcTicks;
            while (window.Count > 0 && window.Peek() <= cutoff)
            {
                window.Dequeue();
            }

            if (window.Count >= MaxPushesPerMinutePerDevice)
            {
                return false;
            }

            window.Enqueue(now.UtcTicks);
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        queue.Writer.TryComplete();
        stop.Cancel();
        try
        {
            await worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            stop.Dispose();
            http?.Dispose();
        }
    }

    private sealed record PushJob(RemoteNotification Notification);
}
