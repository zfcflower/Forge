using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The spec tree lists every spec of the workspace, not only the ones in force, and names the status of the ones that
/// are not active so a draft or deprecated spec stays findable and its state is visible in the row.
/// </summary>
public sealed class SpecTreePanelTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-spec-tree-panel-");

    public void Dispose() => TempDirectories.Delete(root);

    private void Write(string relative, string id, string? status, string extra = "")
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var statusLine = status is null ? string.Empty : $"status: {status}\n";
        File.WriteAllText(path, $"---\nid: {id}\ntype: module-design\ntitle: {id}\n{statusLine}{extra}---\n\n# Body\n\nText.\n");
    }

    [Fact]
    public async Task The_panel_lists_draft_and_deprecated_specs_beside_active_ones_with_their_status()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/App/SPEC.md", "app", "active");
        Write("src/App/Inner/SPEC.md", "inner", null, extra: "parent: app\n");
        Write("src/Old/SPEC.md", "old", "deprecated");

        var opened = new List<string>();
        using var panel = new SpecTreeViewModel(root => new SpecGraph(root), opened.Add);
        panel.Attach(new PanelContext("s1", root, root));
        await panel.RefreshAsync(ct);

        Assert.Equal(
            [("app", SpecStatus.Active, false, "active"), ("inner", SpecStatus.Draft, true, "draft"), ("old", SpecStatus.Deprecated, true, "deprecated")],
            panel.Rows.Select(static row => (row.Id, row.Status, row.ShowsStatus, row.StatusNote)));

        // A draft child still nests under its active parent.
        Assert.Equal(["app", "inner", "old"], panel.Rows.Select(static row => row.Id));
        Assert.Equal(1, panel.Rows[1].Depth);
        Assert.Equal(InspectorStrings.SpecCountText(3).Resolve(), panel.Summary);
    }

    [Fact]
    public async Task A_superseded_refresh_never_replaces_the_rows_of_a_newer_one()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("src/App/SPEC.md", "app", "active");

        // The graph factory is the one seam the panel's build crosses, so the older build is held there: gating it
        // makes the finish order (newer build first, older build last) deterministic instead of a race.
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = 0;
        using var panel = new SpecTreeViewModel(
            root =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    settled.TrySetResult();
                }

                if (Volatile.Read(ref hold) == 1 && Interlocked.Exchange(ref hold, 2) == 1)
                {
                    entered.TrySetResult();
                    if (!gate.Task.Wait(TimeSpan.FromSeconds(30), ct))
                    {
                        throw new TimeoutException("the held build was never released");
                    }
                }

                return new SpecGraph(root);
            },
            _ => { });

        panel.Attach(new PanelContext("s1", root, root));
        await panel.RefreshAsync(ct);
        await settled.Task.WaitAsync(ct);
        Assert.Equal(["app"], panel.Rows.Select(static row => row.Id));

        Volatile.Write(ref hold, 1);
        var stale = panel.RefreshAsync(ct);
        await entered.Task.WaitAsync(ct);

        Write("src/Beta/SPEC.md", "beta", "active");
        await panel.RefreshAsync(ct);
        Assert.Equal(["app", "beta"], panel.Rows.Select(static row => row.Id));

        File.Delete(Path.Combine(root, "src/Beta/SPEC.md"));
        gate.TrySetResult();
        await stale;

        // The superseded build saw only "app"; it must not overwrite the newer rows or their count.
        Assert.Equal(["app", "beta"], panel.Rows.Select(static row => row.Id));
        Assert.Equal(InspectorStrings.SpecCountText(2).Resolve(), panel.Summary);
    }
}
