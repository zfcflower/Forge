using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// <see cref="SpecGraphOptions.SkippedDirectories"/> is honoured at any depth, and it is what keeps a working folder full of
/// documents out of the graph: such a folder can hold an excerpt of a real spec with its frontmatter still attached, which
/// declares an id the graph already knows and breaks validation with a duplicate. The same excerpt outside the skipped
/// folder is still indexed, so this suite cannot pass by scanning nothing.
/// </summary>
public sealed class SpecGraphSkippedDirectoriesTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-spec-skipped-");

    public void Dispose() => TempDirectories.Delete(root);

    /// <summary>The graph a caller builds for a workspace whose working folder must stay out of it.</summary>
    private static SpecGraphOptions Skipping(params string[] directories) => new()
    {
        SkippedDirectories = [".git", "bin", "obj", .. directories],
    };

    [Fact]
    public async Task A_spec_excerpt_under_a_skipped_directory_is_not_indexed_and_cannot_duplicate_an_id()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/Foo/SPEC.md", "foo");
        Write("scratch/spec-head.md", "foo");
        Write("src/Foo/scratch/excerpt.md", "foo");

        var graph = new SpecGraph(root, Skipping("scratch"));

        // Both excerpts are skipped wherever the directory sits, so the real spec is the only node.
        var node = Assert.Single(await graph.ListAsync(ct));
        Assert.Equal("foo", node.Id);
        Assert.Equal("src/Foo/SPEC.md", node.Path);

        Assert.Empty((await graph.ValidateAsync(ct)).Issues);
    }

    /// <summary>
    /// The product's own artifacts folder is part of the scan scope the product decides: agents write deliverables and
    /// excerpts into <c>.forge/context/</c>, and one of them carrying an <c>id</c> frontmatter would become a second node.
    /// </summary>
    [Fact]
    public async Task The_default_options_skip_the_products_own_artifacts_folder()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/Foo/SPEC.md", "foo");
        Write(".forge/context/spec-head.md", "foo");

        var graph = new SpecGraph(root);

        var node = Assert.Single(await graph.ListAsync(ct));
        Assert.Equal("src/Foo/SPEC.md", node.Path);
        Assert.Empty((await graph.ValidateAsync(ct)).Issues);
    }

    [Fact]
    public async Task The_same_excerpt_outside_the_skipped_directory_is_still_a_duplicate_id()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/Foo/SPEC.md", "foo");
        Write("docs/spec-head.md", "foo");

        var graph = new SpecGraph(root, Skipping("scratch"));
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

            ## Rules

            - **R1** the fixture's one rule.
            """);
    }
}
