using System.Text.Json;
using Forge.Abstractions;
using Forge.IO;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// One glob engine for three consumers (design §3.3): the same tree and the same pattern must give the same set through
/// <c>find</c>, through <c>grep</c>'s <c>glob</c> and through the path expansion of <c>copy</c>/<c>move</c>/<c>delete</c>,
/// <c>{a,b}</c> must mean the same thing in all of them, and the one deliberate difference — the shell's hidden-name rule
/// belongs to path expansion, not to search — is pinned here so neither side drifts.
/// </summary>
public sealed class GlobEngineParityTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-glob-parity-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private void Make(string relative, string content = "needle\n")
    {
        var path = Path.Combine(workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private async Task<ToolResult> RunAsync(ITool tool, params (string Name, object Value)[] arguments)
    {
        var json = JsonSerializer.Serialize(arguments.ToDictionary(argument => argument.Name, argument => argument.Value));
        return await tool.InvokeAsync(
            new ToolCall("call", tool.Definition.Name, json),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);
    }

    private async Task<string[]> FindAsync(params (string Name, object Value)[] arguments)
    {
        var result = await RunAsync(new FindTool(), arguments);
        Assert.False(result.IsError, result.Content);
        return result.Content.Split('\n');
    }

    private void MakeParityTree()
    {
        Make("src/a.cs");
        Make("src/c.ts");
        Make("src/deep/e.cs");
        Make("src/deep/f.ts");
        Make("src/skip.md");
        Make("lib/b.cs");
        Make("readme.md");
    }

    // forge-io/R15
    [Fact]
    public async Task The_same_tree_and_pattern_give_the_same_set_for_find_grep_and_path_expansion()
    {
        MakeParityTree();
        const string Pattern = "src/**/*.{cs,ts}";
        string[] expected = ["a.cs", "c.ts", "e.cs", "f.ts"];

        var found = await FindAsync(("glob", Pattern));
        Assert.Equal(["src/a.cs", "src/c.ts", "src/deep/e.cs", "src/deep/f.ts"], found.Order(StringComparer.Ordinal));

        var grepped = await RunAsync(new GrepTool(new ToolOptions { RipgrepPath = null }), ("pattern", "needle"), ("glob", Pattern), ("files_only", true));
        Assert.False(grepped.IsError, grepped.Content);
        Assert.Equal(
            ["src/a.cs: 1 matching line", "src/c.ts: 1 matching line", "src/deep/e.cs: 1 matching line", "src/deep/f.ts: 1 matching line"],
            grepped.Content.Split('\n').Order(StringComparer.Ordinal));

        var copied = await RunAsync(new CopyTool(), ("from", Pattern), ("to", "out/"));
        Assert.False(copied.IsError, copied.Content);
        Assert.Equal(
            expected,
            Directory.GetFiles(Path.Combine(workspace, "out")).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // move and delete expand the same argument through the same engine; the delete that empties what is left of the
        // pattern's reach is what pins its set.
        var deleted = await RunAsync(new DeleteTool(), ("path", Pattern));
        Assert.False(deleted.IsError, deleted.Content);
        Assert.False(Directory.Exists(Path.Combine(workspace, "src", "a.cs")));
        Assert.False(File.Exists(Path.Combine(workspace, "src", "deep", "f.ts")));
        Assert.True(File.Exists(Path.Combine(workspace, "src", "skip.md")), "the pattern must not reach a name it does not match");
        Assert.True(File.Exists(Path.Combine(workspace, "lib", "b.cs")), "the pattern is anchored under src/");
    }

    // forge-io/R15
    [Fact]
    public async Task A_brace_group_names_either_alternative_in_find_and_in_a_path_pattern()
    {
        Make("src/a.cs");
        Make("src/c.ts");
        Make("src/d.md");

        Assert.Equal(["src/a.cs", "src/c.ts"], (await FindAsync(("glob", "src/{a.cs,c.ts}"))).Order(StringComparer.Ordinal));

        var copied = await RunAsync(new CopyTool(), ("from", "src/{a.cs,c.ts}"), ("to", "keep/"));
        Assert.False(copied.IsError, copied.Content);
        Assert.Equal(["a.cs", "c.ts"], Directory.GetFiles(Path.Combine(workspace, "keep")).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // A group without a comma is not a group: the shell would not expand it either.
        var quoted = await RunAsync(new CopyTool(), ("from", "src/{a.cs}"), ("to", "quoted/"));
        Assert.True(quoted.IsError, quoted.Content);
    }

    // forge-io/R15
    [Fact]
    public async Task A_gitignore_rule_reads_a_brace_as_a_character_because_git_does()
    {
        Make(".gitignore", "{a,b}.txt\n");
        Make("{a,b}.txt");
        Make("a.txt");

        // git hides the file literally called `{a,b}.txt` and nothing else; a search tool that expanded the braces would hide
        // two other files and miss this one.
        Assert.Equal(["a.txt"], await FindAsync(("glob", "*.txt")));
    }

    // forge-io/R15
    [Fact]
    public async Task Search_finds_a_hidden_name_while_a_path_pattern_needs_a_segment_that_starts_with_a_dot()
    {
        Make(".github/workflow.yml");
        Make("src/.env");
        Make("plain.txt");

        // Search keeps .github findable (a rule of its own), which is why the hidden-name rule is per consumer.
        var found = await FindAsync(("glob", "*"));
        Assert.Contains(".github/", found);
        Assert.Contains("src/.env", found);

        // Path expansion follows the shell: `*` leaves a dot name alone, `.*` is the way to reach it.
        var copied = await RunAsync(new CopyTool(), ("from", "*"), ("to", "out/"));
        Assert.False(copied.IsError, copied.Content);
        Assert.False(Directory.Exists(Path.Combine(workspace, "out", ".github")), "a segment without a dot must not match a dot name");
        Assert.True(File.Exists(Path.Combine(workspace, "out", "plain.txt")));

        var dots = await RunAsync(new CopyTool(), ("from", ".*"), ("to", "dots/"));
        Assert.False(dots.IsError, dots.Content);
        Assert.True(Directory.Exists(Path.Combine(workspace, "dots", ".github")), "a segment that starts with a dot does match one");
        Assert.False(File.Exists(Path.Combine(workspace, "dots", "plain.txt")));
    }

    // forge-io/R16
    [Fact]
    public async Task Include_ignored_searches_the_ignored_directories_but_never_dot_git()
    {
        Make(".gitignore", "secret/\n");
        Make("secret/needle.txt");
        Make("obj/needle.txt");
        Make(".git/config", "needle\n");
        Make("src/needle.txt");

        var pruned = await FindAsync(("glob", "**/needle.txt"));
        Assert.Equal(["src/needle.txt"], pruned);

        var everything = (await FindAsync(("glob", "**/needle.txt"), ("include_ignored", true))).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["obj/needle.txt", "secret/needle.txt", "src/needle.txt"], everything);

        var grepped = await RunAsync(
            new GrepTool(new ToolOptions { RipgrepPath = null }),
            ("pattern", "needle"), ("include_ignored", true));
        Assert.Equal(
            ["obj/needle.txt:1:needle", "secret/needle.txt:1:needle", "src/needle.txt:1:needle"],
            grepped.Content.Split('\n').Where(static line => line.Contains(":1:needle", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(".git/", grepped.Content, StringComparison.Ordinal);
    }
}
