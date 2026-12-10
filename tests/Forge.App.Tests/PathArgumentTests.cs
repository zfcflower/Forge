using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The <c>path</c> argument the three walking tools share: absent and blank both mean the workspace root, which is what
/// their schemas promise ("default the root") and what <c>shell</c> already does for <c>workdir</c>. A model that fills an
/// unused optional string with <c>""</c> gets the root answer instead of the argument guard's message, one call site per
/// tool pinned because each reads the argument itself.
/// </summary>
public sealed class PathArgumentTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-path-argument-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private void Make(string relative, string content = "x")
    {
        var path = Path.Combine(workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private async Task<string> RunAsync(ITool tool, params (string Name, object Value)[] arguments)
    {
        var json = JsonSerializer.Serialize(arguments.ToDictionary(argument => argument.Name, argument => argument.Value));
        var result = await tool.InvokeAsync(
            new ToolCall("call", tool.Definition.Name, json),
            new ToolContext("session", workspace),
            CancellationToken.None);
        Assert.False(result.IsError, result.Content);
        return result.Content;
    }

    // forge-io/R4
    [Fact]
    public async Task A_blank_path_makes_grep_search_the_workspace_root()
    {
        Make("src/App.cs", "needle\n");

        Assert.Equal(
            "src/App.cs:1:needle",
            await RunAsync(new GrepTool(new ToolOptions { RipgrepPath = null }), ("pattern", "needle"), ("path", "")));
    }

    // forge-io/R4
    [Fact]
    public async Task A_blank_path_makes_find_walk_the_workspace_root()
    {
        Make("src/App.cs");

        Assert.Equal("src/App.cs", await RunAsync(new FindTool(), ("glob", "*.cs"), ("path", "   ")));
    }

    // forge-io/R4
    [Fact]
    public async Task A_blank_path_makes_ls_list_the_workspace_root()
    {
        Make("src/App.cs");

        Assert.Equal("d src/", await RunAsync(new ListTool(), ("path", "")));
    }

    [Fact]
    public async Task A_depth_above_the_ceiling_is_capped_and_ls_reports_the_depth_it_used()
    {
        Make("src/App.cs");

        // The tree may be deeper than one level and the listing cannot say so: the last line carries the ceiling instead.
        Assert.Equal(
            ["d src/", "f src/App.cs", "depth 8 requested, capped at 5"],
            (await RunAsync(new ListTool(), ("depth", 8))).Split('\n'));
    }
}
