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
    public async Task Ls_stops_at_its_own_limit_and_says_how_to_see_the_rest()
    {
        for (var index = 1; index <= 5; index++)
        {
            Make($"f{index}.txt");
        }

        var result = await new ListTool(new ToolOptions { ListMaxEntries = 4 }).InvokeAsync(
            new ToolCall("call", "ls", """{"limit":2}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        // Two entries named, three left, and the way to see them - the sentence forge-io promises for ls.
        Assert.Equal(
            ["f f1.txt", "f f2.txt", "… (truncated: showing 2 of 5 entries; raise limit or narrow path)"],
            result.Content.Split('\n'));

        // Above the session's cap the clamp is printed, and the truncation line stops pointing at a value it already exceeded.
        var capped = await new ListTool(new ToolOptions { ListMaxEntries = 4 }).InvokeAsync(
            new ToolCall("call", "ls", """{"limit":999}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(capped.IsError, capped.Content);
        Assert.Contains("… (truncated: showing 4 of 5 entries; narrow path; the limit is already at its ceiling)", capped.Content);
        Assert.Contains("limit 999 requested, capped at 4", capped.Content);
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
    public async Task The_character_budget_decides_how_many_entries_are_named()
    {
        // 25 paths of 43 characters each: with a 1,000-character budget and 200 reserved for the last line, 18 lines fit
        // (18 × 44 = 792); the nineteenth would not. A count-based default cannot promise that on every tree.
        for (var index = 1; index <= 25; index++)
        {
            Make(new string('p', 37) + index.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ".txt");
        }

        var lines = (await FindAsync(("glob", "*.txt"), ("total_chars", 1_000))).Split('\n');

        Assert.Equal(19, lines.Length);
        Assert.Equal(
            "… (truncated: showing 18 of 25 entries; total_chars=1000 reached — raise total_chars or narrow glob)",
            lines[^1]);
    }

    [Fact]
    public async Task The_listing_fills_the_session_budget_and_never_spills()
    {
        for (var index = 1; index <= 120; index++)
        {
            Make(new string('q', 30) + index.ToString("000", System.Globalization.CultureInfo.InvariantCulture));
        }

        // No total_chars: the default is the session's inline budget, so 120 × 35 characters still fits and nothing is left out.
        var content = await FindAsync(("glob", "q*"));

        Assert.DoesNotContain("truncated", content);
        Assert.Equal(120, content.Split('\n').Length);
        Assert.True(content.Length <= ToolOptions.DefaultReadMaxChars, content.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Ls_names_what_fits_in_the_budget_and_says_what_it_left_out()
    {
        for (var index = 1; index <= 25; index++)
        {
            Make(new string('l', 37) + index.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ".txt");
        }

        var result = await new ListTool().InvokeAsync(
            new ToolCall("call", "ls", """{"total_chars":1000}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        var lines = result.Content.Split('\n');
        // Each ls line is `f ` + the 43-character path = 45 characters, so 17 fit (17 × 46 = 782) where find fits 18.
        Assert.Equal(18, lines.Length);
        Assert.Equal(
            "… (truncated: showing 17 of 25 entries; total_chars=1000 reached — raise total_chars or narrow path)",
            lines[^1]);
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
