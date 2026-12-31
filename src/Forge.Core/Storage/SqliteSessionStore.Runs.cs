using Forge.Abstractions;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

/// <summary>
/// The <c>run_claims</c> half of the store: one durable row per piece of work this process is running right now - a
/// session's turn, a spawned sub-agent run, a background job. The row names its owner (the pid and the moment that
/// process started) and how many restarts already resumed it; it is deleted when the work truly ends - the agent's own
/// outcome or the user stopping it - and kept when the application closes. A claim found at startup whose owner is gone
/// is therefore exactly the work the previous process was doing when it went away.
/// <para>A claim rides the work's own durable record in the same transaction: a sub-agent's claim is written and deleted
/// with its <c>sub_agent_state</c> row, a job's with its <c>background_jobs</c> row, so the two can never disagree.</para>
/// </summary>
public sealed partial class SqliteSessionStore
{
    /// <summary>Records that <paramref name="sessionId"/>'s own turn is running, owned by this process.</summary>
    public async Task ClaimTurnRunAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnqueueAsync(new WriteClaimOp(RunClaimKind.Turn, sessionId, string.Empty, ct), ct).ConfigureAwait(false);
    }

    /// <summary>Deletes the turn claim: the turn really ended (its own outcome, or the user stopping it).</summary>
    public Task ReleaseTurnRunAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        return EnqueueAsync(new DeleteClaimOp(RunClaimKind.Turn, sessionId, string.Empty, ct), ct);
    }

    /// <summary>Deletes one claim of any kind: the work it names is gone or was given up.</summary>
    public Task ReleaseRunClaimAsync(RunClaimKind kind, string scope, string target, CancellationToken ct = default)
    {
        ValidateClaimKey(kind, scope, target);
        return EnqueueAsync(new DeleteClaimOp(kind, scope, target, ct), ct);
    }

    /// <summary>
    /// Sets how many restarts have resumed a claim this process owns: a relaunched background job's fresh row inherits the
    /// attempts its previous row had used, so a job that keeps dying still runs out of its resume budget.
    /// </summary>
    public Task<bool> SetRunClaimAttemptsAsync(
        RunClaimKind kind,
        string scope,
        string target,
        int attempts,
        CancellationToken ct = default)
    {
        ValidateClaimKey(kind, scope, target);
        ArgumentOutOfRangeException.ThrowIfNegative(attempts);
        return EnqueueAsync(new SetClaimAttemptsOp(kind, scope, target, attempts, ct), ct);
    }

    /// <summary>
    /// Validates a claim key synchronously, before its op is queued: a bad key fails its own caller instead of throwing
    /// inside the write batch, where a failure would abort every other write riding the same batch.
    /// </summary>
    private static void ValidateClaimKey(RunClaimKind kind, string scope, string target)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown run claim kind.");
        }

        StoragePaths.SafeSegment(scope, nameof(scope));
        if (target.Length > 0)
        {
            StoragePaths.SafeSegment(target, nameof(target));
        }
    }

    /// <summary>Every claim the file holds, earliest started first: what a startup reads to find work left unfinished.</summary>
    public async Task<IReadOnlyList<RunClaim>> ListRunClaimsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT kind, scope, target, owner_pid, owner_started, started_at, resume_attempts
            FROM run_claims
            ORDER BY started_at, kind, scope, target
            """;
        var claims = new List<RunClaim>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var kind = StorageDb.ReadText(reader, 0, "kind", _databasePath, "a run claim");
            var scope = StorageDb.ReadText(reader, 1, "scope", _databasePath, "a run claim");
            var row = $"run claim {kind}:{scope}";
            claims.Add(new RunClaim(
                ParseClaimKind(kind, _databasePath, row),
                scope,
                StorageDb.ReadText(reader, 2, "target", _databasePath, row),
                new RunOwner((int)reader.GetInt64(3), reader.GetInt64(4)),
                StorageDb.ParseCanonicalTimestamp(
                    StorageDb.ReadText(reader, 5, "started_at", _databasePath, row),
                    "started_at",
                    _databasePath,
                    row),
                (int)reader.GetInt64(6)));
        }

        return claims;
    }

    /// <summary>
    /// Takes one orphaned claim over for this process: re-stamps its owner and counts one more resume attempt, in one
    /// statement guarded by the owner and the attempt count that were read. True only when the row still matched both,
    /// so two sweepers (two processes, or two backends of one process) cannot both resume the same work.
    /// </summary>
    public Task<bool> TakeRunClaimAsync(RunClaim claim, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        return EnqueueAsync(new TakeClaimOp(claim, ct), ct);
    }

    /// <summary>
    /// Writes or refreshes one claim inside an already-open transaction: this process owns the work from now on. A
    /// re-claim (the resumed turn starting again) keeps the row's resume attempts - only releasing the claim resets them.
    /// </summary>
    private static async ValueTask WriteClaimAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        RunClaimKind kind,
        string scope,
        string target,
        DateTimeOffset now)
    {
        var owner = RunOwner.Current;
        if (await ReadClaimOwnerAsync(connection, transaction, kind, scope, target).ConfigureAwait(false) is { } existing
            && existing != owner
            && existing.IsAlive())
        {
            // Another live process holds this claim: the work is its own, and this write must not take the row from it.
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO run_claims (kind, scope, target, owner_pid, owner_started, started_at, resume_attempts)
            VALUES ($kind, $scope, $target, $ownerPid, $ownerStarted, $started, 0)
            ON CONFLICT(kind, scope, target) DO UPDATE SET
                owner_pid     = excluded.owner_pid,
                owner_started = excluded.owner_started,
                started_at    = excluded.started_at
            """;
        command.Parameters.AddWithValue("$kind", ClaimKindText(kind));
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$target", target);
        command.Parameters.AddWithValue("$ownerPid", owner.ProcessId);
        command.Parameters.AddWithValue("$ownerStarted", owner.ProcessStartedAt);
        command.Parameters.AddWithValue("$started", StorageDb.FormatTimestamp(now));
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Deletes one claim inside an already-open transaction: the work really ended - in this process, or after its owner died.</summary>
    private static async ValueTask DeleteClaimAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        RunClaimKind kind,
        string scope,
        string target)
    {
        if (await ReadClaimOwnerAsync(connection, transaction, kind, scope, target).ConfigureAwait(false) is { } owner
            && owner != RunOwner.Current
            && owner.IsAlive())
        {
            // Another live process owns the claim: only the owner, or a dead owner's leftover, is deleted from here.
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM run_claims WHERE kind = $kind AND scope = $scope AND target = $target";
        command.Parameters.AddWithValue("$kind", ClaimKindText(kind));
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$target", target);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The owner the row names right now, or null when no row exists - read inside the caller's transaction.</summary>
    private static async ValueTask<RunOwner?> ReadClaimOwnerAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        RunClaimKind kind,
        string scope,
        string target)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT owner_pid, owner_started FROM run_claims WHERE kind = $kind AND scope = $scope AND target = $target";
        command.Parameters.AddWithValue("$kind", ClaimKindText(kind));
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$target", target);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
        return await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false)
            ? new RunOwner((int)reader.GetInt64(0), reader.GetInt64(1))
            : null;
    }

    private static string ClaimKindText(RunClaimKind kind) => kind switch
    {
        RunClaimKind.Turn => "turn",
        RunClaimKind.SubAgent => "subagent",
        RunClaimKind.Job => "job",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown run claim kind."),
    };

    private static RunClaimKind ParseClaimKind(string value, string databasePath, string row) => value switch
    {
        "turn" => RunClaimKind.Turn,
        "subagent" => RunClaimKind.SubAgent,
        "job" => RunClaimKind.Job,
        _ => throw StorageDb.Malformed(databasePath, "kind", row, $"'{value}' is not one of turn, subagent, job", null),
    };

    private sealed class WriteClaimOp(RunClaimKind kind, string scope, string target, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _ = sequences;
            await WriteClaimAsync(connection, transaction, kind, scope, target, DateTimeOffset.UtcNow).ConfigureAwait(false);
            return true;
        }
    }

    private sealed class DeleteClaimOp(RunClaimKind kind, string scope, string target, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _ = sequences;
            await DeleteClaimAsync(connection, transaction, kind, scope, target).ConfigureAwait(false);
            return true;
        }
    }

    private sealed class SetClaimAttemptsOp(
        RunClaimKind kind,
        string scope,
        string target,
        int attempts,
        CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _ = sequences;
            var owner = RunOwner.Current;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE run_claims
                SET resume_attempts = $attempts
                WHERE kind = $kind AND scope = $scope AND target = $target
                  AND owner_pid = $ownerPid AND owner_started = $ownerStarted
                """;
            command.Parameters.AddWithValue("$kind", ClaimKindText(kind));
            command.Parameters.AddWithValue("$scope", scope);
            command.Parameters.AddWithValue("$target", target);
            command.Parameters.AddWithValue("$attempts", attempts);
            command.Parameters.AddWithValue("$ownerPid", owner.ProcessId);
            command.Parameters.AddWithValue("$ownerStarted", owner.ProcessStartedAt);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) == 1;
        }
    }

    private sealed class TakeClaimOp(RunClaim claim, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _ = sequences;
            var owner = RunOwner.Current;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE run_claims
                SET owner_pid = $ownerPid,
                    owner_started = $ownerStarted,
                    resume_attempts = resume_attempts + 1
                WHERE kind = $kind AND scope = $scope AND target = $target
                  AND owner_pid = $expectedPid AND owner_started = $expectedStarted
                  AND resume_attempts = $expectedAttempts
                """;
            command.Parameters.AddWithValue("$kind", ClaimKindText(claim.Kind));
            command.Parameters.AddWithValue("$scope", claim.Scope);
            command.Parameters.AddWithValue("$target", claim.Target);
            command.Parameters.AddWithValue("$ownerPid", owner.ProcessId);
            command.Parameters.AddWithValue("$ownerStarted", owner.ProcessStartedAt);
            command.Parameters.AddWithValue("$expectedPid", claim.Owner.ProcessId);
            command.Parameters.AddWithValue("$expectedStarted", claim.Owner.ProcessStartedAt);
            command.Parameters.AddWithValue("$expectedAttempts", claim.ResumeAttempts);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) == 1;
        }
    }
}
