using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The spec index decides "this file changed" by a fingerprint of its text when the entry is re-read (forge-workspace
/// "规格图"): the whole spec text is never kept for that comparison, because the workspace would then hold its entire spec
/// corpus a second time. Forcing the re-read keeps the test on that comparison instead of on the size and write-time
/// shortcut in front of it.
/// </summary>
public sealed class SpecGraphRefreshTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-spec-refresh-");

    public void Dispose() => TempDirectories.Delete(root);

    [Fact]
    public async Task The_fingerprint_decides_what_changed_when_size_and_write_time_cannot()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(root, "SPEC.md");
        await File.WriteAllTextAsync(path, Spec("alpha"), ct);

        var graph = new SpecGraph(root);
        var first = await graph.RefreshAsync(true, ct);
        Assert.Equal(1, first.SpecsIndexed);

        // Re-read byte for byte: the fingerprint matches, so the cached entry is kept and nothing counts as an update.
        var rewritten = await graph.RefreshAsync(true, ct);
        Assert.Equal(1, rewritten.SpecsIndexed);
        Assert.Equal(0, rewritten.Updated);
        Assert.Equal(0, rewritten.Added);

        // The same length as before: a size-only check cannot see the edit, the fingerprint must.
        await File.WriteAllTextAsync(path, Spec("alphb"), ct);
        var edited = await graph.RefreshAsync(true, ct);
        Assert.Equal(1, edited.SpecsIndexed);
        Assert.Equal(1, edited.Updated);
        Assert.Equal("alphb", (await graph.ListAsync(ct))[0].Title);
    }

    private static string Spec(string title) => $"""
        ---
        id: spec-refresh-doc
        type: module-design
        title: {title}
        status: active
        ---

        # Body

        Unchanged text.
        """;
}
