using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Forge.Abstractions;
using Forge.App.Automations;
using Forge.IO;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The session-scratch step of <see cref="HousekeepingRunner"/> (forge-io R17): the per-session temporary folder a released
/// session, a crashed sub-agent or a child process left behind is reclaimed on the next run, while a folder a session still
/// writes into stays. These cases pin the three limits of the step - the name has to be a session id, the session and every
/// ancestor it hangs from have to be closed, and the folder has to be older than
/// <see cref="HousekeepingRunner.ScratchMinAge"/> - and the promise that a folder the file system refuses to give up is a log
/// line instead of a failed run.
/// </summary>
public sealed class HousekeepingScratchTests : IDisposable
{
    /// <summary>Comfortably past <see cref="HousekeepingRunner.ScratchMinAge"/>, so nothing here waits for a clock.</summary>
    private static readonly TimeSpan PastMinAge = TimeSpan.FromHours(2);

    private readonly string workspace = TempDirectories.Create("forge-housekeeping-scratch-");
    private readonly FrozenClock clock = new(DateTimeOffset.UtcNow);

    /// <summary>The catalog the step reads: the sessions that exist, whether or not anything has them open.</summary>
    private readonly List<SessionInfo> sessions = [];

    public void Dispose() => TempDirectories.Delete(workspace);

    private string ScratchRoot => Path.Combine(WorkspaceLayout.ContextPath(workspace), WorkspaceLayout.ScratchFolder);

    private static string NewSessionId() => Guid.NewGuid().ToString("n");

    /// <summary>A catalog row; <paramref name="parent"/> is the session that spawned it.</summary>
    private void AddSession(string id, string? parent = null, string? workspacePath = null) =>
        sessions.Add(new SessionInfo(id, workspacePath ?? workspace, "session", clock.GetUtcNow()) { ParentSessionId = parent });

    /// <summary>A scratch folder holding the residue of a command that has finished, since "empty" is never what one is.</summary>
    private string SeedScratch(string sessionId)
    {
        var folder = WorkspaceLayout.SessionScratchPath(workspace, sessionId);
        Assert.True(SessionScratch.Ensure(folder));
        File.WriteAllText(Path.Combine(folder, "left-behind.txt"), "residue");
        return folder;
    }

    /// <summary>One housekeeping run; <paramref name="open"/> are the session ids whose tab is open.</summary>
    private Task<AutomationRunOutcome> RunAsync(params string[] open) =>
        new HousekeepingRunner(
            new FakeProjects(workspace, clock.GetUtcNow()),
            new FakeCatalog(sessions),
            new FakeRuns(),
            new FakeDefinitions(),
            static (_, _) => Task.CompletedTask,
            () => new HashSet<string>(open, StringComparer.Ordinal),
            clock,
            archive: static () => new IdleArchiveSettings(
                Enabled: false,
                HousekeepingRunner.ArchiveAfter,
                IdleArchiveScope.AutomationSessions))
        .RunAsync(new RunContext(clock.GetUtcNow()), TestContext.Current.CancellationToken);

    // forge-io/R17
    [Fact]
    public async Task A_closed_sessions_expired_scratch_folder_is_removed_with_what_it_holds()
    {
        var closed = NewSessionId();
        AddSession(closed);
        var folder = SeedScratch(closed);
        clock.Advance(PastMinAge);

        var outcome = await RunAsync();

        Assert.Equal(AutomationRunStatus.Completed, outcome.Status);
        // Recursive: what a compiler or a package manager wrote there is what nobody reads again.
        Assert.False(Directory.Exists(folder));
        // Only the per-session folder goes: the folder it lives in is where the next session's scratch is made.
        Assert.True(Directory.Exists(ScratchRoot));
    }

    // forge-io/R17
    [Fact]
    public async Task A_scratch_folder_a_session_still_uses_is_kept()
    {
        var root = NewSessionId();
        var child = NewSessionId();
        AddSession(root);
        AddSession(child, parent: root);
        var rootFolder = SeedScratch(root);
        var childFolder = SeedScratch(child);
        // A folder the agent put in _work/ itself: its name is not a session id, so the step never looks at it.
        var draft = Path.Combine(ScratchRoot, "drafts");
        Assert.True(SessionScratch.Ensure(draft));
        clock.Advance(PastMinAge);

        await RunAsync(root);

        Assert.True(Directory.Exists(rootFolder));
        // A sub-agent writes into its own folder while the session that spawned it is open, and its own tab is not necessarily
        // open at all: the chain, not the id alone, is what keeps it alive.
        Assert.True(Directory.Exists(childFolder));
        Assert.True(Directory.Exists(draft));
    }

    // forge-io/R17
    [Fact]
    public async Task A_scratch_folder_younger_than_the_minimum_age_is_kept()
    {
        var young = NewSessionId();
        AddSession(young);
        var folder = SeedScratch(young);

        await RunAsync();

        // A run that just created the folder may not have written its catalog row yet: too young to call it residue.
        Assert.True(Directory.Exists(folder));
    }

    // forge-io/R17
    [Fact]
    public async Task A_general_scratch_session_folder_is_reclaimed_beside_the_project()
    {
        // A General-project session does not work in the project root: it lives one level down, in <general>/scratch/<x>, so a
        // scan of project roots alone never reaches what a compiler left there - and by the time the folder is residue its
        // catalog row can be gone too.
        var generalScratch = Path.Combine(workspace, "scratch", NewSessionId());
        var folder = WorkspaceLayout.SessionScratchPath(generalScratch, NewSessionId());
        Assert.True(SessionScratch.Ensure(folder));
        File.WriteAllText(Path.Combine(folder, "left-behind.txt"), "residue");
        clock.Advance(PastMinAge);

        await RunAsync();

        Assert.False(Directory.Exists(folder));
        // Only the per-session folder inside it goes: the scratch session's own folder is not ours to delete.
        Assert.True(Directory.Exists(generalScratch));
    }

    // forge-io/R17
    [Fact]
    public async Task A_scratch_folder_the_file_system_refuses_to_give_up_does_not_fail_the_run()
    {
        var held = NewSessionId();
        var next = NewSessionId();
        AddSession(held);
        AddSession(next);
        var heldFolder = SeedScratch(held);
        var nextFolder = SeedScratch(next);
        clock.Advance(PastMinAge);

        using var _ = Hold(heldFolder);
        var outcome = await RunAsync();

        // A child process still holding a file is what the release path already hands to this step: it logs and carries on,
        // so the other sessions' folders are still reclaimed.
        Assert.Equal(AutomationRunStatus.Completed, outcome.Status);
        Assert.True(Directory.Exists(heldFolder));
        Assert.False(Directory.Exists(nextFolder));
    }

    /// <summary>
    /// Makes the folder something the file system will not delete until the returned scope is disposed, with the one lever
    /// each platform has: a file still open under a sharing rule the delete cannot get past (Windows), or a folder denied the
    /// write permission that removing its own entry needs (everywhere else, where an open file never blocks an unlink).
    /// </summary>
    private static IDisposable Hold(string folder)
    {
        if (!OperatingSystem.IsWindows())
        {
            var original = File.GetUnixFileMode(folder);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return new UnixMode(folder, original);
        }

        return new FileStream(
            Path.Combine(folder, "left-behind.txt"),
            FileMode.Open,
            FileAccess.Read,
            FileShare.None);
    }

    [UnsupportedOSPlatform("windows")]
    private sealed class UnixMode(string folder, UnixFileMode mode) : IDisposable
    {
        public void Dispose() => File.SetUnixFileMode(folder, mode);
    }

    private static NotSupportedException Unused([CallerMemberName] string member = "") =>
        new($"the session-scratch step never calls {member}");

    /// <summary>The clock the step ages folders against. The folders are made now, so advancing it is what makes one old.</summary>
    private sealed class FrozenClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;

        private DateTimeOffset Now { get; set; } = now;

        public void Advance(TimeSpan by) => Now += by;
    }

    /// <summary>The run the steps report through their outcome; nothing here updates it mid-run.</summary>
    private sealed class RunContext(DateTimeOffset startedAt) : IAutomationRunContext
    {
        public AutomationRun Run { get; } = new(
            "run",
            "housekeeping",
            "Housekeeping",
            AutomationTriggerSource.Schedule,
            "once",
            AutomationRunStatus.Running,
            startedAt);

        public AutomationDefinition Definition { get; } = new("housekeeping", "Housekeeping");

        public bool IsResumed => false;

        public Task UpdateAsync(Func<AutomationRun, AutomationRun> change, CancellationToken ct) => throw Unused();
    }

    private sealed class FakeProjects(string rootPath, DateTimeOffset addedAt) : IProjectRegistry
    {
        public Task<IReadOnlyList<ProjectInfo>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProjectInfo>>(
                [new ProjectInfo("project", "workspace", rootPath, ProjectKind.General, 0, addedAt)]);

        public Task<ProjectInfo> AddAsync(string rootPath, string name, ProjectKind kind, CancellationToken ct) =>
            throw Unused();

        public Task<bool> RemoveAsync(string projectId, CancellationToken ct) => throw Unused();

        public Task<bool> RenameAsync(string projectId, string name, CancellationToken ct) => throw Unused();

        public Task<bool> MoveAsync(string projectId, int sortOrder, CancellationToken ct) => throw Unused();
    }

    private sealed class FakeCatalog(IReadOnlyList<SessionInfo> sessions) : ISessionCatalog
    {
        public Task<IReadOnlyList<SessionInfo>> QueryAsync(SessionQuery query, CancellationToken ct) =>
            Task.FromResult(sessions);

        public Task<SessionInfo> CreateAsync(SessionCreate request, CancellationToken ct) => throw Unused();

        public Task<bool> SetStatusAsync(string sessionId, SessionStatus status, CancellationToken ct) => throw Unused();

        public Task<bool> RenameAsync(string sessionId, string title, CancellationToken ct) => throw Unused();

        public Task<bool> TryTitleAsync(string sessionId, string title, string source, CancellationToken ct) => throw Unused();

        public Task TouchAsync(string sessionId, DateTimeOffset at, CancellationToken ct) => throw Unused();
    }

    private sealed class FakeRuns : IAutomationRunStore
    {
        public Task<int> TrimAsync(int perAutomation, int total, CancellationToken ct) => Task.FromResult(0);

        public Task<bool> TryInsertAsync(AutomationRun run, CancellationToken ct) => throw Unused();

        public Task UpdateAsync(AutomationRun run, CancellationToken ct) => throw Unused();

        public Task<AutomationRun?> GetAsync(string runId, CancellationToken ct) => throw Unused();

        public Task<IReadOnlyList<AutomationRun>> QueryAsync(AutomationRunQuery query, CancellationToken ct) =>
            throw Unused();

        public Task<int> MarkInterruptedAsync(DateTimeOffset endedAt, string message, CancellationToken ct) =>
            throw Unused();

        public Task<string?> GetStateAsync(string key, CancellationToken ct) => throw Unused();

        public Task SetStateAsync(string key, string? value, CancellationToken ct) => throw Unused();
    }

    private sealed class FakeDefinitions : IAutomationDefinitionStore
    {
        public Task<AutomationConfigLoad> LoadAsync(CancellationToken ct) =>
            Task.FromResult(new AutomationConfigLoad(new AutomationConfig(), []));

        public Task SaveAsync(AutomationConfig config, CancellationToken ct) => throw Unused();
    }
}
