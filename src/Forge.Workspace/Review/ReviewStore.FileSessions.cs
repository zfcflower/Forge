namespace Forge.Workspace;

public sealed partial class ReviewStore
{
    /// <summary>
    /// The review chat session this file's comments belong to, or null when none was opened yet. One file, one chat: the
    /// comments about a file are one conversation, and keeping the mapping here is what makes a reopened review find the
    /// conversation it already had instead of starting a second one about the same file.
    /// </summary>
    public async Task<string?> GetFileSessionAsync(string workspacePath, string sessionId, string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(filePath);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT child_session_id FROM review_file_sessions
            WHERE workspace_path = $workspace AND session_id = $session AND file_path = $file
            """;
        command.Parameters.AddWithValue("$workspace", workspacePath);
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$file", filePath);
        var answer = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return answer is string id && id.Length > 0 ? id : null;
    }

    /// <summary>Records which review chat a file's comments go to, replacing an earlier mapping for the same file.</summary>
    public async Task SetFileSessionAsync(string workspacePath, string sessionId, string filePath, string childSessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(childSessionId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO review_file_sessions (workspace_path, session_id, file_path, child_session_id, at)
            VALUES ($workspace, $session, $file, $child, $at)
            ON CONFLICT (workspace_path, session_id, file_path) DO UPDATE SET
                child_session_id = excluded.child_session_id, at = excluded.at;
            """;
        command.Parameters.AddWithValue("$workspace", workspacePath);
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$file", filePath);
        command.Parameters.AddWithValue("$child", childSessionId);
        command.Parameters.AddWithValue("$at", FormatTimestamp(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
