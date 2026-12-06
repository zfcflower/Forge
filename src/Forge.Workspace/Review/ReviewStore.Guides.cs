using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Forge.Workspace;

public sealed partial class ReviewStore
{
    /// <summary>The key a review of the branch is stored under, since <c>review_guides.step_id</c> is never null.</summary>
    private const string BranchGuideStep = "";

    /// <summary>
    /// Stores one reviewer's guide for the review of a step (or of the branch, when <paramref name="stepId"/> is blank),
    /// replacing the guide an earlier review of the same target left: the last review of a step is the one a person reopening
    /// it wants to read, and keeping older ones would need a review id no row carries. An empty guide writes nothing and
    /// leaves an earlier one in place - a reviewer that only reported findings did not withdraw what the last one said.
    /// </summary>
    public async Task SaveGuideAsync(
        string workspacePath,
        string sessionId,
        string? stepId,
        ReviewGuideContent guide,
        string? headCommit,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(guide);
        if (guide.IsEmpty)
        {
            return;
        }

        var key = string.IsNullOrWhiteSpace(stepId) ? BranchGuideStep : stepId;
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO review_guides (workspace_path, session_id, step_id, summary, reading_order_json, head_commit, at)
            VALUES ($workspace, $session, $step, $summary, $order, $head, $at)
            ON CONFLICT (workspace_path, session_id, step_id) DO UPDATE SET
                summary = excluded.summary, reading_order_json = excluded.reading_order_json,
                head_commit = excluded.head_commit, at = excluded.at;
            """;
        command.Parameters.AddWithValue("$workspace", workspacePath);
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$step", key);
        command.Parameters.AddWithValue("$summary", (object?)guide.Summary ?? DBNull.Value);
        command.Parameters.AddWithValue("$order", JsonSerializer.Serialize(guide.ReadingOrder, WorkspaceJsonContext.Default.IReadOnlyListReviewReadingStep));
        command.Parameters.AddWithValue("$head", (object?)headCommit ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", FormatTimestamp(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The guide of one review target: the step's when <paramref name="stepId"/> names one, the branch's when it is blank.
    /// Null when no review of that target left one.
    /// </summary>
    public async Task<StoredReviewGuide?> GetGuideAsync(string workspacePath, string sessionId, string? stepId = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT summary, reading_order_json, head_commit, at
            FROM review_guides
            WHERE workspace_path = $workspace AND session_id = $session AND step_id = $step
            """;
        command.Parameters.AddWithValue("$workspace", workspacePath);
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$step", string.IsNullOrWhiteSpace(stepId) ? BranchGuideStep : stepId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var summary = reader.IsDBNull(0) ? null : reader.GetString(0);
        var order = JsonSerializer.Deserialize(reader.GetString(1), WorkspaceJsonContext.Default.IReadOnlyListReviewReadingStep) ?? [];
        return new StoredReviewGuide(
            workspacePath,
            sessionId,
            string.IsNullOrWhiteSpace(stepId) ? null : stepId,
            new ReviewGuideContent(summary, order),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            ParseTimestamp(reader.GetString(3)));
    }

    /// <summary>Every guide of one session, newest first: what a panel showing "the last review" of several steps reads.</summary>
    public async Task<IReadOnlyList<StoredReviewGuide>> GetGuidesAsync(string workspacePath, string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT step_id, summary, reading_order_json, head_commit, at
            FROM review_guides
            WHERE workspace_path = $workspace AND session_id = $session
            ORDER BY at DESC
            """;
        command.Parameters.AddWithValue("$workspace", workspacePath);
        command.Parameters.AddWithValue("$session", sessionId);
        var guides = new List<StoredReviewGuide>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var step = reader.GetString(0);
            var summary = reader.IsDBNull(1) ? null : reader.GetString(1);
            var order = JsonSerializer.Deserialize(reader.GetString(2), WorkspaceJsonContext.Default.IReadOnlyListReviewReadingStep) ?? [];
            guides.Add(new StoredReviewGuide(
                workspacePath,
                sessionId,
                step.Length == 0 ? null : step,
                new ReviewGuideContent(summary, order),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                ParseTimestamp(reader.GetString(4))));
        }

        return guides;
    }
}
