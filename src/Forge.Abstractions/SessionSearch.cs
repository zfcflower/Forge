namespace Forge.Abstractions;

/// <summary>One search over session titles, user/assistant text and completed compaction summaries.</summary>
public sealed record SessionSearchQuery(
    string? Query,
    string? SessionId = null,
    string? ProjectId = null,
    string? Directory = null,
    bool? Subagents = null,
    int? Limit = null,
    int? Offset = null);

/// <summary>One indexed source of a matched session. <see cref="MessageId"/> is null for a title hit.</summary>
public sealed record SessionSearchMatch(string? MessageId, string Type, DateTimeOffset At, string Text);

/// <summary>A session matched by a search, with up to three source matches.</summary>
public sealed record SessionSearchHitSession(SessionInfo Session, IReadOnlyList<SessionSearchMatch> Matches);

/// <summary>Either a list of sessions or search results; <see cref="Next"/> is the offset of the next listed page.</summary>
public sealed record SessionSearchResult(
    IReadOnlyList<SessionSearchHitSession>? Results = null,
    IReadOnlyList<SessionInfo>? Sessions = null,
    int? Next = null);

public sealed record SessionReadQuery(
    string SessionId,
    string? MessageId = null,
    string Direction = "around",
    int Limit = 7,
    bool Full = false);

/// <summary>One visible transcript row returned by a session read: a stored message or a compaction row.</summary>
public sealed record SessionReadRow(
    string MessageId,
    string Type,
    DateTimeOffset At,
    ChatMessage? Message = null,
    CompactionRecord? Compaction = null,
    long Seq = 0);

public sealed record SessionReadResult(
    SessionInfo Session,
    IReadOnlyList<SessionReadRow> Messages,
    string? Older = null,
    string? Newer = null);

/// <summary>Cross-session full-text search and transcript paging (OpenCode's <c>opencode.session.search/read</c> backing service).</summary>
public interface ISessionSearchStore
{
    Task<SessionSearchResult> SearchSessionsAsync(SessionSearchQuery query, CancellationToken ct);

    /// <summary>Reads a page of visible rows; null when the session does not exist. Throws <see cref="SessionMessageNotFoundException"/> for a missing anchor.</summary>
    Task<SessionReadResult?> ReadSessionPageAsync(SessionReadQuery query, CancellationToken ct);
}

public sealed class SessionMessageNotFoundException(string sessionId, string messageId)
    : Exception($"Message {messageId} not found in session {sessionId}")
{
    public string SessionId { get; } = sessionId;

    public string MessageId { get; } = messageId;
}

public sealed class SessionSearchUnavailableException(string message) : Exception(message);
