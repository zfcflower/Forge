using Forge.IO;
using Forge.IO.Tools;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The spec scan walks with the product's one ignore rule - the workspace's own <c>.gitignore</c> plus the same
/// "ignored directories" preference the file and search tools take - so the graph and a <c>grep</c> never disagree about
/// what is part of the project. A working folder full of documents therefore stays out of the graph unless the repository
/// says otherwise: an excerpt in there can carry a real spec's frontmatter and declare an id the graph already knows.
/// </summary>
public sealed class SpecGraphScopeTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-spec-scope-");

    public void Dispose() => TempDirectories.Delete(root);

    private SpecGraph Graph(IReadOnlyList<string>? ignoredDirectories = null) =>
        new(root, new SpecGraphOptions
        {
            PathFilter = new SearchFilter(root, ignoredDirectories ?? ToolOptions.DefaultIgnoredDirectories),
        });

    [Fact]
    public async Task An_excerpt_in_a_gitignored_directory_is_not_indexed_and_cannot_duplicate_an_id()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/Foo/SPEC.md", "foo");
        Write("scratch/spec-head.md", "foo");
        Write("src/Foo/scratch/excerpt.md", "foo");
        File.WriteAllText(Path.Combine(root, ".gitignore"), "scratch/\n");

        // The rule applies wherever the directory sits, so the real spec is the only node.
        var node = Assert.Single(await Graph().ListAsync(ct));
        Assert.Equal("foo", node.Id);
        Assert.Equal("src/Foo/SPEC.md", node.Path);

        Assert.Empty((await Graph().ValidateAsync(ct)).Issues);
    }

    [Fact]
    public async Task A_directory_named_in_the_preference_is_skipped_without_gitignore_saying_so()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/Foo/SPEC.md", "foo");
        Write("output/spec-head.md", "foo");

        // The default names do not include "output": the workspace has two nodes until the preference says otherwise.
        Assert.Equal(2, (await Graph().ListAsync(ct)).Count);
        Assert.Single(await Graph(["output"]).ListAsync(ct));
    }

    [Fact]
    public async Task The_same_excerpt_outside_an_ignored_directory_is_still_a_duplicate_id()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/Foo/SPEC.md", "foo");
        Write("docs/spec-head.md", "foo");
        File.WriteAllText(Path.Combine(root, ".gitignore"), "scratch/\n");

        Assert.Equal(2, (await Graph().ListAsync(ct)).Count);

        Assert.Equal(
            [("docs/spec-head.md", "Id 'foo' is declared by 2 files."), ("src/Foo/SPEC.md", "Id 'foo' is declared by 2 files.")],
            (await Graph().ValidateAsync(ct)).Issues.Select(static issue => (issue.Path, issue.Message)));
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
