using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Composition;
using Forge.App.Preferences;
using Forge.IO;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The read answer is the file's own text: no line-number gutter and no tool-written file-info line, so a result copied
/// corrupt the source with <c>N→</c>. Paging is by line, and the one bracketed pointer at the end says where to continue —
/// including the column of a line that was cut inside itself, so continuing with <c>offset=N+1</c> never looks like the line
/// ended there.
/// </summary>
public sealed class ReadToolOutputTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-read-output-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private async Task<ToolResult> InvokeAsync(params (string Name, object Value)[] arguments)
    {
        var json = JsonSerializer.Serialize(arguments.ToDictionary(argument => argument.Name, argument => argument.Value));
        return await new ReadTool().InvokeAsync(
            new ToolCall("call", "read", json),
            new ToolContext("session", workspace),
            CancellationToken.None);
    }

    private async Task<string> ReadAsync(params (string Name, object Value)[] arguments)
    {
        var json = JsonSerializer.Serialize(arguments.ToDictionary(argument => argument.Name, argument => argument.Value));
        var result = await new ReadTool().InvokeAsync(
            new ToolCall("call", "read", json),
            new ToolContext("session", workspace),
            CancellationToken.None);
        Assert.False(result.IsError, result.Content);
        return result.Content;
    }

    private void Make(string relative, string content)
    {
        var path = Path.Combine(workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public async Task A_whole_file_returns_its_own_text_with_no_line_numbers_or_header()
    {
        Make("a.txt", "one\ntwo\nthree\n");

        var content = await ReadAsync(("path", "a.txt"));

        Assert.Equal("one\ntwo\nthree", content);
        Assert.DoesNotContain("a.txt:", content, StringComparison.Ordinal);
        Assert.DoesNotContain("→", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_window_names_the_next_line_after_the_text()
    {
        Make("a.txt", "l1\nl2\nl3\nl4\nl5\nl6\nl7\nl8\nl9\nl10\n");

        Assert.Equal(
            "l4\nl5\nl6\n\n[--- next: read {\"path\":\"a.txt\",\"offset\":7} ---]",
            await ReadAsync(("path", "a.txt"), ("offset", 4), ("limit", 3)));
    }

    [Fact]
    public async Task An_offset_past_the_end_says_so_instead_of_reporting_an_empty_file()
    {
        Make("a.txt", "one\ntwo\nthree\n");

        Assert.Equal("[--- the file ends before line 99 ---]", await ReadAsync(("path", "a.txt"), ("offset", 99)));
    }

    [Fact]
    public async Task A_line_longer_than_the_budget_is_cut_and_names_its_column()
    {
        // 60,000 bytes on one line, against the 51,200-byte default (less the room the pointer keeps): the prefix is
        // returned, and the pointer says the line did not end there.
        Make("long.txt", new string('x', 60_000));

        var content = await ReadAsync(("path", "long.txt"));

        Assert.Equal(
            new string('x', 50_944) + "\n\n[--- next: read {\"path\":\"long.txt\",\"offset\":1,\"column\":50944} · line 1 truncated at col 50944 ---]",
            content);
        Assert.True(OutputText.ByteCount(content) <= ToolOptions.DefaultReadMaxBytes);
    }

    [Fact]
    public async Task The_settings_page_limit_reaches_the_read_tool()
    {
        // The field the user edits on the Tools page (`chatArtifactSpillBytes`, default 51,200) is the same number the read
        // tool caps one answer at; there is no per-call budget parameter left.
        Make("a.txt", new string('y', 5_000));
        var preferences = new AppPreferences { ChatArtifactSpillBytes = 4_000 };
        var options = ToolPreferences.From(preferences);
        Assert.Equal(4_000, options.ReadMaxBytes);

        var tool = new ReadTool(() => options);
        var result = await tool.InvokeAsync(
            new ToolCall("call", "read", """{"path":"a.txt"}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        Assert.True(result.SelfBounded);
        // The answer keeps room for its own pointer, so the page and the pointer together stay inside the 4,000 the setting
        // asks for - a page that filled it exactly was not saved to a file instead of a read.
        Assert.Equal(
            new string('y', 3_744) + "\n\n[--- next: read {\"path\":\"a.txt\",\"offset\":1,\"column\":3744} · line 1 truncated at col 3744 ---]",
            result.Content);
    }

    [Fact]
    public void The_schema_names_only_path_offset_limit_and_column()
    {
        // The removed shaping parameters are not part of the contract any more: a call that sends one is simply a call the
        // tool does not have a parameter for, and the schema is the one place that says so.
        using var schema = JsonDocument.Parse(new ReadTool().Definition.InputSchemaJson);
        var properties = schema.RootElement.GetProperty("properties").EnumerateObject()
            .Select(static property => property.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["column", "limit", "offset", "path"], properties);
        Assert.Equal(
            ["path"],
            schema.RootElement.GetProperty("required").EnumerateArray().Select(static value => value.GetString()).ToArray());
    }

    [Fact]
    public async Task An_empty_file_reads_as_empty_text()
    {
        Make("empty.txt", string.Empty);

        Assert.Equal(string.Empty, await ReadAsync(("path", "empty.txt")));
    }

    [Fact]
    public async Task A_limit_above_the_ceiling_is_capped_and_the_pointer_repeats_the_value_that_ran()
    {
        // A byte budget wide enough that the line count, not the window, is what cuts this answer.
        var tool = new ReadTool(() => new ToolOptions { ReadMaxBytes = ToolOptions.MaxReadMaxBytes });
        Make("big.txt", string.Join('\n', Enumerable.Range(1, 20_001)) + "\n");

        var result = await tool.InvokeAsync(
            new ToolCall("call", "read", JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["path"] = "big.txt",
                ["limit"] = 30_000,
            })),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);

        // The request was clamped to the hard ceiling instead of being refused: the answer still makes progress, and the one
        // pointer that closes it says which limit actually applied - a silently reduced limit would make the model read the
        // cut as "the file ends here". The ceiling is 2,000 total output lines, so 1,998 text lines plus the blank separator
        // and the pointer line leave the next read starting at line 1,999.
        Assert.EndsWith(
            "\n\n[--- limit 30000 requested · capped at 2000 · next: read {\"path\":\"big.txt\",\"offset\":1999} ---]",
            result.Content,
            StringComparison.Ordinal);
        Assert.Equal(2_000, OutputText.LineCount(result.Content));
    }

    [Fact]
    public async Task A_minified_line_is_read_in_pieces_through_the_column_pointer()
    {
        // One 60,000-character line: the pointer names the column inside it, and the call it names brings the next piece -
        // without this an "offset=N+1" pointer would skip the rest of the only line there is.
        Make("min.js", new string('a', 60_000) + "TAIL");

        var head = await ReadAsync(("path", "min.js"));

        Assert.EndsWith(
            "[--- next: read {\"path\":\"min.js\",\"offset\":1,\"column\":50944} · line 1 truncated at col 50944 ---]",
            head,
            StringComparison.Ordinal);

        var rest = await ReadAsync(("path", "min.js"), ("offset", 1), ("column", 60_000));

        Assert.StartsWith("TAIL", rest, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cjk_line_is_cut_on_a_utf8_boundary_and_the_column_counts_code_points()
    {
        // 2,000 three-byte characters are 6,000 bytes; the 4,000-byte budget leaves 3,744 bytes after the pointer reserve,
        // which is exactly 1,248 characters and 1,248 code points.
        Make("cjk.txt", new string('中', 2_000));

        var result = await new ReadTool(() => new ToolOptions { ReadMaxBytes = 4_000 }).InvokeAsync(
            new ToolCall("call", "read", """{"path":"cjk.txt"}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            new string('中', 1_248) + "\n\n[--- next: read {\"path\":\"cjk.txt\",\"offset\":1,\"column\":1248} · line 1 truncated at col 1248 ---]",
            result.Content);
        Assert.True(OutputText.ByteCount(result.Content) <= 4_000);
    }

    [Fact]
    public async Task An_emoji_line_is_cut_between_code_points_and_the_pointer_continues_inside_it()
    {
        // 1,000 four-byte emoji are 4,000 bytes (2,000 UTF-16 units); the 4,000-byte budget leaves a 3,744-byte body that
        // holds 936 whole emoji, and the pointer names the 936th code point so the next call returns the remaining emoji and
        // the tail without a lone surrogate.
        Make("emoji.txt", string.Concat(Enumerable.Repeat("\U0001F600", 1_000)) + "TAIL");
        var tool = new ReadTool(() => new ToolOptions { ReadMaxBytes = 4_000 });
        async Task<string> ReadWithToolAsync(string json)
        {
            var result = await tool.InvokeAsync(
                new ToolCall("call", "read", json),
                new ToolContext("session", workspace),
                CancellationToken.None);
            Assert.False(result.IsError, result.Content);
            return result.Content;
        }

        var head = await ReadWithToolAsync("""{"path":"emoji.txt"}""");
        var prefix = string.Concat(Enumerable.Repeat("\U0001F600", 936));
        Assert.Equal(
            prefix + "\n\n[--- next: read {\"path\":\"emoji.txt\",\"offset\":1,\"column\":936} · line 1 truncated at col 936 ---]",
            head);
        Assert.True(OutputText.ByteCount(head) <= 4_000);

        var rest = await ReadWithToolAsync("""{"path":"emoji.txt","offset":1,"column":936}""");
        Assert.Equal(string.Concat(Enumerable.Repeat("\U0001F600", 64)) + "TAIL", rest);
    }

    [Fact]
    public async Task The_default_page_is_bounded_to_two_thousand_lines()
    {
        Make("many.txt", string.Join('\n', Enumerable.Range(1, 3_000)) + "\n");

        var content = await ReadAsync(("path", "many.txt"));

        Assert.Equal(2_000, OutputText.LineCount(content));
        Assert.EndsWith(
            "\n\n[--- next: read {\"path\":\"many.txt\",\"offset\":1999} ---]",
            content,
            StringComparison.Ordinal);
        Assert.StartsWith("1\n2\n3\n", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_loop_budget_bounds_a_read_answer()
    {
        Make("many.txt", string.Join('\n', Enumerable.Range(1, 500).Select(index => $"line {index:D3} " + new string('r', 20))));

        var result = await new ReadTool().InvokeAsync(
            new ToolCall("call", "read", """{"path":"many.txt"}"""),
            new ToolContext("session", workspace) { Budget = OutputBudget.Create(4_000, 100) },
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        Assert.True(result.SelfBounded);
        Assert.True(OutputText.ByteCount(result.Content) <= 4_000, $"bytes {OutputText.ByteCount(result.Content)}");
        Assert.True(OutputText.LineCount(result.Content) <= 100, $"lines {OutputText.LineCount(result.Content)}");
        Assert.Contains("next: read", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_limit_below_the_first_line_stays_an_argument_error()
    {
        Make("a.txt", "one\n");

        var result = await InvokeAsync(("path", "a.txt"), ("limit", 0));

        // The other half of the rule: a floor is what the call means, not how much it may carry, so it is refused rather
        // than raised to one line.
        Assert.True(result.IsError);
        Assert.Equal(
            $"ReadRequest: 'limit' is 0; it must be at least 1\nCorrect structure: {ToolStructures.Of("read")}",
            result.Content);
    }
}
