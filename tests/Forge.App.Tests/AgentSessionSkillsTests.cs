using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Preferences;
using Forge.App.Skills;
using Forge.App.ViewModels;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// An agent session's kind index is part of the definition the host runs, and that definition is handed over again whenever a
/// stored session is resumed - after a restart, or when the user changes its kind or model. Both paths have to decorate with
/// the host's skill snapshot: the resume path once passed the bare kind, so a rebuilt instance lost its index and its
/// <c>skill</c> tool while the page and the prompt claimed the kind's set was there.
/// </summary>
public sealed class AgentSessionSkillsTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-agent-skill-index-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_resumed_agent_session_runs_the_kind_index_and_the_skill_tool()
    {
        Skill("codemode");
        Skill("csharp-file-apps");
        var store = TempDirectories.Sessions(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "Root"), CancellationToken.None);
        var child = await store.CreateAsync(
            new SessionCreate(directory, "Worker 1")
            {
                ParentSessionId = root.Id,
                ChildDriver = AgentSessionKinds.ChildDriverUser,
                AgentKind = "Worker",
            },
            CancellationToken.None);
        var preferences = new AppPreferences();
        using var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => throw new InvalidOperationException("no model call happens in this test."),
                HostClient: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                SkillSettings = () => SkillPreferences.From(preferences),
            },
            root);

        var instance = await runtime.ResumeUserChildAsync(
            child.Id,
            directory,
            BuiltInAgents.Worker,
            TestContext.Current.CancellationToken);

        // The Worker's two default product skills are here as workspace copies, so the kind set is not empty.
        Assert.NotNull(instance.Definition.ToolNames);
        Assert.Contains("skill", instance.Definition.ToolNames!, StringComparer.Ordinal);
        Assert.Contains("- codemode — ", instance.Definition.Prompt, StringComparison.Ordinal);
        Assert.Contains("- csharp-file-apps — ", instance.Definition.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("<workflow-routing>", instance.Definition.Prompt, StringComparison.Ordinal);
    }

    private void Skill(string name)
    {
        var folder = Path.Combine(directory, ".forge", "skills", name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "SKILL.md"),
            $"---\nname: {name}\ndescription: {name} does a thing\n---\nbody\n");
    }
}
