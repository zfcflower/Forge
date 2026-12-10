using Forge.Abstractions;
using Forge.IO;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// `~` is the user's home directory in every file tool: one expansion, then the ordinary workspace rules (reads open, writes
/// outside ask, an unsupported form is the tool's own error rather than a card). See forge-io/R3 and forge-io/R7.
/// </summary>
public sealed class HomePathTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-home-");
    private readonly string workspace;

    public HomePathTests()
    {
        workspace = Path.Combine(root, "ws");
        Directory.CreateDirectory(workspace);
    }

    public void Dispose() => TempDirectories.Delete(root);

    private static string Home
    {
        get
        {
            if (HomePath.Directory is { } home)
            {
                return home;
            }

            Assert.Skip("this host cannot name a home directory");
            throw new InvalidOperationException("unreachable");
        }
    }

    // forge-io/R3
    [Fact]
    public void A_home_path_resolves_under_the_home_directory()
    {
        // The home itself may sit below a link (macOS' /var, /home -> /var/home on some systems); the tools resolve links, so
        // the expectation is the resolved spelling, not the one GetFolderPath returned.
        Assert.Equal(WorkspacePath.ResolveRealPath(Home), WorkspacePath.Resolve(workspace, "~", rootIsReal: false, allowOutside: true));
        Assert.Equal(
            WorkspacePath.ResolveRealPath(Path.Combine(Home, "notes.txt")),
            WorkspacePath.Resolve(workspace, "~/notes.txt", rootIsReal: false, allowOutside: true));
        Assert.Equal(
            WorkspacePath.ResolveRealPath(Path.Combine(Home, "notes.txt")),
            WorkspacePath.ResolveReadable(workspace, "~/notes.txt"));
    }

    // forge-io/R3
    [Fact]
    public void A_home_path_outside_the_workspace_asks_once()
    {
        var write = new WriteTool();
        Assert.Equal(
            ToolCallScope.OutsideWorkspace,
            write.ScopeOf(new ToolCall("call", "write", """{"path":"~/notes.txt","content":"x"}"""), workspace));

        // A glob is judged on its literal prefix, which is `~` as well.
        var delete = new DeleteTool();
        Assert.Equal(
            ToolCallScope.OutsideWorkspace,
            delete.ScopeOf(new ToolCall("call", "delete", """{"path":"~/notes/*.md"}"""), workspace));
    }

    // forge-io/R3
    [Fact]
    public void A_redundant_separator_is_folded_but_a_rooted_remainder_is_refused()
    {
        Assert.Equal(
            WorkspacePath.ResolveRealPath(Path.Combine(Home, "x")),
            WorkspacePath.Resolve(workspace, "~//x", rootIsReal: false, allowOutside: true));

        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<WorkspacePathException>(() => WorkspacePath.Resolve(workspace, "~/C:/x", rootIsReal: false, allowOutside: true));
            Assert.Throws<WorkspacePathException>(() => WorkspacePath.Resolve(workspace, @"~/\\server\share\x", rootIsReal: false, allowOutside: true));
        }
    }

    // forge-io/R3
    [Fact]
    public void The_scope_scan_and_grants_use_the_expanded_home_path()
    {
        Assert.True(ToolScopes.NamesOutside("~/notes.txt", workspace));

        // A directory grant must store the real path: the next call spells it the same way, and the grant is compared as a path.
        Assert.Equal(
            Path.GetFullPath(Path.Combine(Home, "notes.txt")),
            Assert.Single(ToolScopes.OutsidePaths("""{"target":"~/notes.txt"}""", workspace)));
    }

    // forge-io/R3 — a form the tools refuse must not put a card in front of a call that cannot run.
    [Fact]
    public async Task An_unsupported_home_form_is_the_tools_error_not_a_card()
    {
        var write = new WriteTool();
        var call = new ToolCall("call", "write", """{"path":"~someone/x","content":"x"}""");
        Assert.Equal(ToolCallScope.InsideWorkspace, write.ScopeOf(call, workspace));

        var result = await write.InvokeAsync(call, new ToolContext("session", workspace), TestContext.Current.CancellationToken);
        Assert.True(result.IsError);
        Assert.Contains("not supported", result.Content, StringComparison.Ordinal);
    }

    // forge-io/R7 — asserted on ResolveEntry rather than by running delete: if the guard regressed, the test would otherwise
    // recurse into the developer's real home directory.
    [Fact]
    public void The_home_directory_itself_cannot_be_a_move_or_delete_target()
    {
        Assert.Throws<ToolArgumentException>(() => FileOps.ResolveEntry(workspace, "~", allowOutside: true));
        Assert.Throws<ToolArgumentException>(() => FileOps.ResolveEntry(workspace, Home, allowOutside: true));

        // A path below it is not the directory itself: only the home root is guarded.
        Assert.Equal(
            WorkspacePath.ResolveRealPath(Path.Combine(Home, "notes.txt")),
            FileOps.ResolveEntry(workspace, "~/notes.txt", allowOutside: true));
    }
}
