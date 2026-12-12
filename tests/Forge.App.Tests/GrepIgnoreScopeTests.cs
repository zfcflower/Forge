using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// One rule for all three walking tools: the ignore rules and the build-output directory list apply to everything below
/// the path a caller named, never to that path itself — so a search of <c>src</c> prunes <c>src/**/obj</c> while naming
/// <c>obj</c> still searches it. <c>grep</c>, <c>find</c> and <c>ls</c> are pinned against each other here because the same
/// directory must not answer differently per tool.
/// </summary>
public sealed class GrepIgnoreScopeTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-grep-scope-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private void Make(string relative, string content = "x")
    {
        var path = Path.Combine(workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private async Task<ToolResult> RunAsync(ITool tool, params (string Name, object Value)[] arguments)
    {
        var json = JsonSerializer.Serialize(arguments.ToDictionary(argument => argument.Name, argument => argument.Value));
        return await tool.InvokeAsync(new ToolCall("call", tool.Definition.Name, json), new ToolContext("session", workspace), CancellationToken.None);
    }

    private void MakeIgnoredSecret()
    {
        Make(".gitignore", "secret/\n");
        Make("secret/needle.txt", "needle\n");
    }

    [Fact]
    public async Task A_root_search_is_pruned_and_the_same_directory_named_in_full_is_searched()
    {
        MakeIgnoredSecret();
        var options = new ToolOptions { RipgrepPath = null };

        var root = await RunAsync(new GrepTool(options), ("pattern", "needle"));
        Assert.Equal(["no matches", "scanned 1 file(s)"], root.Content.Split('\n'));

        var namedWithDot = await RunAsync(new GrepTool(options), ("pattern", "needle"), ("path", "."));
        Assert.Equal(root.Content, namedWithDot.Content);

        var named = await RunAsync(new GrepTool(options), ("pattern", "needle"), ("path", "secret"));
        Assert.False(named.IsError, named.Content);
        Assert.Equal(["secret/needle.txt:1:needle"], named.Content.Split('\n'));
    }

    [Fact]
    public async Task Find_list_and_grep_report_the_same_entries_for_an_explicitly_named_directory()
    {
        MakeIgnoredSecret();

        var found = await RunAsync(new FindTool(), ("glob", "*"), ("path", "secret"));
        Assert.Equal(["secret/needle.txt"], found.Content.Split('\n'));

        var listed = await RunAsync(new ListTool(), ("path", "secret"));
        Assert.Equal(["f secret/needle.txt"], listed.Content.Split('\n'));

        var grepped = await RunAsync(new GrepTool(new ToolOptions { RipgrepPath = null }), ("pattern", "needle"), ("path", "secret"));
        Assert.Equal(["secret/needle.txt:1:needle"], grepped.Content.Split('\n'));
    }

    [Fact]
    public async Task A_search_below_a_named_directory_prunes_build_output_and_naming_it_searches_it()
    {
        Make("src/keep.cs", "x\n");
        Make("src/obj/gen.cs", "needle\n");
        var options = new ToolOptions { RipgrepPath = null };

        var below = await RunAsync(new GrepTool(options), ("pattern", "needle"), ("path", "src"));
        Assert.Equal(["no matches", "scanned 1 file(s)"], below.Content.Split('\n'));

        var named = await RunAsync(new GrepTool(options), ("pattern", "needle"), ("path", "src/obj"));
        Assert.Equal(["src/obj/gen.cs:1:needle"], named.Content.Split('\n'));

        var found = await RunAsync(new FindTool(), ("glob", "*.cs"), ("path", "src"));
        Assert.Equal(["src/keep.cs"], found.Content.Split('\n'));
    }

    [Fact]
    public async Task A_directory_the_preference_names_is_pruned_at_any_depth_and_an_empty_list_keeps_everything()
    {
        Make("src/keep.cs", "x\n");
        Make("src/generated/gen.cs", "needle\n");

        var pruned = await RunAsync(
            new GrepTool(new ToolOptions { RipgrepPath = null, IgnoredDirectories = ["generated"] }),
            ("pattern", "needle"),
            ("path", "src"));
        Assert.Equal(["no matches", "scanned 1 file(s)"], pruned.Content.Split('\n'));

        var everything = await RunAsync(
            new GrepTool(new ToolOptions { RipgrepPath = null, IgnoredDirectories = [] }),
            ("pattern", "needle"),
            ("path", "src"));
        Assert.Equal(["src/generated/gen.cs:1:needle"], everything.Content.Split('\n'));
    }

    [Fact]
    public async Task Ignore_rules_reach_below_a_named_directory_but_not_the_path_named_in_full()
    {
        Make(".gitignore", "src/secret/\n");
        Make("src/keep.cs", "x\n");
        Make("src/secret/needle.txt", "needle\n");

        var below = await RunAsync(new GrepTool(new ToolOptions { RipgrepPath = null }), ("pattern", "needle"), ("path", "src"));
        Assert.Equal(["no matches", "scanned 1 file(s)"], below.Content.Split('\n'));

        var named = await RunAsync(
            new GrepTool(new ToolOptions { RipgrepPath = null }),
            ("pattern", "needle"),
            ("path", "src/secret"));
        Assert.Equal(["src/secret/needle.txt:1:needle"], named.Content.Split('\n'));
    }

    [Fact]
    public async Task An_ignored_directory_is_still_skipped_below_the_root_by_every_walking_tool()
    {
        MakeIgnoredSecret();

        Assert.Equal(["no entry matched '*.txt' (walked 1 entries)"], (await RunAsync(new FindTool(), ("glob", "*.txt"))).Content.Split('\n'));
        var listed = await RunAsync(new ListTool());
        Assert.DoesNotContain(listed.Content.Split('\n'), line => line.StartsWith("f secret/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Naming_forge_context_or_its_subfolder_searches_it_while_root_search_skips_it()
    {
        Make(".forge/context/.gitignore", "*\n");
        Make(".forge/context/reports/note.md", "needle\n");
        var defaultOptions = new ToolOptions { RipgrepPath = null };
        var noIgnoredDirs = new ToolOptions { RipgrepPath = null, IgnoredDirectories = [] };

        var rootDefault = await RunAsync(new GrepTool(defaultOptions), ("pattern", "needle"));
        Assert.Equal(["no matches", "scanned 0 files: the path is empty or excluded by .gitignore — verify with ls"], rootDefault.Content.Split('\n'));

        var rootNoDirs = await RunAsync(new GrepTool(noIgnoredDirs), ("pattern", "needle"));
        Assert.Equal(["no matches", "scanned 0 files: the path is empty or excluded by .gitignore — verify with ls"], rootNoDirs.Content.Split('\n'));

        var contextDefault = await RunAsync(new GrepTool(defaultOptions), ("pattern", "needle"), ("path", ".forge/context"));
        Assert.Equal([".forge/context/reports/note.md:1:needle"], contextDefault.Content.Split('\n'));

        var reportsDefault = await RunAsync(new GrepTool(defaultOptions), ("pattern", "needle"), ("path", ".forge/context/reports"));
        Assert.Equal([".forge/context/reports/note.md:1:needle"], reportsDefault.Content.Split('\n'));

        var reportsNoDirs = await RunAsync(new GrepTool(noIgnoredDirs), ("pattern", "needle"), ("path", ".forge/context/reports"));
        Assert.Equal([".forge/context/reports/note.md:1:needle"], reportsNoDirs.Content.Split('\n'));

        var found = await RunAsync(new FindTool(), ("glob", "*.md"), ("path", ".forge/context"));
        Assert.Equal([".forge/context/reports/note.md"], found.Content.Split('\n'));
    }

    [Fact]
    public async Task A_directory_with_negated_gitignore_entries_still_excludes_unnegated_siblings()
    {
        Make("bundle/.gitignore", "*\n!keep.txt\n");
        Make("bundle/keep.txt", "needle\n");
        Make("bundle/drop.txt", "needle\n");

        var grepped = await RunAsync(new GrepTool(new ToolOptions { RipgrepPath = null }), ("pattern", "needle"), ("path", "bundle"));
        Assert.Equal(["bundle/keep.txt:1:needle"], grepped.Content.Split('\n'));

        var found = await RunAsync(new FindTool(), ("glob", "*.txt"), ("path", "bundle"));
        Assert.Equal(["bundle/keep.txt"], found.Content.Split('\n'));
    }

    [Fact]
    public async Task Unrelated_negation_and_double_star_wildcards_do_not_hide_explicitly_searched_directories()
    {
        Make(".gitignore", "artifacts/**\n!/docs/keep.md\n*.tmp\n");
        Make("artifacts/sub/keep.txt", "needle\n");
        Make("artifacts/sub/ignored.tmp", "needle\n");
        Make("deep/.gitignore", "**/*\n");
        Make("deep/file.txt", "needle\n");
        Make("nested/dir/.gitignore", "logs/**/*\n");
        Make("nested/dir/logs/app.txt", "needle\n");
        var options = new ToolOptions { RipgrepPath = null };

        var artifacts = await RunAsync(new GrepTool(options), ("pattern", "needle"), ("path", "artifacts"));
        Assert.Equal(["artifacts/sub/keep.txt:1:needle"], artifacts.Content.Split('\n'));

        var deep = await RunAsync(new FindTool(), ("glob", "*.txt"), ("path", "deep"));
        Assert.Equal(["deep/file.txt"], deep.Content.Split('\n'));

        var logs = await RunAsync(new GrepTool(options), ("pattern", "needle"), ("path", "nested/dir/logs"));
        Assert.Equal(["nested/dir/logs/app.txt:1:needle"], logs.Content.Split('\n'));
    }

    [Fact]
    public async Task Searching_an_ignored_directory_still_prunes_build_output_and_nested_gitignore_rules_below_it()
    {
        Make(".forge/context/.gitignore", "*\n!/README.md\n");
        Make(".forge/context/reports/note.md", "needle\n");
        Make(".forge/context/reports/sub/.gitignore", "*.bak\n");
        Make(".forge/context/reports/sub/old.bak", "needle\n");
        Make(".forge/context/reports/obj/gen.cs", "needle\n");
        Make("src/obj/keep.cs", "needle\n");
        Make("src/obj/nested/obj/skip.cs", "needle\n");
        var options = new ToolOptions { RipgrepPath = null };

        var context = await RunAsync(new GrepTool(options), ("pattern", "needle"), ("path", ".forge/context/reports"));
        Assert.Equal([".forge/context/reports/note.md:1:needle"], context.Content.Split('\n'));

        var obj = await RunAsync(new FindTool(), ("glob", "*.cs"), ("path", "src/obj"));
        Assert.Equal(["src/obj/keep.cs"], obj.Content.Split('\n'));
    }
    [Fact]
    public async Task Ls_lists_an_ignored_directory_and_marks_it_as_ignored()
    {
        // One write per path: rewriting a file a walker just read trips the sharing violation a concurrent indexer or
        // scanner causes on Windows, and that is not what this case is about.
        Make(".gitignore", "secret/\n*.log\n");
        Make("secret/needle.txt", "needle\n");
        Make("keep.txt");
        Make("src/app.log", "log");

        // One level answers "what is here": the ignored directory and the ignored file are both part of that, and the last
        // line names them.
        Assert.Equal(
            ["f .gitignore", "f keep.txt", "d secret/", "d src/", "[--- 1 ignored entry: secret/ ---]"],
            (await RunAsync(new ListTool(), ("path", "."))).Content.Split((char)10));

        // Descending is `find`'s job: it walks into the named directory, prunes what the ignore rules hide below it, and
        // shows it again when `includeIgnored` is set.
        Assert.Equal(
            "no entry matched '*.log' (walked 3 entries)",
            (await RunAsync(new FindTool(), ("glob", "*.log"), ("path", "."))).Content);
        Assert.Equal(
            ["src/app.log"],
            (await RunAsync(new FindTool(), ("glob", "*.log"), ("path", "."), ("includeIgnored", true))).Content.Split((char)10));
        Assert.Equal(
            ["secret/needle.txt"],
            (await RunAsync(new FindTool(), ("glob", "needle.txt"), ("path", "."), ("includeIgnored", true))).Content.Split((char)10));
        Assert.Equal(
            "no entry matched 'needle.txt' (walked 3 entries)",
            (await RunAsync(new FindTool(), ("glob", "needle.txt"), ("path", "."))).Content);
    }

}
