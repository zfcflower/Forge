namespace Forge.Abstractions;

/// <summary>One synthetic message (a sub-agent report or a leftover notice) queued for delivery to a session.</summary>
public sealed record PendingSessionMessage(
    string Id,
    string SessionId,
    ChatMessage Message,
    string? FromSessionId,
    DateTimeOffset CreatedAt);

/// <summary>
/// Durable outbox for synthetic session deliveries: a report is recorded before delivery is attempted and removed only
/// after the delivery seam accepted it, so a failed delivery or a crash does not lose the message.
/// </summary>
public interface ISessionMessageOutbox
{
    Task<PendingSessionMessage> EnqueueAsync(
        string sessionId,
        ChatMessage message,
        string? fromSessionId,
        CancellationToken ct = default);

    Task<IReadOnlyList<PendingSessionMessage>> ListPendingAsync(string sessionId, CancellationToken ct = default);

    Task<IReadOnlyList<PendingSessionMessage>> ListAllPendingAsync(CancellationToken ct = default);

    Task<bool> RemovePendingAsync(string id, CancellationToken ct = default);
}
