using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Services;
using Forge.App.Skills;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The <c>skill</c> tool: which set a caller is checked against, the refusal each gate produces (with the names that caller
/// could in fact load), and the rule that a built host answers from its snapshot instead of re-scanning the disk.
/// </summary>
public sealed class SkillToolTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-skill-tool-");

    public void Dispose() => TempDirectories.Delete(root);

    private void Skill(string name, bool workflow = false)
    {
        var folder = Path.Combine(root, "ws", ".forge", "skills", name);
        Directory.CreateDirectory(folder);
        var flag = workflow ? "workflow: true\n" : string.Empty;
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\n{flag}description: d\n---\nbody of {name}\n");
    }

    private void SkillIn(string folder, string name)
    {
        var path = Path.Combine(root, "ws", ".forge", "skills", folder);
        Directory.CreateDirectory(path);
        File.WriteAllText(
            Path.Combine(path, "SKILL.md"),
            $"---\nname: {name}\ndescription: {name} does a thing\n---\nbody of {name}\n");
    }

    private SkillDiscovery Discover() =>
        SkillCatalog.Discover(SkillSources.Resolve(Path.Combine(root, "ws"), null, null, null));

    private static SkillTool Tool(
        SkillDiscovery discovery,
        IReadOnlyList<string>? disabled = null,
        IReadOnlyList<string>? sets = null,
        bool mainRoot = true) =>
        new(() => new SkillSnapshot(
            discovery,
            SkillPreferences.Default with
            {
                Disabled = disabled ?? [],
                Sets = SkillSettings.NormalizeSets(sets),
            },
            mainRoot));

    private static ToolContext Root() => new("session", "/ws");

    private static ToolContext Agent(string name) => new("session", "/ws", AgentDepth: 1) { AgentName = name };

    private static async Task<ToolResult> CallAsync(SkillTool tool, string name, ToolContext context) =>
        await tool.InvokeAsync(new ToolCall("c1", SkillTool.Name, $$"""{"name":"{{name}}"}"""), context, CancellationToken.None);

    [Fact]
    public async Task A_root_session_reads_any_enabled_skill()
    {
        Skill("triage");

        var result = await CallAsync(Tool(Discover()), "triage", Root());

        Assert.False(result.IsError);
        Assert.Contains("body of triage", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refuses_by_role_with_the_names_that_are_available()
    {
        Skill("triage");
        Skill("audit");
        var discovery = Discover();
        var sets = new[]
        {
            SkillSettings.Entry(SkillSettings.RegularSet, ["triage"]),
            SkillSettings.Entry(SkillSettings.MainSet, ["triage", "audit"]),
        };

        var off = await CallAsync(
            Tool(discovery, disabled: ["triage"], sets: sets),
            "triage",
            Root());
        Assert.True(off.IsError);
        Assert.Contains("switched off", off.Content, StringComparison.Ordinal);
        Assert.Contains("Available here: audit", off.Content, StringComparison.Ordinal);

        // The snapshot is a regular root, whose set here is triage only: a main-agent skill is outside this conversation type.
        var wrongType = await CallAsync(Tool(discovery, sets: sets, mainRoot: false), "audit", Root());
        Assert.True(wrongType.IsError);
        Assert.Contains("not available in this conversation type", wrongType.Content, StringComparison.Ordinal);

        // A non-root caller is judged by its kind's set, which is empty for every kind but the Worker.
        var wrongKind = await CallAsync(Tool(discovery), "triage", Agent("Scout"));
        Assert.True(wrongKind.IsError);
        Assert.Contains("not available to this agent kind", wrongKind.Content, StringComparison.Ordinal);
        Assert.Contains("No skill is available here", wrongKind.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_names_the_skill_folder_so_its_bundled_files_are_reachable()
    {
        Skill("triage");

        var result = await CallAsync(Tool(Discover()), "triage", Root());

        var folder = Path.Combine(root, "ws", ".forge", "skills", "triage");
        Assert.False(result.IsError);
        Assert.Contains($"skill folder: {folder}", result.Footer ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_skill_whose_display_name_differs_from_its_folder_is_read_by_either_and_shown_with_its_id()
    {
        SkillIn("ops", "Incident triage");
        var discovery = Discover();
        var tool = Tool(discovery);

        var byId = await CallAsync(tool, "ops", Root());
        Assert.False(byId.IsError);
        Assert.Contains("body of Incident triage", byId.Content, StringComparison.Ordinal);
        Assert.Contains($"skill folder: {Path.Combine(root, "ws", ".forge", "skills", "ops")}", byId.Footer ?? string.Empty, StringComparison.Ordinal);

        // A display name that names exactly one skill still resolves: the id is the stable key, the name is convenience.
        var byName = await CallAsync(tool, "Incident triage", Root());
        Assert.False(byName.IsError);
        Assert.Contains("body of Incident triage", byName.Content, StringComparison.Ordinal);

        // The index carries the folder id beside a display name that differs, so the model can always address the skill.
        var index = OrchestrationPrompt.SkillIndex(
            new SkillSnapshot(discovery, SkillPreferences.Default, mainRoot: true).RootSkills);
        Assert.Contains(
            "- Incident triage [id: ops] — Incident triage does a thing",
            index,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_skills_sharing_a_display_name_load_and_are_read_by_id_only()
    {
        SkillIn("alpha", "Triage");
        SkillIn("beta", "Triage");
        var discovery = Discover();
        Assert.Equal(2, discovery.Skills.Count);
        Assert.Empty(discovery.Shadowed);

        var tool = Tool(discovery);
        var alpha = await CallAsync(tool, "alpha", Root());
        Assert.False(alpha.IsError);
        Assert.Contains(
            $"skill folder: {Path.Combine(root, "ws", ".forge", "skills", "alpha")}",
            alpha.Footer ?? string.Empty,
            StringComparison.Ordinal);
        var beta = await CallAsync(tool, "beta", Root());
        Assert.False(beta.IsError);
        Assert.Contains(
            $"skill folder: {Path.Combine(root, "ws", ".forge", "skills", "beta")}",
            beta.Footer ?? string.Empty,
            StringComparison.Ordinal);

        // One shared display name cannot pick a skill: the refusal names the ids that can.
        var shared = await CallAsync(tool, "Triage", Root());
        Assert.True(shared.IsError);
        Assert.Contains("belongs to 2 skills; call it by id: alpha, beta", shared.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_name_lists_what_this_caller_could_load()
    {
        Skill("triage");

        var result = await CallAsync(Tool(Discover()), "nope", Root());

        Assert.True(result.IsError);
        Assert.Contains("No skill named 'nope' is available", result.Content, StringComparison.Ordinal);
        Assert.Contains("Available here: triage", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_built_tool_answers_from_its_snapshot_and_not_from_the_disk()
    {
        Skill("triage");
        var discovery = Discover();
        var tool = Tool(discovery);

        // A file added after the host was built is not in the snapshot: the index the model holds cannot name it either.
        Skill("late-arrival");
        var refused = await CallAsync(tool, "late-arrival", Root());
        Assert.True(refused.IsError);
        Assert.Contains("No skill named 'late-arrival' is available", refused.Content, StringComparison.Ordinal);

        // A reload builds a new snapshot (and a new tool over it): the disk, read again, now names it.
        var current = new SkillSnapshot(
            SkillCatalog.Discover(SkillSources.Resolve(Path.Combine(root, "ws"), null, null, null)),
            SkillPreferences.Default,
            mainRoot: true);
        var reloaded = new SkillTool(() => current);
        var read = await CallAsync(reloaded, "late-arrival", Root());
        Assert.False(read.IsError);
        Assert.Contains("body of late-arrival", read.Content, StringComparison.Ordinal);
    }
}
