using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A sub-agent row is named from the task it was handed plus its kind unless a historical model-written name exists; it
/// never receives <c>set_title</c>, and only the default main root session spends a model call naming itself.
/// </summary>
public sealed class SubAgentNamingTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_task_derived_name_and_a_historical_model_name_move_every_readout_of_the_child()
    {
        var agent = Agent();
        Assert.Equal("task · Worker", agent.DisplayName);

        agent.NoteTitle("梳理登录跳转");

        Assert.Equal("梳理登录跳转", agent.DisplayName);
        Assert.Equal("梳理登录跳转", agent.TabTitle);
        Assert.Equal("梳理登录跳转", agent.BreadcrumbName);
        Assert.Equal("梳理登录跳转 · task", agent.HistoryName);

        // The tree reads the same name off the snapshot the tab hands it.
        Assert.Equal("梳理登录跳转", SessionWorkspaceViewModel.SnapshotOf(agent).Name);
    }

    [Fact]
    public void Only_the_unrestricted_root_keeps_set_title_children_never_do()
    {
        var registry = new ToolRegistry(
        [
            new SetTitleTool((_, _, _) => ValueTask.FromResult<string?>(null)),
            new NamedTool("read"),
            new NamedTool("ask_user"),
        ]);

        var root = registry.Select(permissions: null, model: null, canSpawn: true, isRoot: true);
        var rootListed = registry.Select(ToolPermissions.FromAllowList(["read"]), model: null, canSpawn: true, isRoot: true);
        var childAll = registry.Select(permissions: null, model: null, canSpawn: true, isRoot: false);
        var childExplicit = registry.Select(ToolPermissions.FromAllowList(["read", "set_title"]), model: null, canSpawn: true, isRoot: false);
        var childThatCannotSpawn = registry.Select(ToolPermissions.FromAllowList(["read", "set_title"]), model: null, canSpawn: false, isRoot: false);

        // The default main agent is unrestricted and keeps set_title; an allow-list that omits it does not get it forced
        // back, and no child ever holds it even when its own list names it.
        Assert.Equal(["ask_user", "read", "set_title"], Names(root));
        Assert.Equal(["ask_user", "read"], Names(rootListed));
        Assert.Equal(["read"], Names(childAll));
        Assert.Equal(["read"], Names(childExplicit));
        Assert.Equal(["read"], Names(childThatCannotSpawn));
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
    public void A_stored_child_row_keeps_the_name_its_model_wrote_and_derives_it_from_its_task_otherwise()
    {
        const string WorkerKind = "Worker";
        var named = StoredChild(WorkerKind, "梳理登录跳转", SessionTitleSource.Agent);
        var unnamed = StoredChild(WorkerKind, "Worker: task", titleSource: null);

        var rows = ProjectTreeViewModel.PlanStoredAgents(
            new[] { named, unnamed }.ToLookup(child => child.ParentSessionId!),
            "root",
            "root",
            []);

        // A name the model wrote outlives the live id that prompted it; a row it never named derives its label from the task.
        Assert.Equal("梳理登录跳转", rows[0].Title);
        Assert.Equal("task · Worker", rows[1].Title);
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
