using System.Text.Json;
using Forge.Abstractions;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// <c>spec_get</c> as the model reads a spec without opening the whole file (forge-workspace "规格读取"): a code path answers
/// with the specs that own it, nearest first, each with its <c>## Rules</c>; by default a spec comes back as an outline, and
/// <c>section</c> returns one section's text.
/// </summary>
public sealed class SpecGetTests : IDisposable
{
    private const string AppBody =
        "# App\n\n## Rules\n\nNo UI in Core.\n\n## Design\n\n```md\n## not a heading\n```\n\n### Sub\n\nsub text\n\n## Tail\n\nend\n";

    private readonly string root = TempDirectories.Create("forge-spec-get-");
    private readonly ITool tool;

    public SpecGetTests()
    {
        Write("architecture.md", "id: arch\ntype: architecture-design\ntitle: Arch", "## Rules\n\nKeep modules apart.\n\n## Other\n\nx\n");
        Write("src/App/SPEC.md", "id: app\ntype: module-design\ntitle: App\nparent: arch", AppBody);
        Write("specs/plan.md", "id: plan\ntype: submodule-design\ntitle: Plan\nparent: app\npaths:\n  - src/App/Plan", "## Rules\n\nPlan rules.\n");
        Write("specs/notes.md", "id: notes\ntype: task-spec\ntitle: Notes", "## Rules\n\nOnly for specs/.\n");
        tool = new SpecTools(new SpecGraph(root)).Get;
    }

    public void Dispose() => TempDirectories.Delete(root);

    // forge-workspace/R7
    [Fact]
    public async Task A_path_answers_with_its_nearest_owner_and_the_rules_of_every_outer_owner()
    {
        using var nested = await CallAsync("""{"path":"src/App/Plan/Panel.cs"}""");
        var answer = nested.RootElement;
        Assert.Equal("plan", answer.GetProperty("id").GetString());
        Assert.Equal("Plan rules.", answer.GetProperty("rules").GetString());
        Assert.Equal(
            [("app", "No UI in Core."), ("arch", "Keep modules apart.")],
            answer.GetProperty("outer_owners").EnumerateArray()
                .Select(static owner => (owner.GetProperty("id").GetString(), owner.GetProperty("rules").GetString())));

        // Without a paths field a spec owns its own directory, by whole segments: src/Application is not under src/App.
        using var sibling = await CallAsync("""{"path":"src/Application/Main.cs"}""");
        Assert.Equal("arch", sibling.RootElement.GetProperty("id").GetString());
        Assert.False(sibling.RootElement.TryGetProperty("outer_owners", out _));
    }

    [Fact]
    public async Task The_outline_skips_fenced_headings_and_a_section_comes_back_with_its_subsections()
    {
        using var outline = await CallAsync("""{"id":"app"}""");
        Assert.Equal(
            ["## Rules (4 lines)", "## Design (10 lines)", "### Sub (4 lines)", "## Tail (3 lines)"],
            outline.RootElement.GetProperty("outline").EnumerateArray().Select(static line => line.GetString()));

        using var section = await CallAsync("""{"id":"app","section":"## design"}""");
        Assert.Equal(
            "## Design\n\n```md\n## not a heading\n```\n\n### Sub\n\nsub text",
            section.RootElement.GetProperty("section").GetString());
        Assert.False(section.RootElement.TryGetProperty("outline", out _));

        var missing = await tool.InvokeAsync(new ToolCall("call", "spec_get", """{"id":"app","section":"Nope"}"""), new ToolContext("s", root), CancellationToken.None);
        Assert.True(missing.IsError);
        Assert.Equal("Spec 'app' has no section 'Nope'. Its sections: Rules, Design, Sub, Tail.", missing.Content);
    }

    private async Task<JsonDocument> CallAsync(string arguments)
    {
        var result = await tool.InvokeAsync(new ToolCall("call", "spec_get", arguments), new ToolContext("s", root), CancellationToken.None);
        Assert.False(result.IsError, result.Content);
        return JsonDocument.Parse(result.Content);
    }

    private void Write(string relative, string frontmatter, string body)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"---\n{frontmatter}\n---\n{body}");
    }
}
