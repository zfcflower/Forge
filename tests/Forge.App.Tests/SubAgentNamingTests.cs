using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Root and user-driven sessions hold <c>set_title</c> and rename cleanly live and after restart, while model-spawned
/// background sub-agents drop <c>set_title</c> and use their default kind/task label. Explicitly set child names still
/// flow through the snapshot, breadcrumb, tree row and finished menu.
/// </summary>
public sealed class SubAgentNamingTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_name_the_model_wrote_moves_every_readout_of_the_child()
    {
        var agent = Agent();
        Assert.Equal("Worker-1", agent.DisplayName);

        agent.NoteTitle("梳理登录跳转");

        Assert.Equal("梳理登录跳转", agent.DisplayName);
        Assert.Equal("梳理登录跳转", agent.TabTitle);
        Assert.Equal("梳理登录跳转", agent.BreadcrumbName);
        Assert.Equal("梳理登录跳转 · task", agent.HistoryName);

        // The tree reads the same name off the snapshot the tab hands it.
        Assert.Equal("梳理登录跳转", SessionWorkspaceViewModel.SnapshotOf(agent).Name);
    }

    [Fact]
    public void Root_and_user_sessions_hold_set_title_while_model_spawned_children_drop_it()
    {
        var registry = new ToolRegistry(
        [
            new SetTitleTool((_, _, _) => ValueTask.FromResult<string?>(null)),
            new NamedTool("read"),
        ]);

        var root = registry.Select(toolNames: null, canSpawn: true, subAgentTools: []);
        var rootListed = registry.Select(toolNames: ["read"], canSpawn: true, subAgentTools: [], isRoot: true);
        var userSession = registry.Select(toolNames: ["read"], canSpawn: true, subAgentTools: [], isRoot: false, userSession: true);
        var childAll = registry.Select(toolNames: null, canSpawn: true, subAgentTools: [], isRoot: false, userSession: false);
        var childExplicit = registry.Select(toolNames: ["read", "set_title"], canSpawn: true, subAgentTools: [], isRoot: false, userSession: false);
        var leaf = registry.Select(toolNames: ["read", "set_title"], canSpawn: false, subAgentTools: [], isRoot: false, userSession: false, leaf: true);

        Assert.Equal(["read", "set_title"], Names(root));
        Assert.Equal(["read", "set_title"], Names(rootListed));
        Assert.Equal(["read", "set_title"], Names(userSession));
        Assert.Equal(["read"], Names(childAll));
        Assert.Equal(["read"], Names(childExplicit));
        Assert.Equal(["read"], Names(leaf));
    }

    private static IReadOnlyList<string> Names(ToolRegistry registry) =>
        registry.Tools.Select(tool => tool.Definition.Name).ToList();

    /// <summary>The one non-naming tool these cases build a registry with.</summary>
    private sealed class NamedTool(string name) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, "test tool", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            throw new NotSupportedException("the registry cases never invoke a tool");
    }

    [Fact]
    public void A_stored_child_row_keeps_the_name_its_model_wrote_and_its_kind_before_that()
    {
        const string WorkerKind = "Worker";
        var named = StoredChild(WorkerKind, "梳理登录跳转", SessionTitleSource.Agent);
        var unnamed = StoredChild(WorkerKind, "Worker: task", titleSource: null);

        var rows = ProjectTreeViewModel.PlanStoredAgents(
            new[] { named, unnamed }.ToLookup(child => child.ParentSessionId!),
            "root",
            "root",
            [],
            level: 1);

        // A name the model wrote outlives the live id that prompted it; a row it never named stays the kind alone.
        Assert.Equal("梳理登录跳转", rows[0].Title);
        Assert.Equal(WorkerKind, rows[1].Title);
        Assert.All(rows, row => Assert.Equal(TreeNodeKind.SubAgent, row.Kind));
    }

    private static SubAgentViewModel Agent() => new(
        "session",
        "Worker-1",
        "child-session",
        "Worker",
        "task",
        "child-model",
        stopRequested: null);

    private static SessionInfo StoredChild(string kind, string title, string? titleSource) => new(
        "child-session",
        @"C:\nowhere",
        title,
        At)
    {
        ProjectId = "project",
        ParentSessionId = "root",
        AgentKind = kind,
        Task = "task",
        TitleSource = titleSource,
    };
}
