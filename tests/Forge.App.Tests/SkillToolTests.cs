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
