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
}
