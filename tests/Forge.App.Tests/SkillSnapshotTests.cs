using Forge.App.Agents;
using Forge.App.Preferences;
using Forge.App.Services;
using Forge.App.Skills;
using Forge.Core.Prompts;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The host's skill snapshot: the two root sets, the per-kind sets and their defaults, the decoration it puts on a kind's
/// definition, and the one invariant that keeps a default from being dead for every user.
/// </summary>
public sealed class SkillSnapshotTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-skill-snapshot-");

    public void Dispose() => TempDirectories.Delete(root);

    private void Skill(string name, bool workflow = false)
    {
        var folder = Path.Combine(root, "ws", ".forge", "skills", name);
        Directory.CreateDirectory(folder);
        var flag = workflow ? "workflow: true\n" : string.Empty;
        File.WriteAllText(
            Path.Combine(folder, "SKILL.md"),
            $"---\nname: {name}\n{flag}description: {name} does a thing\n---\nbody\n");
    }

    private void SkillIn(string folder, string name)
    {
        var path = Path.Combine(root, "ws", ".forge", "skills", folder);
        Directory.CreateDirectory(path);
        File.WriteAllText(
            Path.Combine(path, "SKILL.md"),
            $"---\nname: {name}\ndescription: {name} does a thing\n---\nbody\n");
    }

    private SkillSnapshot Snapshot(IReadOnlyList<string>? sets = null, bool mainRoot = true)
    {
        var workspace = Path.Combine(root, "ws");
        var discovery = SkillCatalog.Discover(SkillSources.Resolve(workspace, null, null, null));
        return new SkillSnapshot(
            discovery,
            SkillPreferences.Default with { Sets = SkillSettings.NormalizeSets(sets) },
            mainRoot);
    }

    [Fact]
    public void Root_sets_are_independent()
    {
        Skill("shared");
        Skill("project-only");
        var sets = new[]
        {
            SkillSettings.Entry(SkillSettings.RegularSet, ["shared"]),
            SkillSettings.Entry(SkillSettings.MainSet, ["shared", "project-only"]),
        };

        var regular = Snapshot(sets, mainRoot: false);
        var main = Snapshot(sets, mainRoot: true);

        Assert.Equal(["shared"], regular.RootSkills.Select(skill => skill.Name));
        Assert.Equal(["project-only", "shared"], main.RootSkills.Select(skill => skill.Name));

        // An absent root entry means every enabled skill, which is the default both roots start from.
        var untouched = Snapshot();
        Assert.Equal(["project-only", "shared"], untouched.RootSkills.Select(skill => skill.Name));
    }

    [Fact]
    public void A_kind_uses_its_own_set_and_falls_back_to_the_code_default()
    {
        Skill("codemode");
        Skill("csharp-file-apps");
        Skill("triage");
        var sets = new[] { SkillSettings.Entry("Scout", ["triage"]) };

        var snapshot = Snapshot(sets);

        Assert.Equal(["triage"], snapshot.OfKind("Scout").Select(skill => skill.Name));
        // No entry: the Worker default (its two product skills), not the root set and not "everything".
        Assert.Equal(["codemode", "csharp-file-apps"], snapshot.OfKind("Worker").Select(skill => skill.Name));
        Assert.Empty(snapshot.OfKind("Plan"));
    }

    [Fact]
    public void Worker_gets_skill_and_index_but_no_routing_block()
    {
        Skill("codemode");
        Skill("csharp-file-apps");
        var snapshot = Snapshot();

        var worker = snapshot.Decorate(BuiltInAgents.Worker);

        Assert.Contains("skill", worker.Permissions!.AllowList!);
        Assert.Contains("- codemode — ", worker.Prompt, StringComparison.Ordinal);
        Assert.Contains("- csharp-file-apps — ", worker.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("workflow-routing", worker.Prompt, StringComparison.Ordinal);
        Assert.Same(BuiltInAgents.Scout, snapshot.Decorate(BuiltInAgents.Scout));
        Assert.Equal(BuiltInAgents.Scout, snapshot.Decorate(BuiltInAgents.Scout));

        // "Worker|" is the explicit "no skills at all": the definition comes back unchanged.
        var none = Snapshot([SkillSettings.Entry("Worker", [])]);
        Assert.Same(BuiltInAgents.Worker, none.Decorate(BuiltInAgents.Worker));
    }

    [Fact]
    public void A_kind_index_is_a_self_contained_skills_block()
    {
        Skill("codemode");
        var snapshot = Snapshot([SkillSettings.Entry("Worker", ["codemode"])]);

        var prompt = snapshot.Decorate(BuiltInAgents.Worker).Prompt;

        Assert.Contains("<skills>", prompt, StringComparison.Ordinal);
        Assert.Contains("</skills>", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("choosing-a-workflow", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_index_a_decoration_appends_is_the_breakdown_the_window_lists()
    {
        // The resource window heads a row with this breakdown and sizes its parts; if it were assembled a second time the
        // window could describe an index the agent does not carry.
        Skill("codemode");
        var snapshot = Snapshot([SkillSettings.Entry("Worker", ["codemode"])]);

        var decorated = snapshot.Decorate(BuiltInAgents.Worker, out var index);

        Assert.Equal(BuiltInAgents.Worker.Prompt + "\n\n" + index.Text, decorated.Prompt);
        Assert.Equal(index.Text, OrchestrationPrompt.SkillIndex(snapshot.OfKind("Worker")));
        Assert.Equal("codemode", Assert.Single(index.Skills).Name);
        Assert.StartsWith("<skills>", index.Text, StringComparison.Ordinal);
        Assert.EndsWith("</skills>", index.Text, StringComparison.Ordinal);

        // Empty set: no index row, and the definition is the one it always was.
        var none = Snapshot([SkillSettings.Entry("Worker", [])]);
        Assert.Same(BuiltInAgents.Worker, none.Decorate(BuiltInAgents.Worker, out var empty));
        Assert.Same(OrchestrationBreakdown.Empty, empty);
    }

    [Fact]
    public void A_collection_set_and_the_switch_match_a_skill_by_its_folder_or_its_display_name()
    {
        SkillIn("ops", "Incident triage");

        // The folder id is the key a set or the switch writes; an older row that saved the display name still holds.
        var byId = Snapshot([SkillSettings.Entry("Worker", ["ops"])]);
        Assert.Equal(["Incident triage"], byId.OfKind("Worker").Select(skill => skill.Name).ToArray());
        var byName = Snapshot([SkillSettings.Entry("Worker", ["Incident triage"])]);
        Assert.Equal(["Incident triage"], byName.OfKind("Worker").Select(skill => skill.Name).ToArray());

        var off = new SkillSnapshot(
            SkillCatalog.Discover(SkillSources.Resolve(Path.Combine(root, "ws"), null, null, null)),
            SkillPreferences.Default with { Disabled = ["ops"] },
            mainRoot: true);
        Assert.Empty(off.RootSkills);
    }

    [Fact]
    public void A_name_holding_a_table_separator_round_trips_and_can_be_reset()
    {
        // A skill or kind name is free text: the two characters the table uses must not split it, and the writers that drop a
        // row have to decode the key the same way the readers do.
        const string skill = "a|b,c";
        const string kind = "Weird|Kind,Type";
        var preferences = new AppPreferences();
        preferences.SetSkillSet(kind, [skill]);

        Assert.Equal([skill], SkillSettings.SetEntries(preferences.SkillSets, kind));
        Assert.Empty(SkillSettings.SetEntries(preferences.SkillSets, "Weird") ?? []);

        preferences.ResetSkillSet(kind);
        Assert.Empty(preferences.SkillSets);
    }

    [Fact]
    public void Agent_skill_defaults_name_only_product_skills()
    {
        Assert.All(AgentSkillPlan.Worker, name => Assert.True(AgentSkillPlan.IsProductSkill(name), "not a product skill: " + name));
        Assert.Empty(AgentSkillPlan.Default("Scout"));
        Assert.Empty(AgentSkillPlan.Default("a-kind-that-does-not-exist"));
    }
}
