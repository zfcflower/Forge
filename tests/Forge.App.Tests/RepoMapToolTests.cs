using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// <c>repo_map</c>'s contract (forge-io 「工具面 · `repo_map` 在这十个之外」): one walk produces the directory skeleton with each
/// directory's own file count, the build entry points and the per-extension count; the ignore rule is the same one
/// <c>find</c> uses, so generated output is not part of the map; and every cut says how much it left out. A map that
/// silently drops a directory is worse than no map, because the model then believes the repository is smaller than it is.
/// </summary>
public sealed class RepoMapToolTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-repo-map-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private void Make(string relative, string content = "x")
    {
        var path = Path.Combine(workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private async Task<string[]> MapAsync(string? json = null)
    {
        var result = await new RepoMapTool().InvokeAsync(
            new ToolCall("call", "repo_map", json ?? "{}"),
            new ToolContext("session", workspace),
            CancellationToken.None);
        Assert.False(result.IsError, result.Content);
        return result.Content.Split('\n');
    }

    [Fact]
    public async Task The_skeleton_counts_the_files_of_each_directory_and_reports_the_build_entries()
    {
        Make("src/a.cs");
        Make("src/b.cs");
        Make("src/deep/c.cs");
        Make("Forge.slnx");
        Make("src/Forge.csproj");
        Make("web/package.json");

        var lines = await MapAsync();

        // The root line carries the files that sit directly in it, then every directory within the default depth with its
        // own count - not a recursive total, which could not tell a wide tree from a deep one.
        Assert.Equal(".  (1 file here; depth 2; .gitignore and build-output directories applied)", lines[0]);
        Assert.Contains("  src/  (3)", lines);
        Assert.Contains("    deep/  (1)", lines);
        Assert.Contains("  web/  (1)", lines);

        // Build entry points by name and by extension, each as the path a `read` can take.
        Assert.Contains("build entries:", lines);
        Assert.Contains("  Forge.slnx", lines);
        Assert.Contains("  src/Forge.csproj", lines);
        Assert.Contains("  web/package.json", lines);

        // The per-extension table is sorted by count, and the total closes the answer.
        Assert.Contains("files by extension:", lines);
        Assert.Contains("total: 6 files, 3 directories", lines);
    }

    [Fact]
    public async Task A_single_file_and_a_single_directory_are_counted_in_the_singular()
    {
        // "1 files" is the kind of noise that makes a longer answer harder to trust; both a count of one are read here.
        Make("src/a.cs");

        var lines = await MapAsync();

        Assert.Equal(".  (0 files here; depth 2; .gitignore and build-output directories applied)", lines[0]);
        Assert.Contains("  src/  (1)", lines);
        Assert.Contains("total: 1 file, 1 directory", lines);
    }

    [Fact]
    public async Task The_extension_table_counts_by_extension_and_orders_by_count()
    {
        // Two extensions of the same length, so the column padding is not what this test is about.
        Make("a.cs");
        Make("b.cs");
        Make("c.ts");

        var lines = await MapAsync();

        Assert.Equal(
            ["files by extension:", "  .cs  2", "  .ts  1"],
            lines.SkipWhile(line => line != "files by extension:").Take(3));
    }

    [Fact]
    public async Task Ignored_directories_are_not_part_of_the_map()
    {
        Make("src/a.cs");
        // `bin` is on the build-output name list and `gen/` is in .gitignore: neither is something the project owns, so
        // neither may appear as a directory of the skeleton nor count toward the statistics.
        Make("bin/out.dll");
        Make("gen/made.cs");
        Make(".gitignore", "gen/\n");

        var lines = await MapAsync();

        Assert.DoesNotContain(lines, line => line.Contains("bin/", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("gen/", StringComparison.Ordinal));
        Assert.Contains("total: 2 files, 1 directory", lines);
    }

    [Fact]
    public async Task Depth_above_the_ceiling_is_capped_and_the_answer_says_so()
    {
        Make("a/b/c/d/file.cs");

        var result = await new RepoMapTool().InvokeAsync(
            new ToolCall("call", "repo_map", """{"depth":9}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        // A budget is clamped and printed (ToolNumber), and the deepest level is the ceiling rather than the number asked for.
        Assert.Contains("[--- depth 9 requested · capped at 4 ---]", result.Content);
        Assert.Contains("a/", result.Content);
        Assert.Contains("c/", result.Content);
        Assert.Contains("d/", result.Content);
    }

    [Fact]
    public async Task A_directory_cut_by_the_cap_advises_a_narrower_path_not_a_larger_depth()
    {
        // More directories at this depth than a map names: every one of them is within the requested depth, so a larger
        // `depth` cannot bring any of them back - it only adds directories the same cap then drops, and a model told to
        // raise the number climbs to the identical cut. Narrowing the path is the only advice that recovers them.
        for (var index = 0; index < 320; index++)
        {
            Make($"d{index:D3}/f.txt");
        }

        var lines = await MapAsync("""{"depth":4}""");

        Assert.Contains("[--- 20 more directories this map does not name · narrow path instead ---]", lines);
        Assert.DoesNotContain(lines, line => line.Contains("raise depth", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Directories_below_the_requested_depth_advise_raising_it()
    {
        // The other cut: nothing was dropped by the cap, the depth itself is what hides `c/`, so raising it does help.
        Make("a/b/c/file.cs");

        var lines = await MapAsync();

        Assert.Contains("[--- 1 more directory below this depth · raise depth to see them ---]", lines);
        Assert.DoesNotContain(lines, line => line.Contains("narrow path", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_path_that_does_not_exist_is_an_error_naming_the_argument()
    {
        var result = await new RepoMapTool().InvokeAsync(
            new ToolCall("call", "repo_map", """{"path":"missing"}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("repo_map: 'missing' does not exist.", result.Content);
    }

    [Fact]
    public async Task A_file_argument_says_to_map_its_directory()
    {
        Make("src/a.cs");

        var result = await new RepoMapTool().InvokeAsync(
            new ToolCall("call", "repo_map", """{"path":"src/a.cs"}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("repo_map: 'src/a.cs' is a file; map the directory that holds it.", result.Content);
    }

    [Fact]
    public async Task A_directory_argument_is_mapped_as_the_root_of_its_own_map()
    {
        Make("src/a.cs");
        Make("src/deep/b.cs");
        Make("other/c.cs");

        var lines = await MapAsync("""{"path":"src"}""");

        // The start is the map's root line, so a map of `src` does not claim to be a map of the workspace, and its
        // directories are indented from the start rather than from the workspace root.
        Assert.Equal("src/  (1 file here; depth 2; .gitignore and build-output directories applied)", lines[0]);
        Assert.Contains("  deep/  (1)", lines);
        // Siblings are outside the requested start and are not walked at all.
        Assert.DoesNotContain(lines, line => line.Contains("other", StringComparison.Ordinal));
        Assert.Contains("total: 2 files, 1 directory", lines);
    }
}
