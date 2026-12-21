using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Core.Tools.Web;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a session's role gives it: every main session is an independent root with a Depth 0 runtime and the full root tool
/// surface, while a model-spawned child session (carrying <see cref="SessionInfo.ParentSessionId"/>) never owns a runtime
/// and runs a Depth 1 tool selection.
/// </summary>
public sealed class SessionRoleRuntimeTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-role-");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    private sealed class ProbeTool(string name) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    private static string[] Names(ToolRegistry registry) =>
        [.. registry.Definitions.Select(static definition => definition.Name)];

    [Fact]
    public async Task Main_sessions_get_independent_runtimes_while_sub_agent_sessions_never_own_one()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        using var runtimes = new AgentRuntimeManager(
            new AgentRuntimeServices(
                ProviderFactory: _ => throw new InvalidOperationException("no provider is built in this test"),
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")));

        var child = new SessionInfo("child", directory, "child", DateTimeOffset.UnixEpoch) { ParentSessionId = "root" };
        Assert.Throws<InvalidOperationException>(() => runtimes.Get(child));

        var first = new SessionInfo("main-1", directory, "one", DateTimeOffset.UnixEpoch);
        var second = new SessionInfo("main-2", directory, "two", DateTimeOffset.UnixEpoch);
        using var firstRuntime = runtimes.Get(first);
        using var secondRuntime = runtimes.Get(second);
        Assert.Equal(first.Id, firstRuntime.SessionId);
        Assert.Equal(second.Id, secondRuntime.SessionId);
        Assert.NotSame(firstRuntime, secondRuntime);
    }

    private static readonly string[] TodoTools =
    [
        TodoListTool.Name,
        TodoAddTool.Name,
        TodoUpdateTool.Name,
        TodoPromoteTool.Name,
        TodoRemoveTool.Name,
        TodoWriteTool.Name,
        TodoPlanSummaryTool.Name,
    ];

    [Fact]
    public void The_extension_tools_reach_only_the_root_agent()
    {
        var tools = new List<ITool>
        {
            new ProbeTool(ExtensionToolNames.Extension),
            new ProbeTool("read"),
        };
        tools.AddRange(TodoTools.Select(static name => new ProbeTool(name)));
        var registry = new ToolRegistry(tools);

        var root = registry.Select(permissions: null, model: null, canSpawn: true, isRoot: true);
        foreach (var name in ExtensionToolNames.AllowedWithoutAsking)
        {
            Assert.Contains(name, Names(root));
        }

        foreach (var name in TodoTools)
        {
            Assert.Contains(name, Names(root));
        }

        var child = registry.Select(permissions: null, model: null, canSpawn: true, isRoot: false);
        foreach (var name in ExtensionToolNames.AllowedWithoutAsking)
        {
            Assert.DoesNotContain(name, Names(child));
        }

        Assert.Contains("read", Names(child));
        Assert.DoesNotContain(AskUserTool.Name, Names(child));
    }

    [Fact]
    public void The_built_in_kinds_that_work_against_the_web_hold_its_tools()
    {
        var registry = new ToolRegistry(
        [
            new ProbeTool("read"),
            new ProbeTool("shell"),
            new ProbeTool("git_diff"),
            new ProbeTool(WebSearchTool.Name),
            new ProbeTool(WebFetchTool.Name),
        ]);

        foreach (var kind in new[] { BuiltInAgents.Scout, BuiltInAgents.Worker, BuiltInAgents.Plan })
        {
            var selected = registry.Select(kind.Permissions, model: null, canSpawn: true, isRoot: false);
            Assert.Contains(WebSearchTool.Name, Names(selected));
            Assert.Contains(WebFetchTool.Name, Names(selected));
        }

        var reviewer = registry.Select(BuiltInAgents.Reviewer.Permissions, model: null, canSpawn: true, isRoot: false);
        Assert.DoesNotContain(WebSearchTool.Name, Names(reviewer));
        Assert.DoesNotContain(WebFetchTool.Name, Names(reviewer));
    }

    [Fact]
    public void An_allow_list_keeps_every_retrieval_tool_and_the_root_keeps_its_user_facing_tools()
    {
        var registry = new ToolRegistry(
        [
            new ProbeTool("read"),
            new ProbeTool("shell"),
            new ProbeTool(SessionReadTool.Name),
            new ProbeTool(SessionSearchTool.Name),
            new ProbeTool(AskUserTool.Name),
            .. TodoTools.Select(static name => new ProbeTool(name)),
        ]);

        var child = registry.Select(ToolPermissions.FromAllowList(["read"]), model: null, canSpawn: false, isRoot: false);
        Assert.Equal(
            ["read", SessionReadTool.Name, SessionSearchTool.Name],
            Names(child));

        var root = registry.Select(ToolPermissions.FromAllowList(["read"]), model: null, canSpawn: false, isRoot: true);
        Assert.Equal(
            [
                AskUserTool.Name,
                "read",
                SessionReadTool.Name,
                SessionSearchTool.Name,
                TodoAddTool.Name,
                TodoListTool.Name,
                TodoPlanSummaryTool.Name,
                TodoPromoteTool.Name,
                TodoRemoveTool.Name,
                TodoUpdateTool.Name,
                TodoWriteTool.Name,
            ],
            Names(root));
    }

    [Fact]
    public void Git_commit_reaches_the_root_but_never_a_model_child()
    {
        var registry = new ToolRegistry(
        [
            new ProbeTool("read"),
            new ProbeTool(GitToolNames.Commit),
        ]);

        var root = registry.Select(permissions: null, model: null, canSpawn: false, isRoot: true);
        Assert.Contains(GitToolNames.Commit, Names(root));

        var child = registry.Select(permissions: null, model: null, canSpawn: false, isRoot: false);
        Assert.DoesNotContain(GitToolNames.Commit, Names(child));

        var listed = registry.Select(ToolPermissions.FromAllowList([GitToolNames.Commit]), model: null, canSpawn: false, isRoot: false);
        Assert.DoesNotContain(GitToolNames.Commit, Names(listed));

        var narrowRoot = registry.Select(ToolPermissions.FromAllowList(["read"]), model: null, canSpawn: false, isRoot: true);
        Assert.Contains(GitToolNames.Commit, Names(narrowRoot));
    }

    [Fact]
    public void Ask_user_reaches_only_the_root()
    {
        var registry = new ToolRegistry(
        [
            new ProbeTool("read"),
            new ProbeTool(AskUserTool.Name),
        ]);

        var root = registry.Select(permissions: null, model: null, canSpawn: false, isRoot: true);
        Assert.Contains(AskUserTool.Name, Names(root));

        var child = registry.Select(permissions: null, model: null, canSpawn: false, isRoot: false);
        Assert.DoesNotContain(AskUserTool.Name, Names(child));

        var listed = registry.Select(ToolPermissions.FromAllowList([AskUserTool.Name]), model: null, canSpawn: false, isRoot: false);
        Assert.DoesNotContain(AskUserTool.Name, Names(listed));
    }
}
