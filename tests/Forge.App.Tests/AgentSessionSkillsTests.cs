using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Preferences;
using Forge.App.Skills;
using Forge.App.ViewModels;
using Forge.Core.Agents;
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
        var (runtime, instance) = await ResumedWorkerAsync();
        using (runtime)
        {
            // The Worker's two default product skills are here as workspace copies, so the kind set is not empty.
            Assert.NotNull(instance.Definition.ToolNames);
            Assert.Contains("skill", instance.Definition.ToolNames!, StringComparer.Ordinal);
            Assert.Contains("- codemode — ", instance.Definition.Prompt, StringComparison.Ordinal);
            Assert.Contains("- csharp-file-apps — ", instance.Definition.Prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("<workflow-routing>", instance.Definition.Prompt, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_window_sizes_the_kind_index_apart_from_the_role_it_was_appended_to()
    {
        // The two rows are the prompt the instance actually runs, split at the separator the decoration inserts. Counting the
        // index inside the role row too is the way this table silently doubles it - the numbers still add up to something.
        Skill("codemode");
        Skill("csharp-file-apps");
        var (runtime, instance) = await ResumedWorkerAsync();
        using (runtime)
        {
            var usage = runtime.DescribeUsage(AgentUsageScope.UserSession(BuiltInAgents.Worker));

            var role = Assert.Single(usage.Prompts, row => row.Kind == PromptUsageKind.Role);
            var skills = Assert.Single(usage.Prompts, row => row.Kind == PromptUsageKind.Skills);
            Assert.Equal(BuiltInAgents.Worker.Prompt.Length, role.Size.Chars);
            Assert.Equal(
                instance.Definition.Prompt.Length - BuiltInAgents.Worker.Prompt.Length - 2,
                skills.Size.Chars);
            Assert.Equal(
                ["codemode", "csharp-file-apps"],
                skills.Parts!.Where(part => part.Kind == PromptPartKind.Skill).Select(part => part.Name));

            // The rendering block is the root's alone, and the index that is listed is the bare kind one.
            Assert.DoesNotContain(usage.Prompts, row => row.Kind == PromptUsageKind.Rendering);
            Assert.Equal(PromptPartKind.Framework, skills.Parts![0].Kind);
            Assert.DoesNotContain("workflow-routing", skills.Parts![0].Name, StringComparison.Ordinal);
        }
    }

    /// <summary>One stored root and its Worker child, resumed on a runtime whose host therefore exists.</summary>
    private async Task<(SessionRuntime Runtime, AgentInstance Instance)> ResumedWorkerAsync()
    {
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
        var runtime = new SessionRuntime(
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
        return (runtime, instance);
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
