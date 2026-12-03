using Forge.App.Services;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Which watcher events refresh the file panel. Each one that gets through costs an index walk and two status reads, so a
/// filter that lets noise through brings back a refresh per build and per git command; one that drops too much leaves the
/// panel showing files that are gone.
/// </summary>
public sealed class WorkingTreeEventsTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-tree-events-");

    public void Dispose() => TempDirectories.Delete(root);

    [Fact]
    public void Ignored_folders_and_git_internals_do_not_refresh_but_listed_files_refs_and_the_index_do()
    {
        File.WriteAllText(Path.Combine(root, ".gitignore"), "bin/\nobj/\n");
        Directory.CreateDirectory(Path.Combine(root, "bin", "Debug"));
        Directory.CreateDirectory(Path.Combine(root, "src"));
        var events = new WorkingTreeEvents(root);

        Assert.False(events.Refreshes(Path.Combine("bin", "Debug", "app.dll")));
        Assert.False(events.Refreshes("obj/project.assets.json"));
        Assert.False(events.Refreshes(".git/objects/ab/cdef"));
        Assert.False(events.Refreshes(".git/index.lock"));
        Assert.False(events.Refreshes(".git"));

        Assert.True(events.Refreshes(Path.Combine("src", "Program.cs")));
        Assert.True(events.Refreshes(".git/index"));
        Assert.True(events.Refreshes(".git/HEAD"));
        Assert.True(events.Refreshes(".git/refs/heads/main"));
    }

    [Fact]
    public void An_edited_gitignore_changes_what_refreshes()
    {
        var rules = Path.Combine(root, ".gitignore");
        File.WriteAllText(rules, "bin/\n");
        var events = new WorkingTreeEvents(root);
        Assert.False(events.Refreshes("bin/app.dll"));

        File.WriteAllText(rules, "obj/\n");
        Assert.True(events.Refreshes(".gitignore"));

        Assert.True(events.Refreshes("bin/app.dll"));
        Assert.False(events.Refreshes("obj/app.dll"));
    }

    /// <summary>
    /// The file index is <c>git ls-files --cached --others --exclude-standard</c>: besides files appearing and going, an edited
    /// ignore file and a rewritten index (<c>git add -f</c>, <c>git rm --cached</c>) change what it lists with no event on the
    /// listed file itself.
    /// </summary>
    [Fact]
    public void Creates_deletes_renames_directories_the_ignore_rules_and_the_index_change_the_listing()
    {
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "a.cs"), "class A;");
        var events = new WorkingTreeEvents(root);

        Assert.False(events.ChangesTheListing(WatcherChangeTypes.Changed, "src/a.cs"));
        Assert.True(events.ChangesTheListing(WatcherChangeTypes.Changed, "src"));
        Assert.True(events.ChangesTheListing(WatcherChangeTypes.Created, "src/b.cs"));
        Assert.True(events.ChangesTheListing(WatcherChangeTypes.Deleted, "src/a.cs"));
        Assert.True(events.ChangesTheListing(WatcherChangeTypes.Renamed, "src/c.cs"));
        Assert.True(events.ChangesTheListing(WatcherChangeTypes.Changed, "src/.gitignore"));
        Assert.True(events.ChangesTheListing(WatcherChangeTypes.Changed, @".git\index"));
        Assert.False(events.ChangesTheListing(WatcherChangeTypes.Changed, ".git/HEAD"));
    }
}
