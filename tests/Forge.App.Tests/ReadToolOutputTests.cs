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
            "l4\nl5\nl6\n\n… [continue with offset=7]",
            await ReadAsync(("path", "a.txt"), ("offset", 4), ("limit", 3)));
    }

    [Fact]
    public async Task An_offset_past_the_end_says_so_instead_of_reporting_an_empty_file()
    {
        Make("a.txt", "one\ntwo\nthree\n");

        Assert.Equal("… [the file ends before line 99]", await ReadAsync(("path", "a.txt"), ("offset", 99)));
    }

    [Fact]
    public async Task A_line_longer_than_the_budget_is_cut_and_names_its_column()
    {
        // 40,000 characters on one line, against the 32,000 default: the prefix is returned, and the pointer says the line did
        // not end there.
        Make("long.txt", new string('x', 40_000));

        var content = await ReadAsync(("path", "long.txt"));

        Assert.Equal(
            new string('x', 32_000) + "\n\n… [continue with offset=2; line 1 truncated at col 32000]",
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
        Assert.Equal(new string('y', 4_000) + "\n\n… [continue with offset=2; line 1 truncated at col 4000]", result.Content);
    }

    [Fact]
    public void The_schema_names_only_path_offset_and_limit()
    {
        // The removed shaping parameters are not part of the contract any more: a call that sends one is simply a call the
        // tool does not have a parameter for, and the schema is the one place that says so.
        using var schema = JsonDocument.Parse(new ReadTool().Definition.InputSchemaJson);
        var properties = schema.RootElement.GetProperty("properties").EnumerateObject()
            .Select(static property => property.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["limit", "offset", "path"], properties);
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
}
