using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Services;
using Forge.Core.Agents;

namespace Forge.App.ViewModels;

/// <summary>The window's side of the loopback HTTP API (<see cref="LocalApiServer"/>): UI-thread admission of requests.</summary>
internal sealed partial class MainWindowViewModel
{
    /// <summary>
    /// Admits <c>POST /api/session/:sessionID/compact</c> idempotently on the UI thread. Returns the HTTP response: the
    /// admitted inbox-shaped item on 200, <c>SessionNotFoundError</c> 404, or <c>ConflictError</c> 409 for a closed or
    /// sub-agent session or an input id held by another session/record.
    /// </summary>
    internal Task<LocalApiResponse> CompactSessionFromApiAsync(
        string sessionId,
        string? inputId,
        string? delivery,
        CancellationToken ct) =>
        CompactSessionFromApiAsync(
            sessionId,
            inputId,
            delivery,
            disposed || closing,
            token => BackgroundRead.RunAsync(
                readToken => composition.Sessions.GetSessionAsync(sessionId, readToken),
                token),
            info => composition.Runtimes.Get(info),
            id => sessions.TryGetValue(id, out var workspace) ? workspace.OnAgentEvent : null,
            ct);

    internal static async Task<LocalApiResponse> CompactSessionFromApiAsync(
        string sessionId,
        string? inputId,
        string? delivery,
        bool unavailable,
        Func<CancellationToken, Task<SessionInfo?>> readSession,
        Func<SessionInfo, SessionRuntime> runtimeFor,
        Func<string, Action<AgentEvent>?> sinkFor,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(readSession);
        ArgumentNullException.ThrowIfNull(runtimeFor);
        ArgumentNullException.ThrowIfNull(sinkFor);
        if (unavailable)
        {
            return LocalApiServer.ServiceUnavailable("The application is closing.");
        }

        // Read the window-owned sink synchronously before the first await: the caller marshals this method onto the UI
        // thread, and after an await we may resume on a worker thread.
        var sink = sinkFor(sessionId);
        SessionInfo? info;
        try
        {
            info = await readSession(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            return LocalApiServer.ServiceUnavailable($"Session could not be read: {exception.Message}");
        }

        if (info is null)
        {
            return LocalApiServer.SessionNotFound(sessionId);
        }

        if (info.Status != SessionStatus.Active)
        {
            return LocalApiServer.Conflict(sessionId, $"Session is closed: {sessionId}");
        }

        if (info.ParentSessionId is not null)
        {
            return LocalApiServer.Conflict(sessionId, $"Sub-agent sessions cannot be compacted directly: {sessionId}");
        }

        SessionRuntime runtime;
        try
        {
            runtime = runtimeFor(info);
        }
        catch (ObjectDisposedException)
        {
            return LocalApiServer.ServiceUnavailable("The application is shutting down.");
        }
        catch (InvalidOperationException exception)
        {
            return LocalApiServer.Conflict(sessionId, exception.Message);
        }

        try
        {
            var request = await runtime
                .RequestCompactionAsync(inputId, delivery, sink, ct)
                .ConfigureAwait(false);
            return LocalApiServer.CompactionResponse(request);
        }
        catch (CompactionConflictException exception)
        {
            return LocalApiServer.Conflict(inputId ?? string.Empty, exception.Message);
        }
        catch (ArgumentException exception)
        {
            return LocalApiServer.InvalidRequest(exception.Message);
        }
        catch (ObjectDisposedException)
        {
            return LocalApiServer.ServiceUnavailable("The session's runtime is gone.");
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            return LocalApiServer.ServiceUnavailable($"The compaction request could not be admitted: {exception.Message}");
        }
    }

    /// <summary>
    /// Applies <c>PATCH /api/session/:sessionID</c> on the UI thread: a non-empty <c>title</c> renames the session, an
    /// empty one regenerates it from bounded conversation context.
    /// </summary>
    internal Task<LocalApiResponse> UpdateSessionFromApiAsync(string sessionId, string title, CancellationToken ct) =>
        UpdateSessionFromApiAsync(
            sessionId,
            title,
            disposed || closing,
            token => BackgroundRead.RunAsync(
                readToken => composition.Sessions.GetSessionAsync(sessionId, readToken),
                token),
            (id, value, token) => BackgroundRead.RunAsync(
                readToken => composition.Catalog.RenameAsync(id, value, readToken),
                token),
            info => composition.Runtimes.Get(info),
            (id, value, source) => Retitle(id, value, source),
            ct);

    internal static async Task<LocalApiResponse> UpdateSessionFromApiAsync(
        string sessionId,
        string title,
        bool unavailable,
        Func<CancellationToken, Task<SessionInfo?>> readSession,
        Func<string, string, CancellationToken, Task<bool>> rename,
        Func<SessionInfo, SessionRuntime> runtimeFor,
        Action<string, string, string?> retitled,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(readSession);
        ArgumentNullException.ThrowIfNull(rename);
        ArgumentNullException.ThrowIfNull(runtimeFor);
        ArgumentNullException.ThrowIfNull(retitled);
        if (unavailable)
        {
            return LocalApiServer.ServiceUnavailable("The application is closing.");
        }

        SessionInfo? info;
        try
        {
            info = await readSession(ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            return LocalApiServer.ServiceUnavailable($"Session could not be read: {exception.Message}");
        }

        if (info is null)
        {
            return LocalApiServer.SessionNotFound(sessionId);
        }

        var trimmed = title.Trim();
        if (trimmed.Length > 0)
        {
            bool renamed;
            try
            {
                renamed = await rename(sessionId, trimmed, ct).ConfigureAwait(true);
            }
            catch (ArgumentException exception)
            {
                return LocalApiServer.InvalidRequest(exception.Message);
            }
            catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                return LocalApiServer.ServiceUnavailable($"The rename could not be saved: {exception.Message}");
            }

            if (!renamed)
            {
                return LocalApiServer.SessionNotFound(sessionId);
            }

            retitled(sessionId, trimmed, SessionTitleSource.User);
            return LocalApiServer.SessionTitleResponse(sessionId, trimmed, SessionTitleSource.User);
        }

        if (info.ParentSessionId is not null)
        {
            return LocalApiServer.Conflict(sessionId, $"Sub-agent sessions cannot regenerate a title directly: {sessionId}");
        }

        if (info.Status != SessionStatus.Active)
        {
            return LocalApiServer.Conflict(sessionId, $"Session is closed: {sessionId}");
        }

        SessionRuntime runtime;
        try
        {
            runtime = runtimeFor(info);
        }
        catch (ObjectDisposedException)
        {
            return LocalApiServer.ServiceUnavailable("The application is shutting down.");
        }
        catch (InvalidOperationException exception)
        {
            return LocalApiServer.Conflict(sessionId, exception.Message);
        }

        try
        {
            await runtime.RegenerateTitleAsync(ct).ConfigureAwait(true);
        }
        catch (ObjectDisposedException)
        {
            return LocalApiServer.ServiceUnavailable("The session's runtime is gone.");
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            return LocalApiServer.ServiceUnavailable($"The title could not be regenerated: {exception.Message}");
        }

        SessionInfo? updated;
        try
        {
            updated = await readSession(ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            return LocalApiServer.ServiceUnavailable($"Session could not be read: {exception.Message}");
        }

        if (updated is null)
        {
            return LocalApiServer.SessionNotFound(sessionId);
        }

        retitled(sessionId, updated.Title, updated.TitleSource);
        return LocalApiServer.SessionTitleResponse(sessionId, updated.Title, updated.TitleSource);
    }
}
