using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Storage;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The own paths a session's step commit may take: what its turns changed in the worktree, narrowed by the write journal to
/// the paths it recorded writing. A path another session recorded too belongs to neither - until it is committed, which
/// releases every claim over it.
/// </summary>
public sealed class SessionCommitScopeTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-commit-scope-");
    private readonly GitCli git = new();

    public void Dispose() => TempDirectories.Delete(root);

    [Fact]
    public async Task A_path_two_sessions_recorded_writing_is_in_neither_scope_until_a_commit_releases_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var (repo, treeBefore) = await SeedRepoAsync(ct);
        await using var sessions = new SqliteSessionStore(Path.Combine(root, "data"));
        var (mine, other) = await CreateSessionsAsync(sessions, repo, ct);
        var checkpoints = new FakeTurnCheckpointStore();
        SeedOpenTurns(checkpoints, repo, treeBefore, mine.Id, other.Id);
        checkpoints.Written.AddRange([
            (mine.Id, repo, "mine.txt"),
            (mine.Id, repo, "shared.txt"),
            (other.Id, repo, "shared.txt"),
        ]);
        var scopes = new ForgeSessionCommitScopeSource(sessions, checkpoints, git);

        var own = await scopes.ResolveAsync(mine.Id, ct);
        var theirs = await scopes.ResolveAsync(other.Id, ct);

        Assert.Equal(SessionCommitScopeKind.Own, own.Kind);
        Assert.Equal(["mine.txt"], own.Paths);
        Assert.Equal(SessionCommitScopeKind.Own, theirs.Kind);
        Assert.Equal([], theirs.Paths ?? []);

        // A commit of that path releases every claim over it, so the next edit that records it again is not vetoed.
        await checkpoints.ReleaseWrittenPathsAsync(repo, ["shared.txt"], ct);
        Assert.Equal(["mine.txt"], (await scopes.ResolveAsync(mine.Id, ct)).Paths);

        await checkpoints.RecordWrittenPathsAsync(mine.Id, repo, ["shared.txt"], ct);

        Assert.Equal(["mine.txt", "shared.txt"], (await scopes.ResolveAsync(mine.Id, ct)).Paths);
    }

    [Fact]
    public async Task A_path_committed_by_hand_loses_both_claims_so_the_other_sessions_later_edit_is_committable_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var (repo, treeBefore) = await SeedRepoAsync(ct);
        await using var sessions = new SqliteSessionStore(Path.Combine(root, "data"));
        var (mine, other) = await CreateSessionsAsync(sessions, repo, ct);
        var checkpoints = new FakeTurnCheckpointStore();
        SeedOpenTurns(checkpoints, repo, treeBefore, mine.Id, other.Id);
        checkpoints.Written.AddRange([
            (mine.Id, repo, "mine.txt"),
            (mine.Id, repo, "shared.txt"),
            (other.Id, repo, "shared.txt"),
        ]);
        var scopes = new ForgeSessionCommitScopeSource(sessions, checkpoints, git);
        Assert.Equal(["mine.txt"], (await scopes.ResolveAsync(mine.Id, ct)).Paths);

        // The user commits the co-claimed file by hand: neither session's step commit could take it, so the claims over it
        // are stale from here on and the next resolve drops them.
        await RunAsync(repo, "add", "shared.txt");
        await RunAsync(repo, "commit", "-q", "-m", "shared");
        Assert.Equal(["mine.txt"], (await scopes.ResolveAsync(mine.Id, ct)).Paths);
        Assert.Equal(
            ["mine.txt"],
            (await checkpoints.ListWrittenPathsAsync(repo, ct)).Select(static row => row.Path).Distinct(StringComparer.Ordinal));

        // The other session edits it again and records its claim: with the stale claims gone, its own step commit takes it.
        await File.WriteAllTextAsync(Path.Combine(repo, "shared.txt"), "theirs\n", ct);
        await checkpoints.RecordWrittenPathsAsync(other.Id, repo, ["shared.txt"], ct);

        var theirs = await scopes.ResolveAsync(other.Id, ct);

        Assert.Equal(SessionCommitScopeKind.Own, theirs.Kind);
        Assert.Equal(["shared.txt"], theirs.Paths);
    }

    /// <summary>A temp repository whose two files are modified in an unclosed turn, and the tree from before that turn.</summary>
    private async Task<(string Repo, string TreeBefore)> SeedRepoAsync(CancellationToken ct)
    {
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(repo);
        await RunAsync(repo, "init", "-q", "-b", "main");
        await RunAsync(repo, "config", "user.email", "t@t");
        await RunAsync(repo, "config", "user.name", "t");
        await RunAsync(repo, "config", "commit.gpgsign", "false");
        await File.WriteAllTextAsync(Path.Combine(repo, "mine.txt"), "seed\n", ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "shared.txt"), "seed\n", ct);
        await RunAsync(repo, "add", "-A");
        await RunAsync(repo, "commit", "-q", "-m", "seed");

        var treeBefore = await git.SnapshotTreeAsync(repo, GitSnapshotPolicy.ForDirectory(repo), ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "mine.txt"), "mine\n", ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "shared.txt"), "shared\n", ct);
        return (repo, treeBefore);
    }

    private static async Task<(SessionInfo Mine, SessionInfo Other)> CreateSessionsAsync(
        SqliteSessionStore sessions,
        string repo,
        CancellationToken ct) =>
        (await sessions.CreateAsync(new SessionCreate(repo, "mine") { WorktreePath = repo }, ct),
         await sessions.CreateAsync(new SessionCreate(repo, "other") { WorktreePath = repo }, ct));

    /// <summary>
    /// The turn of each session is still open: its window is the diff between the tree before it and the worktree now.
    /// </summary>
    private static void SeedOpenTurns(FakeTurnCheckpointStore checkpoints, string repo, string treeBefore, string mineId, string otherId)
    {
        checkpoints.Rows.Add(new TurnCheckpoint(mineId, 1, repo, treeBefore, null, DateTimeOffset.UtcNow, null));
        checkpoints.Rows.Add(new TurnCheckpoint(otherId, 1, repo, treeBefore, null, DateTimeOffset.UtcNow, null));
    }

    private async Task RunAsync(string repo, params string[] args)
    {
        var result = await git.RunAsync(repo, args, TestContext.Current.CancellationToken);
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }
}
