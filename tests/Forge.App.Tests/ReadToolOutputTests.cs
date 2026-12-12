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
// forge-io/R14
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
        // 40,000 characters on one line, against the 32,000 default (less the room the pointer keeps): the prefix is returned,
        // and the pointer says the line did not end there.
        Make("long.txt", new string('x', 40_000));

        var content = await ReadAsync(("path", "long.txt"));

        Assert.Equal(
            new string('x', 31_744) + "\n\n[--- next: read {\"path\":\"long.txt\",\"offset\":1,\"column\":31744} · line 1 truncated at col 31744 ---]",
            content);
    }

    [Fact]
    public async Task The_settings_page_limit_reaches_the_read_tool()
    {
        // The field the user edits on the Tools page (`chatArtifactSpillChars`, default 32,000) is the same number the read
        // tool caps one answer at; there is no per-call budget parameter left.
        Make("a.txt", new string('y', 5_000));
        var preferences = new AppPreferences { ChatArtifactSpillChars = 4_000 };
        var options = ToolPreferences.From(preferences);
        Assert.Equal(4_000, options.ReadMaxChars);

        var tool = new ReadTool(() => options);
        var result = await tool.InvokeAsync(
            new ToolCall("call", "read", """{"path":"a.txt"}"""),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        // The answer keeps room for its own pointer, so the page and the pointer together stay inside the 4,000 the setting
        // asks for - a page that filled it exactly came back as an artifact instead of a read.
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
        // A character budget wide enough that the line count, not the window, is what cuts this answer.
        var tool = new ReadTool(() => new ToolOptions { ReadMaxChars = ToolOptions.MaxReadMaxChars });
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
        // cut as "the file ends here".
        Assert.EndsWith(
            "\n\n[--- limit 30000 requested · capped at 20000 · next: read {\"path\":\"big.txt\",\"offset\":20001} ---]",
            result.Content,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_minified_line_is_read_in_pieces_through_the_column_pointer()
    {
        // One 40,000-character line: the pointer names the column inside it, and the call it names brings the next piece -
        // without this an "offset=N+1" pointer would skip the rest of the only line there is.
        Make("min.js", new string('a', 40_000) + "TAIL");

        var head = await ReadAsync(("path", "min.js"));

        Assert.EndsWith(
            "[--- next: read {\"path\":\"min.js\",\"offset\":1,\"column\":31744} · line 1 truncated at col 31744 ---]",
            head,
            StringComparison.Ordinal);

        var rest = await ReadAsync(("path", "min.js"), ("offset", 1), ("column", 40_000));

        Assert.StartsWith("TAIL", rest, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_limit_below_the_first_line_stays_an_argument_error()
    {
        Make("a.txt", "one\n");

        var result = await InvokeAsync(("path", "a.txt"), ("limit", 0));

        // The other half of the rule: a floor is what the call means, not how much it may carry, so it is refused rather
        // than raised to one line.
        Assert.True(result.IsError);
        Assert.Equal("read: 'limit' is 0; it must be at least 1.", result.Content);
    }
}
