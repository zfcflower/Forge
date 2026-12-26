using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Forge.Workspace;

/// <summary>One persisted step review verdict; <see cref="Verdict"/> is the numeric value of Core's verdict enum.</summary>
public sealed record StepVerdictRow(
    string SessionId,
    string StepId,
    int Verdict,
    string? CommitId,
    DateTimeOffset At,
    int Rounds,
    IReadOnlyList<string>? ReviewedShas = null,
    int BlockedRounds = 0);

public sealed partial class ReviewStore
{
    /// <summary>Every step verdict of one session, in no particular order.</summary>
    public async Task<IReadOnlyList<StepVerdictRow>> GetStepVerdictsAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT step_id, verdict, commit_id, at, rounds, reviewed_shas_json, blocked_rounds FROM step_review_verdicts WHERE session_id = $session";
        command.Parameters.AddWithValue("$session", sessionId);
        var rows = new List<StepVerdictRow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new StepVerdictRow(
                sessionId,
                reader.GetString(0),
                reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                ParseTimestamp(reader.GetString(3)),
                reader.GetInt32(4),
                reader.IsDBNull(5) ? null : DeserializeReviewedShas(reader.GetString(5)),
                reader.IsDBNull(6) ? 0 : reader.GetInt32(6)));
        }

        return rows;
    }

    /// <summary>Inserts or replaces the verdict of one (session, step).</summary>
    public async Task SaveStepVerdictAsync(StepVerdictRow row, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentException.ThrowIfNullOrWhiteSpace(row.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(row.StepId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO step_review_verdicts (session_id, step_id, verdict, commit_id, at, rounds, reviewed_shas_json, blocked_rounds)
            VALUES ($session, $step, $verdict, $commit, $at, $rounds, $reviewedShas, $blockedRounds)
            ON CONFLICT (session_id, step_id) DO UPDATE SET
                verdict = excluded.verdict, commit_id = excluded.commit_id, at = excluded.at,
                rounds = excluded.rounds, reviewed_shas_json = excluded.reviewed_shas_json,
                blocked_rounds = excluded.blocked_rounds;
            """;
        command.Parameters.AddWithValue("$session", row.SessionId);
        command.Parameters.AddWithValue("$step", row.StepId);
        command.Parameters.AddWithValue("$verdict", row.Verdict);
        command.Parameters.AddWithValue("$commit", (object?)row.CommitId ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", row.At.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$rounds", row.Rounds);
        command.Parameters.AddWithValue("$reviewedShas", (object?)SerializeReviewedShas(row.ReviewedShas) ?? DBNull.Value);
        command.Parameters.AddWithValue("$blockedRounds", row.BlockedRounds);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        // A verdict row has no workspace of its own; the session scope is enough for the plan panel, while workspace-scoped
        // surfaces (changes, overlays) ignore the empty path.
        RaiseChanged(string.Empty, row.SessionId);
    }

    /// <summary>Removes the verdict of one (session, step); a missing row is not an error.</summary>
    public async Task DeleteStepVerdictAsync(string sessionId, string stepId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM step_review_verdicts WHERE session_id = $session AND step_id = $step";
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$step", stepId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        RaiseChanged(string.Empty, sessionId);
    }

    private static string? SerializeReviewedShas(IReadOnlyList<string>? shas)
    {
        if (shas is null || shas.Count == 0)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            for (var index = 0; index < shas.Count; index++)
            {
                if (!string.IsNullOrWhiteSpace(shas[index]))
                {
                    writer.WriteStringValue(shas[index].Trim());
                }
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static IReadOnlyList<string>? DeserializeReviewedShas(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var list = new List<string>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.String)
                {
                    var value = element.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        list.Add(value.Trim());
                    }
                }
            }

            return list.Count == 0 ? null : list;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
