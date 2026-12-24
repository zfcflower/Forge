using Forge.Abstractions;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// <c>spec_graph</c>'s numeric bounds follow the one numeric rule: below the semantic floor (or not an integer) is a
/// malformed call, while above the ceiling is a budget that is clamped and reported.
/// </summary>
public sealed class SpecGraphToolTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-spec-graph-");
    private readonly ITool tool;

    public SpecGraphToolTests() => tool = new SpecTools(new SpecGraph(root)).Graph;

    public void Dispose() => TempDirectories.Delete(root);

    [Theory]
    [InlineData("""{"id":"absent","depth":0}""", "'depth' is 0; it must be at least 1")]
    [InlineData("""{"id":"absent","depth":-2}""", "'depth' is -2; it must be at least 1")]
    [InlineData("""{"id":"absent","depth":"2"}""", "cannot convert argument 'depth' from 'a string' to 'int?'")]
    [InlineData("""{"id":"absent","depth":2.5}""", "cannot convert argument 'depth' from 'a number' to 'int?'")]
    public async Task A_depth_under_the_floor_or_not_an_integer_is_an_argument_error(string arguments, string expected)
    {
        var result = await tool.InvokeAsync(
            new ToolCall("call", "spec_graph", arguments),
            new ToolContext("session", root),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            $"SpecGraphRequest: {expected}\nCorrect structure: {ToolStructures.Of("spec_graph")}",
            result.Content);
    }

    [Fact]
    public async Task A_graph_root_that_is_not_active_names_its_status()
    {
        File.WriteAllText(
            Path.Combine(root, "SPEC.md"),
            "---\nid: draft-doc\ntype: module-design\n---\n\n# Body\n");

        var result = await tool.InvokeAsync(
            new ToolCall("call", "spec_graph", """{"id":"draft-doc"}"""),
            new ToolContext("session", root),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            "Spec 'draft-doc' is draft, not active, so it is not in the spec graph; "
            + "set `status: active` in its frontmatter to include it.",
            result.Content);
    }

    [Fact]
    public async Task An_edge_outside_the_supported_set_is_rejected()
    {
        var result = await tool.InvokeAsync(
            new ToolCall("call", "spec_graph", """{"id":"absent","edge":"covers"}"""),
            new ToolContext("session", root),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            $"SpecGraphRequest: Unknown edge 'covers'\nCorrect structure: {ToolStructures.Of("spec_graph")}",
            result.Content);
    }
}
