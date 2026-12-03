using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The spec graph never indexes the <c>.thinkrail</c> artifacts folder (forge-workspace "规格图"): agents write their
/// working files there, and one of them can be an excerpt of a real spec with its frontmatter still attached - a file
/// that declares an id the graph already knows, which is exactly the duplicate that breaks validation. The same excerpt
/// outside the folder is still indexed, so this suite cannot pass by scanning nothing, and the skip is fixed in the
/// scanner, so a caller that builds its own <see cref="SpecGraphOptions"/> cannot configure it away.
/// </summary>
public sealed class SpecGraphArtifactsTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-spec-artifacts-");

    public void Dispose() => TempDirectories.Delete(root);

    [Fact]
    public async Task A_spec_excerpt_under_thinkrail_is_not_indexed_and_cannot_duplicate_an_id()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/Foo/SPEC.md", "foo");
        Write(".thinkrail/context/spec-head.md", "foo");
        Write("src/Foo/.thinkrail/excerpt.md", "foo");

        var graph = new SpecGraph(root);

        // Both excerpts are skipped wherever the .thinkrail directory sits, so the real spec is the only node.
        var node = Assert.Single(await graph.ListAsync(ct));
        Assert.Equal("foo", node.Id);
        Assert.Equal("src/Foo/SPEC.md", node.Path);

        Assert.Empty((await graph.ValidateAsync(ct)).Issues);
    }

    [Fact]
    public async Task Custom_options_still_do_not_index_thinkrail()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/Foo/SPEC.md", "foo");
        Write(".thinkrail/context/spec-head.md", "foo");

        // The whole SkippedDirectories list is replaced, so the default list plays no part in this scan.
        var graph = new SpecGraph(root, new SpecGraphOptions { SkippedDirectories = [] });

        var node = Assert.Single(await graph.ListAsync(ct));
        Assert.Equal("src/Foo/SPEC.md", node.Path);

        Assert.Empty((await graph.ValidateAsync(ct)).Issues);
    }

    [Fact]
    public async Task The_same_excerpt_outside_thinkrail_is_still_a_duplicate_id()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/Foo/SPEC.md", "foo");
        Write("docs/spec-head.md", "foo");

        var graph = new SpecGraph(root);
        Assert.Equal(2, (await graph.ListAsync(ct)).Count);

        Assert.Equal(
            [("docs/spec-head.md", "Id 'foo' is declared by 2 files."), ("src/Foo/SPEC.md", "Id 'foo' is declared by 2 files.")],
            (await graph.ValidateAsync(ct)).Issues.Select(static issue => (issue.Path, issue.Message)));
    }

    private void Write(string relative, string id)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"""
            ---
            id: {id}
            type: module-design
            title: Foo
            ---

            # Body

            Excerpt text.
            """);
    }
}
