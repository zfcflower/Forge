using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.ViewModels.Settings;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.RunCodeHost;
using CodeExecutionOptions = Forge.Plugin.Sdk.CodeExecutionOptions;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The <c>tools</c> page's catalog is the installation's, not a session's: <see cref="ToolCatalog.Describe"/> reads the
/// composition's services, so it lists the product's tools with no tab open and before any turn has built a host — the page
/// used to go blank in exactly that state. What a session registered stays the resource window's reading, sized against this
/// same catalog.
/// </summary>
public sealed class ToolCatalogTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-tool-catalog-");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    private sealed class ProbeTool(string name, ToolSideEffect effect = ToolSideEffect.ReadOnly) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, "probe", "{}");

        public ToolSideEffect SideEffect => effect;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    /// <summary>Services with no session behind them: no plugin runtime, no git, no MCP, no web services and no providers.</summary>
    private AgentRuntimeServices Services(ISessionStore store) =>
        new(
            ProviderFactory: _ => throw new InvalidOperationException("no provider is built in this test"),
            RunCode: null,
            Store: store,
            Catalog: (ISessionCatalog)store,
            Todos: TempDirectories.Todos(directory),
            Model: new ModelSettings("test-model"))
        {
            FileTools = [new ProbeTool("read"), new ProbeTool("shell", ToolSideEffect.Execute)],
        };

    [Fact]
    public async Task The_catalog_is_a_property_of_the_installation_not_of_a_session()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);

        var descriptors = ToolCatalog.Describe(Services(store));
        var byName = descriptors.ToDictionary(static descriptor => descriptor.Name, StringComparer.Ordinal);

        // The app's own tool families, named from the services rather than from a host that ran a turn.
        Assert.Equal(ToolGroups.Files, byName["read"].Group);
        Assert.Equal(ToolGroups.Files, byName["shell"].Group);

        // Core's built-ins: a static table, so one missing name is a page with a row silently gone.
        foreach (var name in new[] { "todo_list", "todo_add", "todo_update", "todo_promote", "todo_remove", "todo_write", "todo_plan_summary" })
        {
            Assert.Equal(ToolGroups.Session, byName[name].Group);
        }

        Assert.Equal(ToolGroups.Session, byName[Forge.Abstractions.SessionReplies.ToolName].Group);
        Assert.Equal(ToolOrigin.BuiltIn, byName["spawn_agent"].Origin);

        // The spec tools were missing from the page for as long as this list was hand-copied per session.
        Assert.Equal(ToolGroups.Retrieval, byName["spec_get"].Group);
        Assert.Equal(ToolGroups.Retrieval, byName["spec_graph"].Group);
        Assert.Equal(ToolGroups.Retrieval, byName["spec_validate"].Group);

        // Nothing that this installation cannot register: no plugin runtime means no plugin tools, no run_code and no
        // extension authoring tools, and no web services means no web group at all.
        Assert.DoesNotContain(descriptors, static descriptor => descriptor.Origin == ToolOrigin.Extension);
        Assert.DoesNotContain("run_code", byName.Keys);
        Assert.DoesNotContain(descriptors, static descriptor => descriptor.Group == ToolGroups.Web);
    }

    [Fact]
    public async Task Web_tools_are_listed_exactly_as_the_web_services_offer_them()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);

        // web_fetch is offered with or without a search backend; the page lists what the factory returns rather than
        // deciding for itself, so the group can never claim a tool the session would not get.
        var services = Services(store);
        Assert.DoesNotContain(ToolCatalog.Describe(services), static descriptor => descriptor.Group == ToolGroups.Web);

        services.WebTools = () => [new ProbeTool("web_fetch")];
        var byName = ToolCatalog.Describe(services).ToDictionary(static descriptor => descriptor.Name, StringComparer.Ordinal);

        Assert.Equal(ToolGroups.Web, byName["web_fetch"].Group);
        Assert.Equal(ToolOrigin.BuiltIn, byName["web_fetch"].Origin);
    }

    [Fact]
    public async Task The_page_lists_the_file_group_first_and_sorts_every_group()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);

        var groups = ToolsSettingsSectionViewModel.Build(ToolCatalog.Describe(Services(store)), preferences: null);

        // The fixed order starts with the file group, and rows inside a group are ordinal by name.
        Assert.Equal(["read", "shell"], groups[0].Tools.Select(static row => row.Name));
        Assert.All(groups, static group => Assert.NotEmpty(group.Tools));

        // The spec tools land in the retrieval group, and only there.
        var retrieval = groups.Where(static group => group.Tools.Any(static row => row.Name == "spec_get")).ToList();
        Assert.Single(retrieval);
        Assert.Contains(retrieval[0].Tools, static row => row.Name == "spec_validate");
    }

    /// <summary>
    /// The duration bar colours a step by its action family, and a replayed transcript has only the name and optional provider
    /// kind the messages kept - so the family table is static while the catalog needs the composition's services. This walks
    /// what the catalog publishes and holds the table against it across every action-kind family (<see cref="StepFamily.Files"/>,
    /// <see cref="StepFamily.Retrieval"/>, <see cref="StepFamily.Edit"/>, <see cref="StepFamily.Delete"/>,
    /// <see cref="StepFamily.Execute"/>, <see cref="StepFamily.Script"/>, <see cref="StepFamily.Git"/>,
    /// <see cref="StepFamily.Web"/>, <see cref="StepFamily.Session"/>, <see cref="StepFamily.Agents"/>, and
    /// <see cref="StepFamily.Extensions"/>), so a new tool cannot silently fall back to grey.
    /// </summary>
    [Fact]
    public async Task Every_catalogued_tool_lands_in_the_family_of_its_group()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);

        var descriptors = ToolCatalog.Describe(Services(store));
        Assert.NotEmpty(descriptors);
        foreach (var descriptor in descriptors)
        {
            var expected = ExpectedFamily(descriptor.Name, descriptor.Group);
            Assert.True(expected == ToolFamilies.Of(descriptor.Name), $"{descriptor.Name} ({descriptor.Group})");
        }

        // Also pin the action-kind split for built-in names Services(store) does not attach (git/web/extensions/script/mutations).
        Assert.Equal(StepFamily.Files, ToolFamilies.Of("read"));
        Assert.Equal(StepFamily.Retrieval, ToolFamilies.Of("grep"));
        Assert.Equal(StepFamily.Edit, ToolFamilies.Of("edit"));
        Assert.Equal(StepFamily.Delete, ToolFamilies.Of("delete"));
        Assert.Equal(StepFamily.Execute, ToolFamilies.Of("shell"));
        Assert.Equal(StepFamily.Script, ToolFamilies.Of(ToolCatalog.RunCode));
        Assert.Equal(StepFamily.Git, ToolFamilies.Of("git_status"));
        Assert.Equal(StepFamily.Web, ToolFamilies.Of("web_fetch"));
        Assert.Equal(StepFamily.Session, ToolFamilies.Of(TodoListTool.Name));
        Assert.Equal(StepFamily.Agents, ToolFamilies.Of("spawn_agent"));
        Assert.Equal(StepFamily.Extensions, ToolFamilies.Of(ExtensionToolNames.Extension));

        static StepFamily ExpectedFamily(string name, string group) => name switch
        {
            ToolCatalog.RunCode => StepFamily.Script,
            "write" or "edit" or "patch" or "copy" or "move" or "spec_edit" => StepFamily.Edit,
            "delete" => StepFamily.Delete,
            "shell" => StepFamily.Execute,
            "find" or "grep" or CodeToolNames.FindSymbol or CodeToolNames.FindDefinition or CodeToolNames.FindReferences => StepFamily.Retrieval,
            _ => group switch
            {
                ToolGroups.Files => StepFamily.Files,
                ToolGroups.Git => StepFamily.Git,
                ToolGroups.Web => StepFamily.Web,
                ToolGroups.Session => StepFamily.Session,
                ToolGroups.Agents => StepFamily.Agents,
                ToolGroups.Retrieval => StepFamily.Retrieval,
                ToolGroups.Extensions => StepFamily.Extensions,
                _ => StepFamily.Other,
            },
        };
    }

    [Theory]
    [InlineData("custom_tool", "read", "Files")]
    [InlineData("custom_tool", "search", "Retrieval")]
    [InlineData("custom_tool", "edit", "Edit")]
    [InlineData("custom_tool", "move", "Edit")]
    [InlineData("custom_tool", "delete", "Delete")]
    [InlineData("custom_tool", "execute", "Execute")]
    [InlineData("custom_tool", "fetch", "Web")]
    [InlineData("custom_tool", "think", "Thinking")]
    [InlineData("custom_tool", "switch_mode", "Session")]
    [InlineData("custom_tool", "EDIT", "Edit")]
    [InlineData("read", "execute", "Execute")]
    [InlineData("read", null, "Files")]
    [InlineData("read", "", "Files")]
    [InlineData("edit", "unknown_kind", "Edit")]
    [InlineData("unknown_tool", "unknown_kind", "Other")]
    public void Tool_families_prefer_recognized_provider_kind_and_fall_back_to_name(
        string name,
        string? toolKind,
        string expected)
    {
        Assert.Equal(Enum.Parse<StepFamily>(expected), ToolFamilies.Of(name, toolKind));
    }

    [Fact]
    public async Task A_tool_another_feature_needs_carries_no_switch()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);

        var byName = ToolCatalog.Describe(Services(store)).ToDictionary(static descriptor => descriptor.Name, StringComparer.Ordinal);

        // The sub-agent control tools are its only handle on the children it already spawned, and skill is how the
        // orchestration's index is made good on: switching any of them off leaves a feature with no entry point, so the
        // page offers no switch.
        Assert.False(byName["subagent"].CanDisable);
        Assert.False(byName["skill"].CanDisable);
        Assert.DoesNotContain("read_artifact", byName.Keys);

        // The two names are pinned here independently: deriving the expectation from HarnessRetrievalTools itself would let
        // a tool drop out of both lists without this test noticing.
        Assert.Equal(
            ["session_read", "session_search"],
            ToolRegistry.HarnessRetrievalTools);

        // Retrieval is a session's own past; the loop writes session_read into a receipt pointer, so neither may be
        // switched off.
        foreach (var name in ToolRegistry.HarnessRetrievalTools)
        {
            Assert.False(byName[name].CanDisable, $"{name} must have no switch: it is how the session's own past is read back.");
        }

        // Everything else on the page is the user's to switch off, and the stored switch is what the next turn applies.
        Assert.True(byName["read"].CanDisable);
        foreach (var name in new[] { "todo_list", "todo_add", "todo_update", "todo_promote", "todo_remove", "todo_write", "todo_plan_summary" })
        {
            Assert.True(byName[name].CanDisable);
        }

        Assert.True(byName["spawn_agent"].CanDisable);
    }

    /// <summary>
    /// A script may call only the tools its agent holds <em>and</em> that belong to the script surface; everything else is
    /// never callable. That set is one constant, and this holds it to the catalog and to the codemode skill: every Core
    /// built-in (plus <c>skill</c>, which is added outside it) is in the set and named in the skill, so a harness tool added
    /// to the catalog cannot go unclassified.
    /// <para>The description no longer renders the set - one sentence names its categories, because a role's own list is what a
    /// model acts on and the enumeration was half tools the agent does not even hold - so the description is not checked here.</para>
    /// </summary>
    [Fact]
    public void The_codemode_skill_and_the_catalog_agree_on_every_harness_tool_a_script_cannot_call()
    {
        var skill = File.ReadAllText(Path.Combine(
            RepositoryRoot(), "src", "Forge.App", "Skills", "BuiltIn", "codemode", "SKILL.md"));

        Assert.Equal(["ask_user_question", "run_code"], RunCodeDescription.NeverCallable.Order(StringComparer.Ordinal));

        foreach (var name in RunCodeDescription.NeverCallable)
        {
            Assert.Contains("`" + name + "`", skill, StringComparison.Ordinal);
        }

        // The script's ToolResult is the four members the skill names - a model that reads .Content writes a script that
        // cannot compile, so the surface is pinned here rather than discovered by a CS1061 at run time.
        foreach (var member in new[] { "IsSuccess", "Value", "Error", "ValueOrThrow()" })
        {
            Assert.Contains("`" + member + "`", skill, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(".Content", skill, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_resource_is_catalogued_as_a_switchable_built_in_retrieval_tool_when_mcp_is_configured()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var preferences = new Forge.App.Preferences.PreferencesStore(Path.Combine(directory, "settings.json"));
        var mcpStore = new Forge.App.Services.McpConfigStore(
            Path.Combine(directory, "global-mcp.json"),
            directory);
        await using var mcp = Forge.App.Composition.McpServices.Create(mcpStore, preferences);

        var services = Services(store) with { Mcp = mcp };
        var byName = ToolCatalog.Describe(services).ToDictionary(static descriptor => descriptor.Name, StringComparer.Ordinal);

        Assert.Equal(ToolOrigin.BuiltIn, byName[Forge.Mcp.McpResourceTool.Name].Origin);
        Assert.Equal(ToolGroups.Retrieval, byName[Forge.Mcp.McpResourceTool.Name].Group);
        Assert.True(byName[Forge.Mcp.McpResourceTool.Name].CanDisable);
        Assert.Equal(StepFamily.Retrieval, ToolFamilies.Of(Forge.Mcp.McpResourceTool.Name));
    }

    [Fact]
    public void Every_built_in_tool_admitted_to_scripts_has_a_compiled_request_struct()
    {
        var builtInTools = ToolFamilies.Known.Keys
            .Distinct(StringComparer.Ordinal)
            .Select(static name => (ITool)new ProbeTool(name))
            .ToArray();
        var scriptableNames = CodeModeTools.Collect(builtInTools)
            .Select(static tool => tool.Definition.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var requestNames = typeof(Forge.Scripting.Tools.IScriptToolRequest).Assembly
            .GetTypes()
            .Where(static type => type.IsValueType && typeof(Forge.Scripting.Tools.IScriptToolRequest).IsAssignableFrom(type))
            .Select(static type => (string)type.GetProperty(nameof(Forge.Scripting.Tools.IScriptToolRequest.ToolName))!.GetValue(null)!)
            .ToHashSet(StringComparer.Ordinal);

        var missing = scriptableNames.Where(name => !requestNames.Contains(name)).ToArray();
        Assert.Empty(missing);
    }

    /// <summary>The tested binary lives under <c>tests/Forge.App.Tests/bin/&lt;configuration&gt;/&lt;tfm&gt;</c>.</summary>
    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Forge.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Forge.slnx above {AppContext.BaseDirectory}.");
    }
}
