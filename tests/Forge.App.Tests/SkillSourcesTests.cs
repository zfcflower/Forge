using Forge.App.Services;
using Forge.App.Skills;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The skill sources and the one discovery pass: source priority, the copies a winner shadows, and how an added folder is
/// stored so a relative entry follows its worktree.
/// </summary>
public sealed class SkillSourcesTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-skill-sources-");

    public void Dispose() => TempDirectories.Delete(root);

    private string Skill(string relativeFolder, string name)
    {
        var folder = Path.Combine(root, relativeFolder, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "SKILL.md"),
            $"---\nname: {name}\ndescription: {name} does a thing\n---\nbody\n");
        return folder;
    }

    [Fact]
    public void Discovery_reports_shadowed_copies()
    {
        var workspace = Path.Combine(root, "ws");
        var user = Path.Combine(root, "user");
        Skill(Path.Combine("ws", ".forge", "skills"), "triage");
        var userCopy = Skill(Path.Combine("user", "skills"), "triage");

        var discovery = SkillCatalog.Discover(SkillSources.Resolve(workspace, user, null, null));

        var entry = Assert.Single(discovery.Skills);
        Assert.Equal(("triage", SkillScope.Project), (entry.Name, entry.Scope));
        var shadowed = Assert.Single(discovery.Shadowed);
        Assert.Equal("triage", shadowed.Name);
        Assert.Equal(Path.Combine(userCopy, "SKILL.md"), shadowed.Path);
        Assert.Equal(entry.Path, shadowed.WinnerPath);
    }

    [Fact]
    public void Two_folders_that_display_the_same_name_are_two_skills()
    {
        var workspace = Path.Combine(root, "ws");
        foreach (var folder in new[] { "alpha", "beta" })
        {
            var path = Path.Combine(workspace, ".forge", "skills", folder);
            Directory.CreateDirectory(path);
            File.WriteAllText(
                Path.Combine(path, "SKILL.md"),
                "---\nname: Triage\ndescription: Triage does a thing\n---\nbody\n");
        }

        var discovery = SkillCatalog.Discover(SkillSources.Resolve(workspace, null, null, null));

        // A skill is its folder: a reworded display name never makes one skill disappear under another, and the folder
        // name is the id both the index and the skill tool address it by.
        Assert.Equal(["Triage", "Triage"], discovery.Skills.Select(entry => entry.Name).ToArray());
        Assert.Equal(["alpha", "beta"], discovery.Skills.Select(entry => entry.Id).ToArray());
        Assert.Empty(discovery.Shadowed);
    }

    [Fact]
    public void A_relative_import_follows_the_workspace()
    {
        var workspace = Path.Combine(root, "ws-a");
        var otherWorkspace = Path.Combine(root, "ws-b");
        var added = Skill(Path.Combine("ws-a", "vendor"), "reviewer");
        var stored = SkillSources.StorePath(added, workspace);
        Assert.Equal("vendor/reviewer", stored);

        var here = SkillCatalog.Discover(SkillSources.Resolve(workspace, null, null, [stored]));
        var entry = Assert.Single(here.Skills);
        Assert.Equal(("reviewer", SkillScope.Imported), (entry.Name, entry.Scope));

        // The same entry in a workspace that does not contain the folder is simply absent: it is workspace-level, so it is not
        // reported as a broken path.
        var elsewhere = SkillSources.Imports([stored], otherWorkspace);
        var import = Assert.Single(elsewhere);
        Assert.True(import.IsRelative);
        Assert.True(import.IsUnavailable);
        Assert.Empty(SkillCatalog.Discover(SkillSources.Resolve(otherWorkspace, null, null, [stored])).Skills);
    }

    [Fact]
    public void An_absolute_import_is_stored_whole_and_reported_when_it_is_gone()
    {
        var workspace = Path.Combine(root, "ws");
        var outside = Skill(Path.Combine("outside"), "audit");
        var stored = SkillSources.StorePath(outside, workspace);
        Assert.Equal(outside.Replace('\\', '/'), stored);

        var import = Assert.Single(SkillSources.Imports([stored], workspace));
        Assert.False(import.IsRelative);
        Assert.True(import.Exists);

        var gone = Assert.Single(SkillSources.Imports([Path.Combine(root, "missing")], workspace));
        Assert.True(gone.IsMissing);
        Assert.False(gone.IsUnavailable);
    }
}
