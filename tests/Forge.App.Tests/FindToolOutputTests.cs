using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a <c>find</c> with no hit, or a cut one, tells the caller: how many entries the walk actually offered separates "your
/// glob matched nothing" from "nothing was walked at all", and a truncated listing says how to see the rest.
/// </summary>
public sealed class FindToolOutputTests : IDisposable
{
    private static readonly string[] SearchedFileNames = ["a.md", "b.md", "c.md"];

    private readonly string workspace = TempDirectories.Create("forge-find-output-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private void Make(string relative, string content = "x")
    {
        var path = Path.Combine(workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private async Task<string> FindAsync(params (string Name, object Value)[] arguments)
    {
        var json = JsonSerializer.Serialize(arguments.ToDictionary(argument => argument.Name, argument => argument.Value));
        var result = await new FindTool().InvokeAsync(
            new ToolCall("call", "find", json),
            new ToolContext("session", workspace),
            CancellationToken.None);
        Assert.False(result.IsError, result.Content);
        return result.Content;
    }

    [Fact]
    public async Task A_workspace_whose_every_entry_is_ignored_says_nothing_was_walked()
    {
        Make(".gitignore", "*\n");
        Make("a.md");

        Assert.Equal(
            "no entries: the directory is empty or excluded by .gitignore — verify with ls",
            await FindAsync(("glob", "*.md")));
    }

    [Fact]
    public async Task A_glob_that_matches_nothing_reports_how_many_entries_were_walked()
    {
        Make(".gitignore", "secret/\n");
        Make("a.txt");
        Make("secret/b.md");

        Assert.Equal("no entry matched '*.md' (walked 2 entries)", await FindAsync(("glob", "*.md")));
    }

    [Fact]
    public async Task A_truncated_listing_says_how_to_see_the_rest()
    {
        Make("a.md");
        Make("b.md");
        Make("c.md");

        var lines = (await FindAsync(("glob", "*.md"), ("limit", 2))).Split('\n');

        // Which two of the three come first is the file system's walk order, not the tool's promise (its description says
        // "in walk order"): the truncated listing showing two of them, naming the total and telling how to see the rest is.
        Assert.Equal(3, lines.Length);
        Assert.Equal(2, lines[..2].Distinct(StringComparer.Ordinal).Count());
        Assert.All(lines[..2], line => Assert.Contains(line, SearchedFileNames));
        Assert.Equal("… (truncated: showing 2 of 3 entries; raise limit or narrow glob)", lines[2]);
    }

    [Fact]
    public async Task A_depth_above_the_ceiling_is_capped_and_the_listing_says_so()
    {
        Make("a.md");

        var lines = (await FindAsync(("glob", "*.md"), ("depth", 100))).Split('\n');

        // A walk stops at the ceiling, and nothing in the listing can tell the reader that the tree went deeper: the ceiling
        // itself is the fact to report.
        Assert.Equal(["a.md", "depth 100 requested, capped at 64"], lines);
    }
}
