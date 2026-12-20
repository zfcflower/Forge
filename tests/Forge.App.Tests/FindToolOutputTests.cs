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
    public async Task Ls_stops_at_its_entry_guard_and_says_how_to_see_the_rest()
    {
        for (var index = 1; index <= 5; index++)
        {
            Make($"f{index}.txt");
        }

        // The entry guard is memory, not an argument: with no `limit` to send, the listing still stops at the guard and says
        // what it left out, and the only way to the rest is narrowing.
        var result = await new ListTool(new ToolOptions { ListMaxEntries = 4 }).InvokeAsync(
            new ToolCall("call", "ls", """{"path":"."}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        Assert.True(result.SelfBounded);
        Assert.Equal(
            ["f f1.txt", "f f2.txt", "f f3.txt", "f f4.txt", "[--- truncated · showing 4 of 5 entries · narrow path ---]"],
            result.Content.Split('\n'));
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

        // The entry guard is memory, not an argument: no `limit` is left to send, so the listing stops at the guard and the
        // only way to the rest is narrowing the glob.
        var result = await new FindTool(new ToolOptions { FindMaxResults = 2 }).InvokeAsync(
            new ToolCall("call", "find", """{"glob":"*.md"}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        var lines = result.Content.Split('\n');

        // Which two of the three come first is the file system's walk order, not the tool's promise (its description says
        // "in walk order"): the truncated listing showing two of them, naming the total and telling how to see the rest is.
        Assert.Equal(3, lines.Length);
        Assert.Equal(2, lines[..2].Distinct(StringComparer.Ordinal).Count());
        Assert.All(lines[..2], line => Assert.Contains(line, SearchedFileNames));
        Assert.Equal("[--- truncated · showing 2 of 3 entries · narrow glob ---]", lines[2]);
    }

    [Fact]
    public async Task The_byte_budget_decides_how_many_entries_are_named()
    {
        // 25 paths of 43 UTF-8 bytes each: with a 1,000-byte budget and 200 reserved for the last line, 18 lines fit
        // (18 × 44 = 792); the nineteenth would not. A count-based default cannot promise that on every tree.
        for (var index = 1; index <= 25; index++)
        {
            Make(new string('p', 37) + index.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ".txt");
        }

        var lines = (await FindAsync(("glob", "*.txt"), ("totalBytes", 1_000))).Split('\n');

        Assert.Equal(19, lines.Length);
        Assert.Equal(
            "[--- truncated · showing 18 of 25 entries · totalBytes=1000 reached · raise totalBytes or narrow glob ---]",
            lines[^1]);
    }

    [Fact]
    public async Task The_listing_fills_the_session_budget_and_never_spills()
    {
        for (var index = 1; index <= 120; index++)
        {
            Make(new string('q', 30) + index.ToString("000", System.Globalization.CultureInfo.InvariantCulture));
        }

        // No totalBytes: the default is the session's inline budget, so 120 × 35 bytes still fits and nothing is left out.
        var content = await FindAsync(("glob", "q*"));

        Assert.DoesNotContain("truncated", content);
        Assert.Equal(120, content.Split('\n').Length);
        Assert.True(
            OutputText.ByteCount(content) <= ToolOptions.DefaultReadMaxBytes,
            OutputText.ByteCount(content).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(OutputText.LineCount(content) <= ToolOptions.DefaultReadMaxLines);
    }

    [Fact]
    public async Task Ls_names_what_fits_in_the_budget_and_says_what_it_left_out()
    {
        for (var index = 1; index <= 25; index++)
        {
            Make(new string('l', 37) + index.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ".txt");
        }

        var result = await new ListTool().InvokeAsync(
            new ToolCall("call", "ls", """{"totalBytes":1000}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        var lines = result.Content.Split('\n');
        // Each ls line is `f ` + the 43-byte path = 45 bytes, so 17 fit (17 × 46 = 782) where find fits 18.
        Assert.Equal(18, lines.Length);
        Assert.Equal(
            "[--- truncated · showing 17 of 25 entries · totalBytes=1000 reached · raise totalBytes or narrow path ---]",
            lines[^1]);
    }

    [Fact]
    public async Task Cjk_paths_are_trimmed_by_utf8_bytes_not_utf16_length()
    {
        // Each name is 20 CJK characters (60 UTF-8 bytes, 20 UTF-16 units) plus 6 ASCII bytes: counting UTF-16 units would
        // let all 20 entries fit in 1,000 bytes, while the real 1,000-byte budget fits 11 find entries (66 + 1 byte each).
        for (var index = 1; index <= 20; index++)
        {
            Make(new string('中', 20) + index.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ".txt");
        }

        var found = (await FindAsync(("glob", "*.txt"), ("totalBytes", 1_000))).Split('\n');
        Assert.Equal(12, found.Length);
        Assert.Equal(
            "[--- truncated · showing 11 of 20 entries · totalBytes=1000 reached · raise totalBytes or narrow glob ---]",
            found[^1]);
        Assert.True(OutputText.ByteCount(string.Join('\n', found)) <= 1_000);

        var listedResult = await new ListTool().InvokeAsync(
            new ToolCall("call", "ls", """{"totalBytes":1000}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);
        Assert.False(listedResult.IsError, listedResult.Content);
        var listed = listedResult.Content.Split('\n');
        Assert.Equal(12, listed.Length);
        Assert.Equal(
            "[--- truncated · showing 11 of 20 entries · totalBytes=1000 reached · raise totalBytes or narrow path ---]",
            listed[^1]);
        Assert.True(OutputText.ByteCount(listedResult.Content) <= 1_000);
    }

    [Fact]
    public async Task Listings_never_exceed_two_thousand_lines()
    {
        for (var index = 0; index < 2_005; index++)
        {
            Make(index.ToString("0000", System.Globalization.CultureInfo.InvariantCulture) + ".txt");
        }

        var found = (await FindAsync(("glob", "*.txt"))).Split('\n');
        Assert.Equal(2_000, found.Length);
        Assert.Equal(
            "[--- truncated · showing 1999 of 2005 entries · 2000 lines reached · narrow glob ---]",
            found[^1]);

        var listed = await new ListTool().InvokeAsync(
            new ToolCall("call", "ls", """{"path":"."}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);
        Assert.False(listed.IsError, listed.Content);
        var lines = listed.Content.Split('\n');
        Assert.Equal(2_000, lines.Length);
        Assert.Equal(
            "[--- truncated · showing 1999 of 2005 entries · 2000 lines reached · narrow path ---]",
            lines[^1]);
    }

    [Fact]
    public async Task List_notes_over_the_budget_are_not_marked_self_bounded()
    {
        File.WriteAllText(Path.Combine(workspace, ".gitignore"), "*.tmp\n");
        for (var index = 0; index < 10; index++)
        {
            Make($"{index:D2}{new string((char)('a' + index), 150)}.tmp");
        }

        var result = await new ListTool().InvokeAsync(
            new ToolCall("call", "ls", """{"path":"."}"""),
            new ToolContext("session", workspace) { Budget = OutputBudget.Create(400, 100) },
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.False(result.SelfBounded, result.Content);
        Assert.True(OutputText.ByteCount(result.Content) > 400, $"bytes {OutputText.ByteCount(result.Content)}");
        Assert.Contains("ignored entries", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_depth_above_the_ceiling_is_capped_and_the_listing_says_so()
    {
        Make("a.md");

        var lines = (await FindAsync(("glob", "*.md"), ("depth", 100))).Split('\n');

        // A walk stops at the ceiling, and nothing in the listing can tell the reader that the tree went deeper: the ceiling
        // itself is the fact to report.
        Assert.Equal(["a.md", "[--- depth 100 requested · capped at 64 ---]"], lines);
    }
}
