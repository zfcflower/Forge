using Forge.Abstractions;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A project tree over fakes: one repository project whose root checkout holds the given root sessions, and no git process is
/// ever started (the HEAD read answers "not a repository", the menu reads are left unset). Both the rows a tree plans and the
/// ones it draws are tested through this, so the fake registry and catalog exist once.
/// <para><paramref name="sessions"/> is read on every refresh, so a case that wants activity to move swaps the list's
/// contents between refreshes; the catalog answers them the way the real one does - by last activity, newest first.</para>
/// </summary>
internal static class ProjectTreeHarness
{
    /// <summary>Builds the tree and runs one refresh; <paramref name="agents"/> is read for every refresh of the agent rows.</summary>
    internal static async Task<ProjectTreeViewModel> CreateAsync(
        string root,
        IReadOnlyList<SessionInfo> sessions,
        Func<string, IReadOnlyList<AgentNodeSnapshot>>? agents = null,
        TreeScope scope = TreeScope.Projects)
    {
        var tree = new ProjectTreeViewModel(
            new FakeProjects(root),
            new FakeCatalog(sessions),
            new WorktreeService(new GitCli()),
            (_, _) => Task.FromResult(GitHead.NotRepository),
            (_, _) => Task.CompletedTask,
            _ => Task.FromResult(false),
            (_, _) => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult<NewBranchChoice?>(null),
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            scope)
        {
            AgentTrees = agents ?? (_ => []),
        };
        await tree.RefreshAsync(TestContext.Current.CancellationToken);
        return tree;
    }

    /// <summary>A root session of the harness project, as the first screen's rows read it: one conversation of <paramref name="root"/>.</summary>
    internal static SessionInfo Session(string root, int index) =>
        new($"session-{index}", root, $"conversation {index}", DateTimeOffset.UnixEpoch.AddMinutes(index))
        {
            ProjectId = "project",
            LastActiveAt = DateTimeOffset.UnixEpoch.AddMinutes(index),
        };

    /// <summary>The session row naming <paramref name="sessionId"/>, found anywhere in the tree the way a reader would: by its id.</summary>
    internal static TreeNodeViewModel SessionRow(ProjectTreeViewModel tree, string sessionId)
    {
        var pending = new Stack<TreeNodeViewModel>(tree.Sections);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node.Kind == TreeNodeKind.Session && node.SessionId == sessionId)
            {
                return node;
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        throw new InvalidOperationException($"no session row for {sessionId}");
    }

    /// <summary>The sub-agent row naming <paramref name="agentId"/>: an agent id is unique per session only, so a case whose
    /// sessions share one (every session numbers its agents from 1) reaches the row through its session's child list.</summary>
    internal static TreeNodeViewModel SubAgentRow(ProjectTreeViewModel tree, string agentId)
    {
        var pending = new Stack<TreeNodeViewModel>(tree.Sections);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node.Kind == TreeNodeKind.SubAgent && node.AgentId == agentId)
            {
                return node;
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        throw new InvalidOperationException($"no sub-agent row for {agentId}");
    }

    private sealed class FakeProjects(string rootPath) : IProjectRegistry
    {
        /// <summary>
        /// The registry always holds the general workspace beside the repository projects (<c>ProjectTreeViewModel</c> reads
        /// "no projects yet" off that count); under <see cref="TreeScope.Projects"/> the planner skips it, so the rows are
        /// the repository's alone.
        /// </summary>
        public Task<IReadOnlyList<ProjectInfo>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProjectInfo>>(
            [
                new ProjectInfo("general", "general", Path.Combine(rootPath, ".general"), ProjectKind.General, 0, DateTimeOffset.UnixEpoch),
                new ProjectInfo("project", "repo", rootPath, ProjectKind.Repository, 0, DateTimeOffset.UnixEpoch),
            ]);

        public Task<ProjectInfo> AddAsync(string rootPath, string name, ProjectKind kind, CancellationToken ct) => throw Unused();

        public Task<bool> RemoveAsync(string projectId, CancellationToken ct) => throw Unused();

        public Task<bool> RenameAsync(string projectId, string name, CancellationToken ct) => throw Unused();

        public Task<bool> MoveAsync(string projectId, int sortOrder, CancellationToken ct) => throw Unused();
    }

    private sealed class FakeCatalog(IReadOnlyList<SessionInfo> sessions) : ISessionCatalog
    {
        /// <summary>The real catalog's order (<see cref="ISessionCatalog"/>): newest activity first, id breaking ties.</summary>
        public Task<IReadOnlyList<SessionInfo>> QueryAsync(SessionQuery query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionInfo>>(
            [
                .. sessions
                    .OrderByDescending(static session => session.LastActiveAt)
                    .ThenBy(static session => session.Id, StringComparer.Ordinal),
            ]);

        public Task<SessionInfo> CreateAsync(SessionCreate request, CancellationToken ct) => throw Unused();

        public Task<bool> SetStatusAsync(string sessionId, SessionStatus status, CancellationToken ct) => throw Unused();

        public Task<bool> RenameAsync(string sessionId, string title, CancellationToken ct) => throw Unused();

        public Task<bool> TryTitleAsync(string sessionId, string title, string source, CancellationToken ct) => throw Unused();

        public Task TouchAsync(string sessionId, DateTimeOffset at, CancellationToken ct) => throw Unused();
    }

    /// <summary>These cases read no store beyond the catalog: any other call is a mistake in the test, not a path to fake.</summary>
    private static NotSupportedException Unused() => new("the tree case reaches no store beyond its catalog");
}
