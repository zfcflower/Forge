using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Storage;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The own paths a session's step commit may take: what its turns changed in the worktree, narrowed by the write journal to
/// the paths it recorded writing - and a path another session recorded too belongs to neither, until a commit releases it.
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
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(repo);
        Run(repo, "init", "-q", "-b", "main");
        Run(repo, "config", "user.email", "t@t");
        Run(repo, "config", "user.name", "t");
        Run(repo, "config", "commit.gpgsign", "false");
        await File.WriteAllTextAsync(Path.Combine(repo, "mine.txt"), "seed\n", ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "shared.txt"), "seed\n", ct);
        Run(repo, "add", "-A");
        Run(repo, "commit", "-q", "-m", "seed");

        // The turn of each session is still open: its window is the diff between the tree before it and the worktree now.
        var treeBefore = await git.SnapshotTreeAsync(repo, GitSnapshotPolicy.ForDirectory(repo), ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "mine.txt"), "mine\n", ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "shared.txt"), "shared\n", ct);

        await using var sessions = new SqliteSessionStore(Path.Combine(root, "data"));
        var mine = await sessions.CreateAsync(new SessionCreate(repo, "mine") { WorktreePath = repo }, ct);
        var other = await sessions.CreateAsync(new SessionCreate(repo, "other") { WorktreePath = repo }, ct);

        var checkpoints = new FakeTurnCheckpointStore();
        checkpoints.Rows.Add(new TurnCheckpoint(mine.Id, 1, repo, treeBefore, null, DateTimeOffset.UtcNow, null));
        checkpoints.Rows.Add(new TurnCheckpoint(other.Id, 1, repo, treeBefore, null, DateTimeOffset.UtcNow, null));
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
        Assert.Equal([], theirs.Paths ?? []);

        // A commit of that path releases every claim over it, so the next edit that records it again is not vetoed.
        await checkpoints.ReleaseWrittenPathsAsync(repo, ["shared.txt"], ct);
        Assert.Equal(["mine.txt"], (await scopes.ResolveAsync(mine.Id, ct)).Paths);

        await checkpoints.RecordWrittenPathsAsync(mine.Id, repo, ["shared.txt"], ct);

        Assert.Equal(["mine.txt", "shared.txt"], (await scopes.ResolveAsync(mine.Id, ct)).Paths);
    }

    private void Run(string repo, params string[] args)
    {
        var result = git.RunAsync(repo, args, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }
}
