using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A blank optional string argument means "not given", so the schema's own default applies — the reading every tool here
/// promises and the one a model makes when it fills an unused optional field with <c>""</c> instead of omitting it. These
/// pin the sites that used to answer with an empty name instead: <c>todo_add</c> refused a blank <c>after</c> as an
/// unknown anchor, <c>todo_update</c> handed a blank <c>title</c> to the store, and <c>spec_graph</c> called a
/// blank <c>direction</c>/<c>edge</c> unknown.
/// </summary>
public sealed class BlankOptionalArgumentTests : IDisposable
{
    private const string Session = "session-blank-optionals";

    private readonly string root = TempDirectories.Create("forge-blank-optionals-");

    public void Dispose() => TempDirectories.Delete(root);

    private ToolContext Context => new(Session, root);

    private async Task<ToolResult> CallAsync(ITool tool, string arguments) =>
        await tool.InvokeAsync(new ToolCall("call", tool.Definition.Name, arguments), Context, CancellationToken.None);

    private static string IdOf(ToolResult added)
    {
        Assert.False(added.IsError, added.Content);
        var line = added.Content.Split('\n')[0];
        return line[(line.IndexOf(" — ", StringComparison.Ordinal) + 3)..];
    }

    [Fact]
    public async Task Todo_add_with_a_blank_afterId_appends_to_the_end_of_the_queue()
    {
        await using var store = new SqliteTodoStore(Path.Combine(root, "todos"));
        var add = new TodoAddTool(store);
        var list = new TodoListTool(store);

        var first = IdOf(await CallAsync(add, """{"title":"first"}"""));
        var second = IdOf(await CallAsync(add, """{"title":"second","after":""}"""));

        var listing = await CallAsync(list, """{}""");
        Assert.False(listing.IsError, listing.Content);
        Assert.Equal(
            [
                $"[ ] first — {first}",
                $"[ ] second — {second}",
                "note: nothing is in_progress — flip the step you're working on.",
            ],
            listing.Content.Split('\n'));
    }

    [Fact]
    public async Task Todo_update_with_a_blank_title_changes_the_other_fields_and_keeps_the_title()
    {
        await using var store = new SqliteTodoStore(Path.Combine(root, "todos"));
        var add = new TodoAddTool(store);
        var update = new TodoUpdateTool(store);
        var id = IdOf(await CallAsync(add, """{"title":"third"}"""));

        var updated = await CallAsync(update, $$"""{"id":"{{id}}","title":"","note":"changed"}""");

        Assert.False(updated.IsError, updated.Content);
        Assert.Equal($"Updated: [ ] third — {id}", updated.Content.Split('\n')[0]);
        var stored = Assert.Single(await store.ListAsync(Session, CancellationToken.None));
        Assert.Equal("third", stored.Title);
        Assert.Equal("changed", stored.Note);
    }

    [Fact]
    public async Task Spec_graph_with_a_blank_direction_walks_the_subtree()
    {
        var directory = WriteSpecs();
        var tool = new SpecTools(new SpecGraph(directory)).Graph;

        var blank = await CallAsync(tool, """{"id":"a","direction":""}""");
        var omitted = await CallAsync(tool, """{"id":"a"}""");

        Assert.False(blank.IsError, blank.Content);
        Assert.Equal(omitted.Content, blank.Content);
        Assert.Contains("\"direction\":\"subtree\"", blank.Content);
    }

    [Fact]
    public async Task Spec_graph_with_a_blank_edge_walks_depends_on()
    {
        var directory = WriteSpecs();
        var tool = new SpecTools(new SpecGraph(directory)).Graph;

        var blank = await CallAsync(tool, """{"id":"c","direction":"neighbors","edge":""}""");

        Assert.False(blank.IsError, blank.Content);
        Assert.Contains("\"kind\":\"depends-on\"", blank.Content);
    }

    /// <summary>Three specs on disk: <c>a</c> with child <c>b</c>, and <c>b</c> depending on <c>c</c>.</summary>
    private string WriteSpecs()
    {
        var directory = Path.Combine(root, "specs");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "a.md"), "---\nid: a\ntype: module-design\ntitle: A\nstatus: active\n---\n\n# A\n");
        File.WriteAllText(
            Path.Combine(directory, "b.md"),
            "---\nid: b\ntype: submodule-design\ntitle: B\nstatus: active\nparent: a\ndepends-on:\n  - c\n---\n\n# B\n");
        File.WriteAllText(Path.Combine(directory, "c.md"), "---\nid: c\ntype: module-design\ntitle: C\nstatus: active\n---\n\n# C\n");
        return directory;
    }
}
