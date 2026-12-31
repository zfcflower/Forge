using Forge.Abstractions;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The durable run claims (<c>run_claims</c>): one owner-stamped row per in-flight turn, sub-agent run or background
/// job, which a later startup takes over exactly once and which leaves with the work it stands for.
/// </summary>
public sealed class SessionRunClaimsTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-run-claims-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_turn_claim_is_listed_with_its_owner_and_only_one_take_wins()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "root", ct);

        await store.ClaimTurnRunAsync(session.Id, ct);
        var claim = Assert.Single(await store.ListRunClaimsAsync(ct));
        Assert.Equal(RunClaimKind.Turn, claim.Kind);
        Assert.Equal(session.Id, claim.Scope);
        Assert.Equal(string.Empty, claim.Target);
        Assert.Equal(RunOwner.Current, claim.Owner);
        Assert.Equal(0, claim.ResumeAttempts);

        Assert.True(await store.TakeRunClaimAsync(claim, ct));
        var taken = Assert.Single(await store.ListRunClaimsAsync(ct));
        Assert.Equal(1, taken.ResumeAttempts);
        Assert.Equal(RunOwner.Current, taken.Owner);
        Assert.False(await store.TakeRunClaimAsync(claim, ct));
        Assert.Equal(1, Assert.Single(await store.ListRunClaimsAsync(ct)).ResumeAttempts);

        // A taken claim's attempt count can be set explicitly (a relaunched job inherits what its predecessor used), and
        // a key this process does not own answers false.
        Assert.True(await store.SetRunClaimAttemptsAsync(RunClaimKind.Turn, session.Id, string.Empty, 4, ct));
        Assert.Equal(4, Assert.Single(await store.ListRunClaimsAsync(ct)).ResumeAttempts);
        Assert.False(await store.SetRunClaimAttemptsAsync(RunClaimKind.Turn, "no-such-session", string.Empty, 4, ct));

        await store.ReleaseRunClaimAsync(RunClaimKind.Turn, session.Id, string.Empty, ct);
        Assert.Empty(await store.ListRunClaimsAsync(ct));
    }

    [Fact]
    public async Task A_resumed_turn_claiming_again_keeps_its_resume_attempts()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "root", ct);

        await store.ClaimTurnRunAsync(session.Id, ct);
        var claim = Assert.Single(await store.ListRunClaimsAsync(ct));
        Assert.True(await store.TakeRunClaimAsync(claim, ct));

        await store.ClaimTurnRunAsync(session.Id, ct);
        var reclaimed = Assert.Single(await store.ListRunClaimsAsync(ct));
        Assert.Equal(1, reclaimed.ResumeAttempts);
        Assert.Equal(RunOwner.Current, reclaimed.Owner);
    }

    [Fact]
    public async Task An_unfinished_sub_agent_row_holds_a_claim_until_its_run_end_is_recorded()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        const string childId = "child-session";
        var model = new ModelSettings("model");

        await store.SaveSubAgentStateAsync(
            new SubAgentState(childId, "worker-1", "worker", model, FinishedAt: null) { Task = "do it" },
            ct);
        var claim = Assert.Single(await store.ListRunClaimsAsync(ct));
        Assert.Equal(RunClaimKind.SubAgent, claim.Kind);
        Assert.Equal(childId, claim.Scope);
        Assert.Equal(string.Empty, claim.Target);
        Assert.Equal(RunOwner.Current, claim.Owner);
        Assert.Equal(0, claim.ResumeAttempts);

        await store.SaveSubAgentStateAsync(
            new SubAgentState(childId, "worker-1", "worker", model, DateTimeOffset.UtcNow) { Task = "do it" },
            ct);
        Assert.Empty(await store.ListRunClaimsAsync(ct));
    }

    [Fact]
    public async Task A_background_job_claim_hangs_off_the_owning_session_and_leaves_with_its_row()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "root", ct);
        var record = new BackgroundJobRecord(
            "shell-1",
            session.Id,
            session.Id,
            AgentId: null,
            BackgroundJobKinds.Shell,
            "echo hi",
            DateTimeOffset.UtcNow)
        {
            CallId = "call-1",
            WorkingDirectory = directory,
            ArgumentsJson = """{"command":"echo hi","background":true}""",
        };

        await ((IBackgroundJobStore)store).AddBackgroundJobAsync(record, ct);
        var claim = Assert.Single(await store.ListRunClaimsAsync(ct));
        Assert.Equal(RunClaimKind.Job, claim.Kind);
        Assert.Equal(session.Id, claim.Scope);
        Assert.Equal("shell-1", claim.Target);
        Assert.Equal(RunOwner.Current, claim.Owner);

        await ((IBackgroundJobStore)store).RemoveBackgroundJobAsync(record, ct);
        Assert.Empty(await store.ListRunClaimsAsync(ct));
    }

    [Fact]
    public async Task A_job_without_relaunch_inputs_holds_no_claim_but_keeps_its_row()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "root", ct);
        var record = new BackgroundJobRecord(
            "shell-2",
            session.Id,
            session.Id,
            AgentId: null,
            BackgroundJobKinds.Shell,
            "echo hi",
            DateTimeOffset.UtcNow);

        await ((IBackgroundJobStore)store).AddBackgroundJobAsync(record, ct);
        Assert.Empty(await store.ListRunClaimsAsync(ct));
        var row = Assert.Single(await ((IBackgroundJobStore)store).ListBackgroundJobsAsync(session.Id, ct));
        Assert.Equal("shell-2", row.Id);
    }

    [Fact]
    public async Task Setting_attempts_on_a_claim_another_owner_holds_changes_nothing()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "root", ct);
        await store.ClaimTurnRunAsync(session.Id, ct);
        Assert.True(await store.TakeRunClaimAsync(Assert.Single(await store.ListRunClaimsAsync(ct)), ct));

        // The row now belongs to another process: the attempt rewrite must not touch it.
        await using (var connection = new SqliteConnection("Data Source=" + Path.Combine(directory, "forge.db") + ";Pooling=False"))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE run_claims SET owner_pid = 999999, owner_started = 1 WHERE kind = 'turn' AND scope = $scope";
            command.Parameters.AddWithValue("$scope", session.Id);
            await command.ExecuteNonQueryAsync(ct);
        }

        Assert.False(await store.SetRunClaimAttemptsAsync(RunClaimKind.Turn, session.Id, string.Empty, 4, ct));
        Assert.Equal(1, Assert.Single(await store.ListRunClaimsAsync(ct)).ResumeAttempts);
    }

    [Fact]
    public async Task Purging_a_session_removes_its_claims()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "root", ct);
        await store.ClaimTurnRunAsync(session.Id, ct);
        await ((IBackgroundJobStore)store).AddBackgroundJobAsync(
            new BackgroundJobRecord(
                "shell-1", session.Id, session.Id, AgentId: null, BackgroundJobKinds.Shell, "echo hi", DateTimeOffset.UtcNow)
            {
                CallId = "call-1",
                WorkingDirectory = directory,
                ArgumentsJson = """{"command":"echo hi","background":true}""",
            },
            ct);

        await store.SoftDeleteAsync([session.Id], ct);
        await store.PurgeAsync(session.Id, ct);
        Assert.Empty(await store.ListRunClaimsAsync(ct));
    }

    [Fact]
    public async Task Purging_a_child_session_removes_the_job_claim_its_row_belongs_to()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "root", ct);
        var child = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "child") { ParentSessionId = root.Id },
            ct);

        // A child session starts the job: the row hangs off the child, the claim off the owning root session.
        await ((IBackgroundJobStore)store).AddBackgroundJobAsync(
            new BackgroundJobRecord(
                "shell-1", child.Id, root.Id, AgentId: null, BackgroundJobKinds.Shell, "echo hi", DateTimeOffset.UtcNow)
            {
                CallId = "call-1",
                WorkingDirectory = directory,
                ArgumentsJson = """{"command":"echo hi","background":true}""",
            },
            ct);
        Assert.Contains(await store.ListRunClaimsAsync(ct), claim =>
            claim.Kind == RunClaimKind.Job && claim.Scope == root.Id && claim.Target == "shell-1");

        // Purging the child takes its job row with it, and the claim that named that row has to go too.
        await store.SoftDeleteAsync([child.Id], ct);
        await store.PurgeAsync(child.Id, ct);
        Assert.Empty(await store.ListRunClaimsAsync(ct));
    }
}
