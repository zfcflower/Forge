using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Services;
using Forge.App.Skills;
using Forge.Core.Prompts.Templates;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The product's own skills, end to end: the embedded resources materialized to a version directory, discovered from it
/// as the fourth locale, and the orchestration text the root agent is told. A skill folder renamed or a front matter key
/// mistyped disappears from all three without failing anything else, and the route it stood for silently stops existing.
/// </summary>
public sealed class OrchestrationSkillsTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-builtin-");

    public void Dispose()
    {
        TempDirectories.Delete(root);
    }

    private IReadOnlyList<SlashEntry> DiscoverBuiltIn()
    {
        var directory = BuiltInSkills.Materialize(root);
        Assert.NotNull(directory);
        return SkillCatalog.Discover(SkillSources.Resolve(null, null, directory, null)).Skills;
    }

    [Fact]
    public void The_product_ships_every_skill_the_default_orchestration_names()
    {
        var skills = DiscoverBuiltIn();

        Assert.Equal(
            ["asking-user-questions", "authoring-extensions", "brainstorming", "choosing-a-workflow", "codemode", "csharp-file-apps", "reviewing-a-pr", "shipping-a-pr", "todos", "writing-specs"],
            skills.Select(skill => skill.Name));
        // authoring-extensions, codemode, csharp-file-apps and writing-specs are techniques, not workflows: they must not show up in the orchestration chip or in the routing table.
        Assert.Equal(
            ["brainstorming", "reviewing-a-pr", "shipping-a-pr"],
            skills.Where(skill => skill.IsWorkflow).Select(skill => skill.Name));
        Assert.All(skills, skill => Assert.False(string.IsNullOrWhiteSpace(skill.Description)));
    }

    [Fact]
    public void The_routing_text_lists_every_skill_and_hands_the_decision_to_the_router()
    {
        var text = OrchestrationPrompt.Build(DiscoverBuiltIn());

        foreach (var name in new[] { "asking-user-questions", "authoring-extensions", "brainstorming", "choosing-a-workflow", "codemode", "csharp-file-apps", "reviewing-a-pr", "shipping-a-pr", "todos", "writing-specs" })
        {
            Assert.Contains("- " + name + " — ", text, StringComparison.Ordinal);
        }

        Assert.Contains("answer directly without loading `choosing-a-workflow`", text, StringComparison.Ordinal);
        Assert.Contains("load the `choosing-a-workflow` skill before any other tool call", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_root_todo_rule_is_thinkrails_three_line_plan_rule()
    {
        Assert.Equal(
            "This chat has a shared TODO list — your live plan for the conversation, which the user edits too.\n"
            + "A pending loose item already in that list is promoted into its own group when you take it into work, regardless of size.\n"
            + "When the user asks for a plan or new work needs at least three substantive execution steps, read the todos skill, create a concise plan once the task is understood enough to plan, and keep it current.",
            OrchestrationPrompt.TodoRule);
        Assert.True(OrchestrationPrompt.CanUseTodos(null));
        Assert.False(OrchestrationPrompt.CanUseTodos(new AgentDefinition(
            "Restricted",
            "no todo",
            "prompt",
            new ModelSettings("default", ThinkingEffort.Off),
            ToolPermissions.FromAllowList(["read"]))));
    }

    [Fact]
    public void The_router_skill_lists_every_built_in_workflow_and_exempts_pure_questions_and_lookups()
    {
        var skills = DiscoverBuiltIn();
        var router = skills.Single(skill => skill.Name == "choosing-a-workflow");
        var text = File.ReadAllText(router.Path);

        foreach (var workflow in skills.Where(skill => skill.IsWorkflow))
        {
            Assert.Contains($"| `{workflow.Name}` |", text, StringComparison.Ordinal);
            Assert.Contains($"`skill {{\"name\": \"{workflow.Name}\"}}`", text, StringComparison.Ordinal);
        }

        Assert.Contains("question, explanation, read-only lookup", text, StringComparison.Ordinal);
        Assert.Contains("## No route", text, StringComparison.Ordinal);
        Assert.Contains("test-only edits that keep product behavior unchanged", text, StringComparison.Ordinal);
        Assert.Contains("Test-only work — adding, hardening or auditing tests — is handled directly as a no-route task", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hardening-tests", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_tests_command_follows_repository_test_conventions_directly()
    {
        var body = BuiltInCommands.Tests.Body;

        Assert.Contains("Follow the repository's test conventions directly.", body, StringComparison.Ordinal);
        Assert.DoesNotContain("hardening-tests", body, StringComparison.Ordinal);
    }

    [Fact]
    public void The_router_skill_sends_behavior_preserving_tool_description_text_edits_directly()
    {
        var router = DiscoverBuiltIn().Single(skill => skill.Name == "choosing-a-workflow");

        var text = File.ReadAllText(router.Path);

        Assert.Contains("tool-description or prompt wording edit that keeps behavior and schema unchanged", text, StringComparison.Ordinal);
        Assert.Contains("is no route when tests guard it", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_brainstorming_skill_hands_spec_writing_to_the_shipped_technique()
    {
        var brainstorming = DiscoverBuiltIn().Single(skill => skill.Name == "brainstorming");

        var text = File.ReadAllText(brainstorming.Path);

        Assert.Contains("`skill {\"name\": \"writing-specs\"}`", text, StringComparison.Ordinal);
    }
}
