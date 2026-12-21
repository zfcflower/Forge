namespace Forge.Abstractions;

/// <summary>Whether a pending inbox message is the person's own input or a harness receipt/report.</summary>
public enum SessionInboxKind { User, Synthetic }

/// <summary>How a pending input should reach the session: at the next tool-batch boundary (<c>steer</c>) or as its own turn (<c>queue</c>).</summary>
public enum SessionInboxDelivery { Steer, Queue }

/// <summary>
/// One persisted pending input of a session (<c>session_inbox</c>). The store is the source of truth and the composer
/// queue is its live projection; daemon <c>wake_on_restart</c> semantics are deliberately absent, a pending row comes back
/// as a paused queue item when the session is reopened.
/// </summary>
public sealed record SessionInboxItem(
    string Id,
    string SessionId,
    SessionInboxKind Kind,
    SessionInboxDelivery Delivery,
    string Text,
    IReadOnlyList<ContentBlock>? Attachments = null,
    string? SyntheticSource = null,
    string? SyntheticDescription = null,
    bool Receipt = false,
    string? InputId = null,
    DateTimeOffset EnqueuedAt = default)
{
    /// <summary>For a reply receipt: the session whose turn produced it (null for a sub-agent report); carried for #41.</summary>
    public string? FromSessionId { get; init; }

    /// <summary>The structured mention blocks of the prompt, kept beside <see cref="Text"/> and <see cref="Attachments"/>.</summary>
    public IReadOnlyList<ContentBlock>? Mentions { get; init; }

    /// <summary>The user-role message this input becomes when the turn or running agent takes it.</summary>
    public ChatMessage ToMessage()
    {
        var blocks = PromptMentions.BuildUserContent(Text, Attachments ?? [], Mentions ?? []);
        if (Kind == SessionInboxKind.Synthetic)
        {
            return new ChatMessage(MessageRole.User, blocks)
            {
                Kind = MessageKind.Synthetic,
                Source = SyntheticSource ?? SyntheticSources.Background,
                Description = SyntheticDescription,
            };
        }

        return new ChatMessage(MessageRole.User, blocks);
    }
}

/// <summary>Result of an idempotent inbox enqueue: <see cref="Created"/> is false when an earlier input id owned the item.</summary>
public sealed record SessionInboxEnqueueResult(SessionInboxItem Item, bool Created);

/// <summary>An input id was already used by another session, another kind of request, or another inbox item.</summary>
public sealed class SessionInputConflictException(string resource, string message) : Exception(message)
{
    public string Resource { get; } = resource;
}

/// <summary>Persisted pending inputs of sessions, with idempotent enqueue by input id.</summary>
public interface ISessionInboxStore
{
    Task<SessionInboxEnqueueResult> EnqueueAsync(SessionInboxItem item, CancellationToken ct);

    Task<IReadOnlyList<SessionInboxItem>> ListInboxAsync(string sessionId, CancellationToken ct);

    Task<bool> CancelAsync(string sessionId, string itemId, CancellationToken ct);

    Task<bool> ChangeDeliveryAsync(string sessionId, string itemId, SessionInboxDelivery delivery, CancellationToken ct);

    /// <summary>Removes a row once its turn/interjection took it; the input-id record stays for retry dedupe.</summary>
    Task<bool> RemoveAsync(string itemId, CancellationToken ct);
}

/// <summary>One staged rewind: a write-ahead row written before files are restored, cleared when committed or undone.</summary>
public sealed record SessionRevertRecord(
    string SessionId,
    long FromSeq,
    int FromTurn,
    string RestoreJson,
    DateTimeOffset StagedAt);

/// <summary>Persisted staged rewinds (the write-ahead log around worktree file restoration).</summary>
public interface ISessionRevertStore
{
    Task StageAsync(SessionRevertRecord record, CancellationToken ct);

    Task<SessionRevertRecord?> GetStagedAsync(string sessionId, CancellationToken ct);

    Task<IReadOnlyList<SessionRevertRecord>> ListStagedAsync(CancellationToken ct);

    Task<bool> DeleteStagedAsync(string sessionId, CancellationToken ct);
}

/// <summary>Scopes a paired remote device may exercise; the local install token implicitly holds every scope.</summary>
[Flags]
public enum RemoteDeviceScopes
{
    None = 0,
    Read = 1,
    Chat = 2,
    Manage = 4,
    Approve = 8,
    All = Read | Chat | Manage | Approve,
}

/// <summary>A paired phone/remote client. The token itself is never stored, only its SHA-256 hash.</summary>
public sealed record RemoteDevice(
    string Id,
    string Name,
    string TokenHash,
    RemoteDeviceScopes Scopes,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastSeenAt = null,
    DateTimeOffset? RevokedAt = null,
    string? PushToken = null,
    string? PushPlatform = null,
    DateTimeOffset? MutedUntil = null)
{
    public bool IsActive => RevokedAt is null;
}

/// <summary>Paired remote devices, their scopes, push registration and revocation.</summary>
public interface IRemoteDeviceStore
{
    Task<RemoteDevice> CreateAsync(RemoteDevice device, CancellationToken ct);

    Task<RemoteDevice?> FindByTokenHashAsync(string tokenHash, CancellationToken ct);

    Task<RemoteDevice?> GetDeviceAsync(string deviceId, CancellationToken ct);

    Task<IReadOnlyList<RemoteDevice>> ListDevicesAsync(CancellationToken ct);

    Task<bool> RevokeAsync(string deviceId, DateTimeOffset at, CancellationToken ct);

    Task<bool> SetScopesAsync(string deviceId, RemoteDeviceScopes scopes, CancellationToken ct);

    Task<bool> SetPushAsync(
        string deviceId,
        string? pushToken,
        string? platform,
        DateTimeOffset? mutedUntil,
        CancellationToken ct);

    Task TouchDeviceAsync(string deviceId, DateTimeOffset at, CancellationToken ct);
}

/// <summary>Metadata of one uploaded media blob; the bytes live under the app data directory.</summary>
public sealed record MediaBlob(
    string Id,
    string? SessionId,
    string FileName,
    string ContentType,
    long SizeBytes,
    string Sha256,
    DateTimeOffset CreatedAt);

/// <summary>Media blob metadata registry.</summary>
public interface IMediaBlobStore
{
    Task AddAsync(MediaBlob blob, CancellationToken ct);

    Task<MediaBlob?> GetMediaAsync(string id, CancellationToken ct);

    Task<bool> DeleteMediaAsync(string id, CancellationToken ct);
}

/// <summary>One durable notification for paired devices (approval/question/turn done/unread/push feed).</summary>
public sealed record RemoteNotification(
    long Id,
    string? SessionId,
    string Kind,
    string Title,
    string Body,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt = null,
    string? DedupeKey = null);

/// <summary>Durable notification feed and read state.</summary>
public interface INotificationFeedStore
{
    Task<RemoteNotification> AddAsync(
        string? sessionId,
        string kind,
        string title,
        string body,
        string? dedupeKey,
        DateTimeOffset createdAt,
        CancellationToken ct);

    Task<IReadOnlyList<RemoteNotification>> ListNotificationsAsync(int limit, bool unreadOnly, CancellationToken ct);

    Task<bool> MarkReadAsync(long id, DateTimeOffset at, CancellationToken ct);

    Task<int> MarkAllReadAsync(DateTimeOffset at, CancellationToken ct);
}

/// <summary>One persisted generic form (#28); <see cref="SchemaJson"/> and <see cref="ResponseJson"/> are validated by the form service.</summary>
public sealed record TypedFormRecord(
    string Id,
    string? SessionId,
    string Title,
    string SchemaJson,
    string? ResponseJson,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CancelledAt = null);

/// <summary>Persistence of typed forms.</summary>
public interface ITypedFormStore
{
    Task<TypedFormRecord> AddAsync(TypedFormRecord record, CancellationToken ct);

    Task<TypedFormRecord?> GetFormAsync(string id, CancellationToken ct);

    Task<IReadOnlyList<TypedFormRecord>> ListFormsAsync(string? sessionId, string? status, CancellationToken ct);

    Task<bool> CompleteFormAsync(
        string id,
        string status,
        string? responseJson,
        DateTimeOffset updatedAt,
        DateTimeOffset? cancelledAt,
        CancellationToken ct);
}

/// <summary>One device's last read position of a session (multi-device read sync beside the global unread flag).</summary>
public sealed record SessionReadMark(string SessionId, string DeviceId, DateTimeOffset ReadAt);

/// <summary>One generic API input idempotency record (<c>api_inputs</c>).</summary>
public sealed record ApiInputRecord(string InputId, string Kind, string? SessionId, string ResultJson, DateTimeOffset CreatedAt);
