using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a <c>grep</c> with no hit tells the caller: the scan count that separates "nothing matched" from "nothing was
/// searched", and the case-sensitivity note that separates "absent" from "a case the default search could not match".
/// The hit path stays exactly what it was, which the last case pins.
/// </summary>
public sealed class GrepToolOutputTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-grep-output-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private async Task<ToolResult> RunAsync(params (string Name, object Value)[] arguments) =>
        await RunAsync(new ToolOptions { RipgrepPath = null }, arguments);

    private async Task<ToolResult> RunAsync(ToolOptions options, params (string Name, object Value)[] arguments)
    {
        var json = JsonSerializer.Serialize(arguments.ToDictionary(argument => argument.Name, argument => argument.Value));
        var tool = new GrepTool(options);
        return await tool.InvokeAsync(new ToolCall("call", tool.Definition.Name, json), new ToolContext("session", workspace), CancellationToken.None);
    }

    private void Make(string relative, string content = "x")
    {
        var path = Path.Combine(workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string[] Lines(ToolResult result) => result.Content.Split('\n');

    [Fact]
    public async Task A_query_without_a_hit_reports_how_many_files_it_scanned()
    {
        Make("a.txt", "alpha");
        Make("b.txt", "beta");
        Make("nested/c.txt", "gamma");

        var result = await RunAsync(("pattern", "needle"));

        Assert.False(result.IsError, result.Content);
        Assert.True(result.SelfBounded);
        Assert.Equal(["no matches", "scanned 3 file(s)"], Lines(result));
    }

    [Fact]
    public async Task A_workspace_whose_every_file_is_ignored_says_that_nothing_was_scanned()
    {
        Make(".gitignore", "*\n");
        Make("a.txt", "alpha");

        var result = await RunAsync(("pattern", "alpha"));

        Assert.Equal(
            ["no matches", "scanned 0 files: the path is empty or excluded by .gitignore — verify with ls"],
            Lines(result));
    }

    [Fact]
    public async Task Hits_come_out_in_path_order_so_a_many_file_answer_reads_top_down()
    {
        Make("z/b.txt", "needle\n");
        Make("m/c.txt", "needle\n");
        Make("a.txt", "needle\n");

        var result = await RunAsync(("pattern", "needle"));

        Assert.Equal(["a.txt:1:needle", "m/c.txt:1:needle", "z/b.txt:1:needle"], result.Content.Split('\n'));
    }

    [Fact]
    public async Task An_empty_result_mentions_case_sensitivity_only_when_the_pattern_has_an_upper_case_letter()
    {
        Make("a.txt", "alpha\n");

        var cased = await RunAsync(("pattern", "Alpha"));
        Assert.Equal(
            ["no matches", "scanned 1 file(s)", "`caseSensitive` is true (pass `caseSensitive: false` to ignore case)"],
            cased.Content.Split('\n'));

        var lower = await RunAsync(("pattern", "beta"));
        Assert.Equal(["no matches", "scanned 1 file(s)"], lower.Content.Split('\n'));

        var insensitive = await RunAsync(("pattern", "Alpha"), ("caseSensitive", false));
        Assert.Equal(["a.txt:1:alpha"], insensitive.Content.Split('\n'));
    }

    [Fact]
    public async Task Regex_syntax_matches_by_default_and_regex_false_searches_the_literal_text()
    {
        Make("a.txt", "alpha\n");

        var byDefault = await RunAsync(("pattern", "alpha|beta"));
        Assert.Equal(["a.txt:1:alpha"], Lines(byDefault));

        var literal = await RunAsync(("pattern", "alpha|beta"), ("regex", false));
        Assert.Equal(["no matches", "scanned 1 file(s)"], Lines(literal));
    }

    [Fact]
    public async Task A_pattern_with_dots_and_parentheses_is_a_regex_by_default_and_literal_with_regex_false()
    {
        Make("a.txt", "Foo.Bar(baz)\nFooxBarbaz\n");

        var byDefault = await RunAsync(("pattern", "Foo.Bar(baz)"));
        Assert.Equal(["a.txt:2:FooxBarbaz"], Lines(byDefault));

        var literal = await RunAsync(("pattern", "Foo.Bar(baz)"), ("regex", false));
        Assert.Equal(["a.txt:1:Foo.Bar(baz)"], Lines(literal));
    }

    [Fact]
    public async Task An_invalid_regex_is_refused_and_names_the_literal_option()
    {
        Make("a.txt", "alpha(\n");

        var refused = await RunAsync(("pattern", "alpha("));
        Assert.True(refused.IsError);
        Assert.StartsWith("grep: invalid regex 'alpha(':", refused.Content, StringComparison.Ordinal);
        Assert.Contains("regex: false", refused.Content, StringComparison.Ordinal);

        var escaped = await RunAsync(("pattern", "alpha\\("));
        Assert.Equal(["a.txt:1:alpha("], Lines(escaped));

        var literal = await RunAsync(("pattern", "alpha("), ("regex", false));
        Assert.Equal(["a.txt:1:alpha("], Lines(literal));
    }

    [Fact]
    public async Task A_context_above_the_cap_is_capped_and_the_result_says_so()
    {
        var lines = Enumerable.Range(1, 24).Select(index => index == 13 ? "needle" : $"line{index}").ToArray();
        Make("a.txt", string.Join('\n', lines) + "\n");

        var result = await RunAsync(("pattern", "needle"), ("context", 10));

        Assert.False(result.IsError, result.Content);
        var lines2 = result.Content.Split('\n');
        // Five lines each side of line 13 — eleven lines in all, the hit included — plus the note about the clipped request.
        Assert.Equal(12, lines2.Length);
        Assert.Equal("a.txt-8-line8", lines2[0]);
        Assert.Equal("a.txt:13:needle", lines2[5]);
        Assert.Equal("a.txt-18-line18", lines2[10]);
        Assert.Equal("[--- context 10 requested · capped at 5 · use read for more context ---]", lines2[11]);
    }

    [Fact]
    public async Task The_loop_budget_bounds_a_grep_answer()
    {
        Make("a.txt", string.Concat(Enumerable.Repeat("needle\n", 300)));
        var tool = new GrepTool(new ToolOptions { RipgrepPath = null });
        var result = await tool.InvokeAsync(
            new ToolCall("call", "grep", """{"pattern":"needle","limit":300}"""),
            new ToolContext("session", workspace) { Budget = OutputBudget.Create(1_500, 100) },
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        Assert.True(result.SelfBounded);
        Assert.True(OutputText.ByteCount(result.Content) <= 1_500, $"bytes {OutputText.ByteCount(result.Content)}");
        Assert.True(OutputText.LineCount(result.Content) <= 100, $"lines {OutputText.LineCount(result.Content)}");
        Assert.Contains("more line(s) left out", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("needle", result.Content[result.Content.IndexOf("more line", StringComparison.Ordinal)..]);
    }

    [Fact]
    public async Task A_cut_result_says_how_to_see_the_rest()
    {
        Make("a.txt", "needle\nneedle\nneedle\n");

        var result = await RunAsync(("pattern", "needle"), ("limit", 1));

        Assert.Equal(
            ["a.txt:1:needle", "[--- truncated · showing 1 of 3 matching lines · raise limit or narrow with glob ---]"],
            result.Content.Split('\n'));
    }

    [Fact]
    public async Task A_binary_or_oversized_file_is_skipped_without_a_notice()
    {
        // Both skipped files carry the needle, so a broken skip shows up as an extra hit line; the notice itself used to
        // follow the hits and is what the empty tail pins.
        Make("a.txt", "needle\n");
        Make("big.txt", "needle" + new string('y', 20));
        File.WriteAllBytes(Path.Combine(workspace, "bin.dat"), [0x6e, 0x65, 0x65, 0x64, 0x6c, 0x65, 0x00, 0x63]);

        var result = await RunAsync(
            new ToolOptions { RipgrepPath = null, GrepMaxFileBytes = 8 },
            ("pattern", "needle"));

        Assert.Equal(["a.txt:1:needle"], Lines(result));
    }

    [Fact]
    public async Task Files_only_lists_the_matching_files_with_a_per_file_count()
    {
        Make("a.txt", "hit one\nmiss\nhit two\n");
        Make("b.txt", "hit three\n");
        Make("c.txt", "nothing");

        var result = await RunAsync(("pattern", "hit"), ("filesOnly", true));

        Assert.False(result.IsError, result.Content);
        Assert.Equal(["a.txt: 2 matching lines", "b.txt: 1 matching line"], Lines(result));
    }

    [Fact]
    public async Task The_total_budget_is_taken_from_the_densest_file_not_from_the_last_one()
    {
        Make("a.txt", string.Join('\n', Enumerable.Range(1, 5).Select(index => $"hit {index} {new string('x', 300)}")) + "\n");
        Make("b.txt", "hit last\n");

        var result = await RunAsync(("pattern", "hit"), ("totalBytes", 1000));

        var lines = Lines(result);
        Assert.False(result.IsError, result.Content);
        Assert.True(OutputText.ByteCount(result.Content) <= 1_000);
        Assert.Contains("b.txt:1:hit last", lines);
        Assert.StartsWith("a.txt:1:hit 1 ", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain(lines, line => line.StartsWith("a.txt:5:", StringComparison.Ordinal));
        Assert.EndsWith("more line(s) left out · raise totalBytes or narrow with glob ---]", lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cjk_match_lines_are_trimmed_by_utf8_bytes_and_the_note_counts_the_real_omissions()
    {
        // Ten matches of 96 content bytes each (30 CJK = 90 bytes plus "needle") are ~1,050 bytes of rendered lines: under
        // the 1,000-byte budget only when UTF-16 units are miscounted. The byte budget trims the file's densest lines and
        // reports the exact count it left out, with the note itself inside the budget.
        var content = new string('中', 30) + "needle";
        Make("a.txt", string.Join('\n', Enumerable.Repeat(content, 10)) + "\n");

        var result = await RunAsync(("pattern", "needle"), ("totalBytes", 1_000));

        Assert.False(result.IsError, result.Content);
        Assert.True(OutputText.ByteCount(result.Content) <= 1_000);
        var lines = Lines(result);
        Assert.Contains(lines, line => line.StartsWith("a.txt:8:", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith("a.txt:9:", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith("a.txt:10:", StringComparison.Ordinal));
        Assert.Equal(
            "[--- totalBytes=1000 · 2 more line(s) left out · raise totalBytes or narrow with glob ---]",
            lines[^1]);
    }

    [Fact]
    public async Task Grep_answers_never_exceed_two_thousand_lines()
    {
        Make("a.txt", string.Concat(Enumerable.Repeat("hit\n", 2_100)));

        var result = await RunAsync(("pattern", "hit"), ("limit", 3_000));

        Assert.False(result.IsError, result.Content);
        Assert.Equal(2_000, OutputText.LineCount(result.Content));
        var lines = Lines(result);
        Assert.Contains("a.txt:1999:hit", lines);
        Assert.DoesNotContain("a.txt:2000:hit", lines);
        Assert.Equal(
            "[--- 2000 lines reached · 101 more line(s) left out · narrow with glob ---]",
            lines[^1]);
    }

    [Fact]
    public async Task Files_only_obeys_total_bytes_and_counts_what_it_left_out()
    {
        // 25 CJK-heavy file names: the byte budget and the note both count, and the reported omission is 25 minus the files
        // actually listed.
        for (var index = 1; index <= 25; index++)
        {
            var name = new string('中', 20) + index.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
            Make(name, "hit\n");
        }

        var result = await RunAsync(("pattern", "hit"), ("filesOnly", true), ("totalBytes", 1_000));

        Assert.False(result.IsError, result.Content);
        Assert.True(OutputText.ByteCount(result.Content) <= 1_000);
        var lines = Lines(result);
        Assert.Equal(12, lines.Length);
        Assert.Equal(
            "[--- totalBytes=1000 · 14 more file(s) not listed · raise totalBytes or narrow with glob ---]",
            lines[^1]);
    }

    [Fact]
    public async Task Every_budget_above_its_ceiling_is_capped_and_the_answer_names_each_one()
    {
        Make("a.txt", "needle\n");

        var lines = Lines(await RunAsync(
            ("pattern", "needle"),
            ("limit", 50_000),
            ("totalBytes", 100_000),
            ("context", 10)));

        // Three capped budgets in one call: the answer still comes back, and every line says which value actually applied.
        // Refusing instead cost a turn each, which is what these lines replace.
        Assert.Equal(
            [
                "a.txt:1:needle",
                "[--- limit 50000 requested · capped at 10000 ---]",
                "[--- totalBytes 100000 requested · capped at 51200 ---]",
                "[--- context 10 requested · capped at 5 · use read for more context ---]",
            ],
            lines);
    }

    [Fact]
    public async Task A_total_budget_under_the_floor_is_raised_and_the_answer_says_so()
    {
        Make("a.txt", "needle\n");

        // The tool can lift the number itself, so refusing it would only spend one of the model's turns.
        var lines = Lines(await RunAsync(("pattern", "needle"), ("totalBytes", 500)));

        Assert.Equal(
            [
                "a.txt:1:needle",
                "[--- totalBytes 500 requested · raised to 1000 ---]",
            ],
            lines);
    }

    [Fact]
    public void The_schema_publishes_total_bytes_and_no_legacy_total_chars()
    {
        using var schema = JsonDocument.Parse(new GrepTool().Definition.InputSchemaJson);

        var properties = schema.RootElement.GetProperty("properties");
        Assert.True(properties.TryGetProperty("totalBytes", out var totalBytes));
        Assert.Equal("integer", totalBytes.GetProperty("type").GetString());
        Assert.False(properties.TryGetProperty("totalChars", out _));
    }

    [Fact]
    public void The_schema_states_that_pattern_is_a_regex_unless_regex_is_false()
    {
        using var schema = JsonDocument.Parse(new GrepTool().Definition.InputSchemaJson);

        var properties = schema.RootElement.GetProperty("properties");
        var pattern = properties.GetProperty("pattern").GetProperty("description").GetString();
        var regex = properties.GetProperty("regex").GetProperty("description").GetString();
        Assert.Contains("regex: false", pattern, StringComparison.Ordinal);
        Assert.Contains("default true", regex, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_match_line_longer_than_the_cap_is_cut_and_the_answer_names_the_read_that_continues_it()
    {
        // A minified bundle: one line, hundreds of characters, the hit at its very end. Before the cut this answer carried
        // nothing at all - the line did not fit the budget and was dropped whole.
        var payload = new string('a', 500) + "needle";
        Make("a.js", payload + "\n");

        var lines = Lines(await RunAsync(("pattern", "needle")));

        Assert.Equal(
            [
                "a.js:1:" + new string('a', 500),
                "[--- line a.js:1 cut at 500 chars · 6 more chars not shown · next: read {\"path\":\"a.js\",\"offset\":1,\"column\":500} ---]",
            ],
            lines);
    }

    [Fact]
    public async Task A_line_that_fits_the_cap_is_not_marked_and_no_pointer_is_added()
    {
        var payload = new string('a', 490);
        Make("a.js", payload + "needle\n");

        var lines = Lines(await RunAsync(("pattern", "needle")));

        Assert.Equal(["a.js:1:" + payload + "needle"], lines);
    }

    [Fact]
    public async Task The_cut_counts_code_points_so_the_pointer_is_the_column_read_counts_in()
    {
        // 600 emoji plus the hit: 1206 UTF-16 units but 606 code points. A cap in units would cut inside the grid's
        // surrogate pairs and hand `read` a column 500 that lands past the end of a 606-rune line.
        var emoji = string.Concat(Enumerable.Repeat("\U0001F600", 600));
        Make("a.js", emoji + "needle\n");

        var lines = Lines(await RunAsync(("pattern", "needle")));

        Assert.Equal(
            [
                "a.js:1:" + string.Concat(Enumerable.Repeat("\U0001F600", 500)),
                "[--- line a.js:1 cut at 500 chars · 106 more chars not shown · next: read {\"path\":\"a.js\",\"offset\":1,\"column\":500} ---]",
            ],
            lines);
    }
}
