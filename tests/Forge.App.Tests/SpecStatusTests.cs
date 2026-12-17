using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A spec's lifecycle decides whether it is in force: only <c>status: active</c> appears in the graph, the ownership lookup
/// and validation, while a missing status counts as <c>draft</c> and an unrecognised value counts as <c>active</c>.
/// <c>spec_get</c> by id still reads a hidden spec, which is how a draft is reviewed and flipped.
/// </summary>
public sealed class SpecStatusTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-spec-status-");

    public void Dispose() => TempDirectories.Delete(root);

    private void Write(string relative, string id, string? status, string body = "# Body\n\nText.\n", string extra = "")
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var statusLine = status is null ? string.Empty : $"status: {status}\n";
        File.WriteAllText(path, $"---\nid: {id}\ntype: module-design\ntitle: {id}\n{statusLine}{extra}---\n\n{body}");
    }

    [Fact]
    public async Task A_missing_status_counts_as_draft_and_keeps_the_spec_out_of_the_graph()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/Draft/SPEC.md", "draft-doc", null);

        var graph = new SpecGraph(root);
        Assert.Empty(await graph.ListAsync(ct));

        var all = Assert.Single(await graph.ListAllAsync(ct));
        Assert.Equal(("draft-doc", SpecStatus.Draft), (all.Id, all.Status));

        // Readable by id so it can be reviewed and flipped to active.
        Assert.Equal(SpecStatus.Draft, (await graph.GetAsync("draft-doc", ct))!.Node.Status);
    }

    [Fact]
    public async Task Draft_and_deprecated_specs_are_hidden_from_ownership_and_the_graph_walk()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/App/SPEC.md", "app", "active", extra: "parent: gone\n");
        Write("src/App/Inner/SPEC.md", "inner", "deprecated", extra: "parent: app\n");
        Write("src/App/Other/SPEC.md", "other", "draft", extra: "parent: app\n");

        var graph = new SpecGraph(root);
        var owners = await graph.FindOwnersAsync("src/App/Inner/File.cs", ct);
        Assert.Equal(["app"], owners.Select(static owner => owner.Node.Id));

        var slice = await graph.GetGraphAsync("app", SpecGraphDirection.Subtree, 1, SpecEdgeKind.Parent, ct);
        Assert.Equal(["app"], slice!.Nodes.Select(static node => node.Node.Id));
        Assert.Null(await graph.GetGraphAsync("inner", ct: ct));
    }

    [Fact]
    public async Task A_spec_view_resolves_links_only_among_active_specs()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/App/SPEC.md", "app", "active", extra: "references: [ghost]\n");
        Write("src/Ghost/SPEC.md", "ghost", "draft", extra: "references: [app]\n");

        var view = (await new SpecGraph(root).GetAsync("app", ct))!;

        var forward = Assert.Single(view.ForwardLinks);
        Assert.Equal(("ghost", null), (forward.TargetId, forward.Target));
        Assert.Empty(view.ReverseLinks);
    }

    [Fact]
    public async Task An_unrecognised_status_counts_as_active()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/App/SPEC.md", "app", "in-review");

        var node = Assert.Single(await new SpecGraph(root).ListAsync(ct));
        Assert.Equal(SpecStatus.Active, node.Status);
    }

    [Fact]
    public async Task Validation_reports_only_active_specs()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/App/SPEC.md", "app", "active", extra: "parent: missing\n");
        Write("src/Other/SPEC.md", "other", "draft", extra: "parent: missing-too\n");

        var result = await new SpecGraph(root).ValidateAsync(ct);

        var issue = Assert.Single(result.Issues);
        Assert.Equal(("app", SpecIssueCode.DanglingParent), (issue.SpecId, issue.Code));
    }
}
