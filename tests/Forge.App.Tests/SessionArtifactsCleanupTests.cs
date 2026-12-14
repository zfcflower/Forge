using Forge.Abstractions;
using Forge.App.Lifecycle;
using Forge.Core.Storage;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Removing a session also cleans what it produced under its workspace's <c>.forge/context</c> (forge-app-sessions
/// 「移除、恢复与关闭」): an exclusive directory recycles the whole folder, a directory other sessions still share only the
/// files the removed session's replies named and no survivor named. The cleanup plan survives a failed cleanup through the
/// purge journal, so the startup retry removes the same set.
/// </summary>
public sealed class SessionArtifactsCleanupTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-tests-session-artifacts-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(root);
    }

    private string Worktree(string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Context(string worktree) => Path.Combine(worktree, ".forge", "context");

    private static void WriteContext(string worktree, string relative)
    {
        var path = Path.Combine(Context(worktree), relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "content");
    }

    private static SessionCreate Session(string worktree, string title) =>
        new(worktree, title) { ProjectId = "p1", WorktreePath = worktree };

    private static async Task AppendReplyAsync(SqliteSessionStore store, string sessionId, MessageRole role, string text, CancellationToken ct) =>
        await store.AppendAsync(sessionId, new ChatMessage(role, [new Forge.Abstractions.TextBlock(text)]), null, ct);

    private static RemovalFlow Flow(SqliteSessionStore store, List<PurgeCleanupRecord> records)
    {
        return new RemovalFlow(
            store,
            store,
            new MinimalGit(),
            (_, _) => Task.CompletedTask,
            (record, _) =>
            {
                records.Add(record);
                return Task.CompletedTask;
            });
    }

    [Fact]
    public async Task An_exclusive_worktree_recycles_its_whole_context_folder()
    {
        var ct = TestContext.Current.CancellationToken;
        var worktree = Worktree("exclusive");
        WriteContext(worktree, "reports/one.md");
        WriteContext(worktree, "_work/draft.md");
        await using var store = new SqliteSessionStore(root);
        var session = await store.CreateAsync(Session(worktree, "root"), ct);
        await store.SetStatusAsync(session.Id, SessionStatus.Archived, ct);

        var records = new List<PurgeCleanupRecord>();
        var outcome = await Flow(store, records).RemoveSessionAsync(session, ct);

        Assert.Null(outcome.Error);
        var record = Assert.Single(records);
        Assert.Equal(session.Id, record.SessionId);
        var cleanup = Assert.IsType<WorkspaceContextCleanup>(record.Context);
        Assert.True(cleanup.Whole);
        Assert.Equal(worktree, cleanup.Directory);
    }

    [Fact]
    public async Task A_shared_worktree_recycles_only_files_the_removed_session_named_and_no_survivor_named()
    {
        var ct = TestContext.Current.CancellationToken;
        var worktree = Worktree("shared");
        foreach (var file in new[]
        {
            "reports/only-removed.md",
            "reports/shared.md",
            "reports/case.md",
            "reports/user-only.md",
            "mockups/removed.png",
            "data/unnamed.bin",
        })
        {
            WriteContext(worktree, file);
        }

        await using var store = new SqliteSessionStore(root);
        var removed = await store.CreateAsync(Session(worktree, "removed"), ct);
        await store.SetStatusAsync(removed.Id, SessionStatus.Archived, ct);
        var survivor = await store.CreateAsync(Session(worktree, "survivor"), ct);

        await AppendReplyAsync(
            store,
            removed.Id,
            MessageRole.Assistant,
            "交付：`.forge/context/reports/only-removed.md`、`.forge/context/reports/shared.md`、`.forge/context/mockups/removed.png` 与 `.FORGE/CONTEXT/reports/case.md`。",
            ct);
        await AppendReplyAsync(store, removed.Id, MessageRole.User, "别动 `.forge/context/reports/user-only.md`。", ct);
        await AppendReplyAsync(store, survivor.Id, MessageRole.Assistant, "也点了 `.forge/context/reports/shared.md`。", ct);

        var records = new List<PurgeCleanupRecord>();
        var outcome = await Flow(store, records).RemoveSessionAsync(removed, ct);

        Assert.Null(outcome.Error);
        var cleanup = Assert.IsType<WorkspaceContextCleanup>(Assert.Single(records).Context);
        Assert.False(cleanup.Whole);
        Assert.Equal(worktree, cleanup.Directory);
        Assert.Equal(
            ["mockups/removed.png", "reports/case.md", "reports/only-removed.md"],
            cleanup.Files);
        Assert.NotNull(await store.GetSessionAsync(survivor.Id, ct));
    }

    [Fact]
    public async Task Context_purge_moves_named_files_to_the_trash_and_prunes_only_emptied_folders()
    {
        var ct = TestContext.Current.CancellationToken;
        var worktree = Worktree("purge-named");
        WriteContext(worktree, "reports/gone.md");
        WriteContext(worktree, "reports/deep/gone.md");
        WriteContext(worktree, "reports/kept.md");
        WriteContext(worktree, "mockups/kept.png");
        File.WriteAllText(Path.Combine(Context(worktree), ".gitignore"), "*");
        var trashed = new List<string>();

        async Task TrashAsync(string path, CancellationToken token)
        {
            trashed.Add(path);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            await Task.CompletedTask;
        }

        await WorkspaceContextPurge.PurgeAsync(
            TrashAsync,
            WorkspaceContextCleanup.Named(worktree, ["reports/gone.md", "reports/deep/gone.md"]),
            ct);

        Assert.Equal(
            [
                Path.Combine(Context(worktree), "reports", "gone.md"),
                Path.Combine(Context(worktree), "reports", "deep", "gone.md"),
            ],
            trashed);
        Assert.False(Directory.Exists(Path.Combine(Context(worktree), "reports", "deep")));
        Assert.True(File.Exists(Path.Combine(Context(worktree), "reports", "kept.md")));
        Assert.True(File.Exists(Path.Combine(Context(worktree), "mockups", "kept.png")));
        Assert.True(File.Exists(Path.Combine(Context(worktree), ".gitignore")));
    }

    [Fact]
    public async Task Context_purge_recycles_a_whole_folder_and_refuses_a_path_outside_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var worktree = Worktree("purge-whole");
        WriteContext(worktree, "reports/one.md");
        var trashed = new List<string>();
        Task TrashAsync(string path, CancellationToken token)
        {
            trashed.Add(path);
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }

            return Task.CompletedTask;
        }

        await WorkspaceContextPurge.PurgeAsync(TrashAsync, WorkspaceContextCleanup.Everything(worktree), ct);
        Assert.Equal([Path.GetFullPath(Context(worktree))], trashed);
        Assert.False(Directory.Exists(Context(worktree)));

        Directory.CreateDirectory(Context(worktree));
        var outside = Path.Combine(worktree, ".forge", "outside.txt");
        File.WriteAllText(outside, "keep");
        await Assert.ThrowsAsync<IOException>(() => WorkspaceContextPurge.PurgeAsync(
            TrashAsync,
            WorkspaceContextCleanup.Named(worktree, ["../outside.txt"]),
            ct));
        Assert.True(File.Exists(outside));
        Assert.Single(trashed);
    }

    [Fact]
    public async Task The_journal_round_trips_context_plans_and_accepts_legacy_id_lines()
    {
        var ct = TestContext.Current.CancellationToken;
        var journalPath = Path.Combine(root, "purge-pending.txt");
        var legacy = new PurgeCleanupRecord("legacy-1");
        var named = new PurgeCleanupRecord("named-1", WorkspaceContextCleanup.Named("/ws/a", ["reports/x y.md", "mockups/p.png"]));
        var whole = new PurgeCleanupRecord("whole-1", WorkspaceContextCleanup.Everything("/ws/b"));
        await File.WriteAllLinesAsync(
            journalPath,
            [PurgeCleanupJournal.Format(legacy), PurgeCleanupJournal.Format(named), PurgeCleanupJournal.Format(whole)],
            ct);

        using var journal = new PurgeCleanupJournal(journalPath);
        var records = await journal.ReadAsync(ct);

        Assert.Equal(3, records.Count);
        Assert.Null(records[0].Context);
        Assert.Equal("named-1", records[1].SessionId);
        Assert.Equal("/ws/a", records[1].Context!.Directory);
        Assert.False(records[1].Context!.Whole);
        Assert.Equal(["reports/x y.md", "mockups/p.png"], records[1].Context!.Files);
        Assert.Equal("whole-1", records[2].SessionId);
        Assert.True(records[2].Context!.Whole);
        Assert.Equal("/ws/b", records[2].Context!.Directory);
    }

    [Fact]
    public async Task A_failed_cleanup_keeps_the_context_plan_and_the_startup_retry_replays_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var journalPath = Path.Combine(root, "purge-pending.txt");
        var record = new PurgeCleanupRecord("s1", WorkspaceContextCleanup.Named("/ws/a", ["reports/x.md"]));
        using (var journal = new PurgeCleanupJournal(journalPath))
        {
            using var cleanup = new PurgeCleanup(
                journal,
                (_, _) => throw new IOException("busy"),
                (_, _) => Task.FromResult(false));
            await Assert.ThrowsAsync<IOException>(() => cleanup.CleanUpAsync(record, ct));
            Assert.Single(await journal.ReadAsync(ct));
        }

        var replayed = new List<PurgeCleanupRecord>();
        using (var journal = new PurgeCleanupJournal(journalPath))
        {
            using var cleanup = new PurgeCleanup(
                journal,
                (pending, _) =>
                {
                    replayed.Add(pending);
                    return Task.CompletedTask;
                },
                (_, _) => Task.FromResult(false));
            var failures = await cleanup.RetryPendingAsync(ct);

            Assert.Empty(failures);
            var pending = Assert.Single(replayed);
            Assert.Equal("s1", pending.SessionId);
            Assert.Equal(["reports/x.md"], pending.Context!.Files);
            Assert.Empty(await journal.ReadAsync(ct));
        }
    }

    private sealed class MinimalGit : IRemovalGit
    {
        public Task<IReadOnlyList<string>> CheckRemovableAsync(string repositoryRoot, string directory, string? baseBranch, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> CheckCommitsAsync(string repositoryRoot, string head, bool detached, string? baseBranch, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task PruneAsync(string repositoryRoot, CancellationToken ct) => Task.CompletedTask;

        public Task<string?> DefaultBranchAsync(string repositoryRoot, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<bool> IsFullyMergedAsync(string repositoryRoot, string branch, CancellationToken ct) => Task.FromResult(true);

        public Task DeleteBranchAsync(string repositoryRoot, string branch, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> IsAncestorAsync(string repositoryRoot, string ancestor, string descendant, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> BranchExistsAsync(string repositoryRoot, string branch, CancellationToken ct) => Task.FromResult(true);

        public Task AttachWorktreeAsync(string repositoryRoot, string directory, string branch, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<GitWorktree>> ListWorktreesAsync(string repositoryRoot, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GitWorktree>>([]);
    }
}
