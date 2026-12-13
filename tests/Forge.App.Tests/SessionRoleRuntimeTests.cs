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
/// What a session's role gives it: a root runs its own runtime (a Depth 0 agent, the whole tool surface, the extension tools
/// included) while an agent session runs one Depth 1 instance of its root's host. Both halves are pinned here because the
/// role lives in the store (<c>sessions.parent_session_id</c>) and a tab that keeps the other role's runtime or tool surface
/// is the whole class of defect this covers.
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
    public async Task An_agent_session_never_owns_a_runtime()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        using var runtimes = new AgentRuntimeManager(
            new AgentRuntimeServices(
                ProviderFactory: _ => throw new InvalidOperationException("no provider is built in this test"),
                HostClient: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")));

        var agent = new SessionInfo("child", directory, "child", DateTimeOffset.UnixEpoch)
        {
            ParentSessionId = "root",
            ChildDriver = "user",
        };

        // A runtime of its own would give the child a Depth 0 agent: its own turn gate, its own approval handler and the
        // root's tool surface - exactly what a demoted root must not keep.
        Assert.Throws<InvalidOperationException>(() => runtimes.Get(agent));

        var root = new SessionInfo("root", directory, "root", DateTimeOffset.UnixEpoch);
        using var runtime = runtimes.Get(root);
        Assert.Equal(root.Id, runtime.SessionId);
    }

    // forge-core/R9
    [Fact]
    public void The_extension_tools_reach_the_root_agent_and_no_agent_session()
    {
        var tools = new List<ITool>
        {
            new ProbeTool(ExtensionToolNames.List),
            new ProbeTool(ExtensionToolNames.Stage),
            new ProbeTool(ExtensionToolNames.Manage),
            new ProbeTool("read"),
            new ProbeTool("todo"),
        };
        var registry = new ToolRegistry(tools);

        var root = registry.Select(toolNames: null, canSpawn: true, subAgentTools: [], isRoot: true, canMessage: true);
        foreach (var name in ExtensionToolNames.AllowedWithoutAsking)
        {
            Assert.Contains(name, Names(root));
        }

        Assert.Contains("todo", Names(root));

        // An agent session (the user-driven child) keeps what its kind may call; all three authoring tools are the root's alone.
        var agent = registry.Select(toolNames: null, canSpawn: true, subAgentTools: [], isRoot: false, canMessage: true);
        foreach (var name in ExtensionToolNames.AllowedWithoutAsking)
        {
            Assert.DoesNotContain(name, Names(agent));
        }

        Assert.Contains("read", Names(agent));
        Assert.Contains("todo", Names(agent));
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
            var selected = registry.Select(kind.ToolNames, canSpawn: true, subAgentTools: [], isRoot: false, canMessage: false);
            Assert.Contains(WebSearchTool.Name, Names(selected));
            Assert.Contains(WebFetchTool.Name, Names(selected));
        }

        // The reviewer judges a change that lives in the repository; fetched web content is untrusted input and must never
        // reach the verdict.
        var reviewer = registry.Select(BuiltInAgents.Reviewer.ToolNames, canSpawn: true, subAgentTools: [], isRoot: false, canMessage: false);
        Assert.DoesNotContain(WebSearchTool.Name, Names(reviewer));
        Assert.DoesNotContain(WebFetchTool.Name, Names(reviewer));
    }

    [Fact]
    public void An_allow_list_keeps_every_retrieval_tool_and_a_user_session_can_ask_and_plan()
    {
        // A spilled result ends in "next: read_artifact {...}", a moved-out one in read_session, a folded turn in read_context:
        // a kind whose list leaves them out (every built-in kind did) was handed a next step it could not call. The two
        // searches ride along because a resumable kind works across turns and must find a range it was never handed.
        var registry = new ToolRegistry(
        [
            new ProbeTool("read"),
            new ProbeTool("shell"),
            new ProbeTool(ReadArtifactTool.Name),
            new ProbeTool(ReadSessionTool.Name),
            new ProbeTool(SearchSessionTool.Name),
            new ProbeTool(AskUserTool.Name),
            new ProbeTool(TodoTool.Name),
        ]);

        // The registry sorts by name, and a selection keeps the registry's order.
        var child = registry.Select(["read"], canSpawn: false, subAgentTools: [], isRoot: false, canMessage: false);
        Assert.Equal(
            ["read", ReadArtifactTool.Name, ReadSessionTool.Name, SearchSessionTool.Name],
            Names(child));

        var userSession = registry.Select(["read"], canSpawn: false, subAgentTools: [], isRoot: false, canMessage: true, userSession: true);
        Assert.Equal(
            [AskUserTool.Name, "read", ReadArtifactTool.Name, ReadSessionTool.Name, SearchSessionTool.Name, TodoTool.Name],
            Names(userSession));
    }

    // forge-core-sessions/R3
    [Fact]
    public void Git_commit_reaches_the_root_and_a_session_the_user_drives_but_never_a_model_child()
    {
        var registry = new ToolRegistry(
        [
            new ProbeTool("read"),
            new ProbeTool(GitToolNames.Commit),
        ]);

        var userSession = registry.Select(toolNames: null, canSpawn: false, subAgentTools: [], isRoot: false, canMessage: false, userSession: true);
        Assert.Contains(GitToolNames.Commit, Names(userSession));

        // The root commits its own turns' paths with the same tool, checklist or not: its work is its own to commit.
        var root = registry.Select(toolNames: null, canSpawn: false, subAgentTools: [], isRoot: true, canMessage: false);
        Assert.Contains(GitToolNames.Commit, Names(root));

        // A model-spawned child's work belongs to the session that dispatched it, so the child loses git_commit even when
        // the registry holds it and its allow-list is unrestricted.
        var modelChild = registry.Select(toolNames: null, canSpawn: false, subAgentTools: [], isRoot: false, canMessage: false);
        Assert.DoesNotContain(GitToolNames.Commit, Names(modelChild));

        // Naming it in the allow-list does not bring it back without the user session.
        var listed = registry.Select([GitToolNames.Commit], canSpawn: false, subAgentTools: [], isRoot: false, canMessage: false);
        Assert.DoesNotContain(GitToolNames.Commit, Names(listed));

        var listedUser = registry.Select([GitToolNames.Commit], canSpawn: false, subAgentTools: [], isRoot: false, canMessage: false, userSession: true);
        Assert.Contains(GitToolNames.Commit, Names(listedUser));

        // The root's commit tool is allow-list-proof like the retrieval tools: a root whose list names something else keeps the
        // one verb that commits its own turns' paths, because that list narrows its work and not where the work lands.
        var narrowRoot = registry.Select(["read"], canSpawn: false, subAgentTools: [], isRoot: true, canMessage: false);
        Assert.Contains(GitToolNames.Commit, Names(narrowRoot));
    }

    [Fact]
    public void Ask_user_reaches_only_the_conversation_holders()
    {
        var registry = new ToolRegistry(
        [
            new ProbeTool("read"),
            new ProbeTool(AskUserTool.Name),
        ]);

        // The root's own turn and the sessions the user drives are the two with someone in front of the window to answer.
        var root = registry.Select(toolNames: null, canSpawn: false, subAgentTools: [], isRoot: true, canMessage: true);
        Assert.Contains(AskUserTool.Name, Names(root));

        // A model-spawned child has nobody to answer: its blocker goes back to its caller in the report instead, and naming the
        // tool in its allow-list does not bring it back.
        var modelChild = registry.Select(toolNames: null, canSpawn: false, subAgentTools: [], isRoot: false, canMessage: false);
        Assert.DoesNotContain(AskUserTool.Name, Names(modelChild));

        var listed = registry.Select([AskUserTool.Name], canSpawn: false, subAgentTools: [], isRoot: false, canMessage: false);
        Assert.DoesNotContain(AskUserTool.Name, Names(listed));

        // A session the user drives that declares a narrow face (the review chat) holds none of the user-session tools.
        var narrow = registry.Select([AskUserTool.Name], canSpawn: false, subAgentTools: [], isRoot: false, canMessage: true);
        Assert.DoesNotContain(AskUserTool.Name, Names(narrow));
    }
}
