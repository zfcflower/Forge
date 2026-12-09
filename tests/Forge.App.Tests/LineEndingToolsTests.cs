using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The line-ending contract of the file tools: <c>read</c> hands the model LF text so <c>edit</c> matches in LF space,
/// newly created files default to LF without a BOM, and edits/overwrites/appends of existing files preserve their dominant
/// line ending and UTF-8 BOM.
/// </summary>
public sealed class LineEndingToolsTests : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string workspace = TempDirectories.Create("forge-line-endings-");

    public void Dispose() => TempDirectories.Delete(workspace);

    /// <summary>Creates the file byte for byte, so an intended <c>\r\n</c> survives the setup.</summary>
    private string Make(string relative, string content)
    {
        var path = Path.Combine(workspace, relative);
        File.WriteAllBytes(path, Utf8.GetBytes(content));
        return path;
    }

    private ToolContext Context() => new("session", workspace);

    private static async Task<ToolResult> InvokeAsync(
        ITool tool,
        ToolContext context,
        params (string Name, object Value)[] arguments)
    {
        var json = JsonSerializer.Serialize(arguments.ToDictionary(argument => argument.Name, argument => argument.Value));
        return await tool.InvokeAsync(
            new ToolCall("call", tool.Definition.Name, json),
            context,
            CancellationToken.None);
    }

    // forge-io/R5
    [Fact]
    public async Task Edit_matches_a_crlf_file_through_the_lf_view_and_preserves_crlf()
    {
        var path = Make("crlf.cs", "alpha\r\nbeta\r\ngamma\r\n");

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "crlf.cs"),
            ("old_string", "alpha\nbeta"),
            ("new_string", "ALPHA\nBETA"));

        Assert.False(result.IsError, result.Content);
        Assert.Contains("replaced 1 occurrence", result.Content);
        // Matched through the LF view, written in the file's own space: the replacement lands as given, so its LF stays
        // an LF while the rest of the file keeps its CRLF.
        Assert.Equal(Utf8.GetBytes("ALPHA\nBETA\r\ngamma\r\n"), File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Edit_of_a_match_that_ends_on_a_line_break_replaces_the_whole_break()
    {
        var path = Make("crlf.cs", "alpha\r\nbeta\r\ngamma\r\n");

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "crlf.cs"),
            ("old_string", "beta\n"),
            ("new_string", "BETA\n"));

        Assert.False(result.IsError, result.Content);
        // The LF view folds `\r\n` into one newline, so the match covers the CR and the LF: replacing it leaves no stray
        // half of a break behind - the `\n` of the payload is the only line break in the result.
        Assert.Equal(Utf8.GetBytes("alpha\r\nBETA\ngamma\r\n"), File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Edit_matches_through_a_bare_carriage_return_and_writes_the_replacement_verbatim()
    {
        var path = Make("classic-mac.txt", "one\rtwo\rthree\r");

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "classic-mac.txt"),
            ("old_string", "one\ntwo"),
            ("new_string", "ONE\nTWO"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal(Utf8.GetBytes("ONE\nTWO\rthree\r"), File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Edit_still_refuses_text_that_really_differs_in_a_crlf_file()
    {
        const string original = "alpha\r\nbeta\r\ngamma\r\n";
        var path = Make("crlf.cs", original);

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "crlf.cs"),
            ("old_string", "alpha\nBETA"),
            ("new_string", "x"));

        Assert.True(result.IsError);
        Assert.Contains("no match for old_string", result.Content);
        Assert.Equal(original, File.ReadAllText(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Edit_counts_every_occurrence_and_names_the_first_two_lines_of_a_crlf_file()
    {
        var path = Make("repeat.txt", "a\r\nb\r\nc\r\na\r\nb\r\n");

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "repeat.txt"),
            ("old_string", "a\nb"),
            ("new_string", "x"));

        Assert.True(result.IsError);
        Assert.Contains("occurs 2 times", result.Content);
        Assert.Contains("(first at lines 1, 4)", result.Content);
        Assert.Equal("a\r\nb\r\nc\r\na\r\nb\r\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task An_old_string_of_a_bare_carriage_return_matches_the_file_and_leaves_its_other_bytes()
    {
        const string original = "alpha\r\nbeta\r\n";
        var path = Make("crlf.cs", original);

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "crlf.cs"),
            ("old_string", "\r"),
            ("new_string", string.Empty),
            ("replace_all", true));

        // No longer refused for being ambiguous: the payload is read in the LF view, where a carriage return is a line break,
        // so it matches both breaks and takes the whole of each with it - exactly what `old_string: "\n"` does to an LF file.
        Assert.False(result.IsError, result.Content);
        Assert.Equal("alphabeta", File.ReadAllText(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Write_lands_the_bytes_it_was_given_crlf_included()
    {
        var path = Path.Combine(workspace, "written.txt");

        var result = await InvokeAsync(
            new WriteTool(),
            Context(),
            ("path", "written.txt"),
            ("content", "one\r\ntwo\r\n"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal(Utf8.GetBytes("one\r\ntwo\r\n"), File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Append_adds_the_text_verbatim_and_never_touches_the_bytes_already_there()
    {
        const string original = "kept\r\n";
        var path = Make("log.txt", original);

        var result = await InvokeAsync(
            new WriteTool(),
            Context(),
            ("path", "log.txt"),
            ("content", "added\n"),
            ("append", true));

        Assert.False(result.IsError, result.Content);
        Assert.Equal(Utf8.GetBytes("kept\r\nadded\n"), File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Edit_preserves_utf8_bom_and_crlf_when_editing_a_bom_crlf_file()
    {
        var path = Path.Combine(workspace, "bom-crlf.cs");
        byte[] bom = [0xEF, 0xBB, 0xBF];
        File.WriteAllBytes(path, [.. bom, .. Utf8.GetBytes("// 中文注释\r\nvar x = 1;\r\n")]);

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "bom-crlf.cs"),
            ("old_string", "var x = 1;"),
            ("new_string", "var x = 2;"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal([.. bom, .. Utf8.GetBytes("// 中文注释\r\nvar x = 2;\r\n")], File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Edit_preserves_utf8_bom_and_lf_when_editing_a_bom_lf_file()
    {
        var path = Path.Combine(workspace, "bom-lf.cs");
        byte[] bom = [0xEF, 0xBB, 0xBF];
        File.WriteAllBytes(path, [.. bom, .. Utf8.GetBytes("// 中文注释\nvar x = 1;\n")]);

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "bom-lf.cs"),
            ("old_string", "var x = 1;"),
            ("new_string", "var x = 2;"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal([.. bom, .. Utf8.GetBytes("// 中文注释\nvar x = 2;\n")], File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Write_overwrite_keeps_the_bom_and_lands_the_text_as_given()
    {
        var path = Path.Combine(workspace, "existing-bom-crlf.cs");
        byte[] bom = [0xEF, 0xBB, 0xBF];
        File.WriteAllBytes(path, [.. bom, .. Utf8.GetBytes("line1\r\nline2\r\n")]);

        var result = await InvokeAsync(
            new WriteTool(),
            Context(),
            ("path", "existing-bom-crlf.cs"),
            ("content", "new1\nnew2\n"));
        // The BOM is the file's encoding and is kept; the text is written as it was given, so its LF stays an LF.
        Assert.Equal([.. bom, .. Utf8.GetBytes("new1\nnew2\n")], File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Edit_does_not_add_utf8_bom_when_file_has_none()
    {
        var path = Make("no-bom.cs", "var x = 1;\n");

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "no-bom.cs"),
            ("old_string", "var x = 1;"),
            ("new_string", "var x = 2;"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal(Utf8.GetBytes("var x = 2;\n"), File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Edit_preserves_utf8_bom_when_replacement_empties_file()
    {
        var path = Path.Combine(workspace, "empty-after-edit.txt");
        byte[] bom = [0xEF, 0xBB, 0xBF];
        File.WriteAllBytes(path, [.. bom, .. Utf8.GetBytes("only line")]);

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "empty-after-edit.txt"),
            ("old_string", "only line"),
            ("new_string", string.Empty));

        Assert.False(result.IsError, result.Content);
        Assert.Equal(bom, File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Write_overwrite_and_append_land_their_text_as_given_on_a_cr_only_file()
    {
        var path = Make("mac.txt", "alpha\rbeta\r");

        var append = await InvokeAsync(
            new WriteTool(),
            Context(),
            ("path", "mac.txt"),
            ("content", "gamma\n"),
            ("append", true));
        Assert.False(append.IsError, append.Content);
        // Existing bytes untouched, the appended text verbatim: its LF stays an LF.
        Assert.Equal(Utf8.GetBytes("alpha\rbeta\rgamma\n"), File.ReadAllBytes(path));

        var read = await InvokeAsync(new ReadTool(), Context(), ("path", "mac.txt"));
        Assert.False(read.IsError, read.Content);

        var overwrite = await InvokeAsync(
            new WriteTool(),
            Context(),
            ("path", "mac.txt"),
            ("content", "one\ntwo\n"));
        Assert.False(overwrite.IsError, overwrite.Content);
        Assert.Equal(Utf8.GetBytes("one\ntwo\n"), File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Append_preserves_utf8_bom_without_emitting_a_second_bom()
    {
        var path = Path.Combine(workspace, "bom-append.txt");
        byte[] bom = [0xEF, 0xBB, 0xBF];
        File.WriteAllBytes(path, [.. bom, .. Utf8.GetBytes("first\r\n")]);

        var result = await InvokeAsync(
            new WriteTool(),
            Context(),
            ("path", "bom-append.txt"),
            ("content", "second\n"),
            ("append", true));

        Assert.False(result.IsError, result.Content);
        Assert.Equal([.. bom, .. Utf8.GetBytes("first\r\nsecond\n")], File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Append_on_utf16_le_file_keeps_its_encoding_and_adds_the_text_as_given()
    {
        var path = Path.Combine(workspace, "wide.txt");
        byte[] bom = [0xFF, 0xFE];
        var noBomUtf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
        File.WriteAllBytes(path, [.. bom, .. noBomUtf16.GetBytes("first\r\n")]);

        var result = await InvokeAsync(
            new WriteTool(),
            Context(),
            ("path", "wide.txt"),
            ("content", "second\n"),
            ("append", true));

        Assert.False(result.IsError, result.Content);
        Assert.Equal([.. bom, .. noBomUtf16.GetBytes("first\r\nsecond\n")], File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Probe_ignores_trailing_carriage_return_split_across_probe_boundary_for_utf8_and_utf16()
    {
        // Utf8: no newline before ProbeBytes, a CR at ProbeBytes - 1 followed immediately by LF at ProbeBytes.
        var utf8Path = Path.Combine(workspace, "boundary-utf8.txt");
        var padding = new string('x', Forge.IO.TextFileReader.ProbeBytes - 1);
        File.WriteAllBytes(utf8Path, Utf8.GetBytes(padding + "\r\nnext\r\n"));
        var utf8Format = await Forge.IO.TextFileReader.ProbeFormatAsync(utf8Path, CancellationToken.None);
        Assert.Equal(Forge.IO.TextLineEnding.Lf, utf8Format.LineEnding);

        // Utf16 LE: 2-byte BOM + (ProbeBytes - 4) bytes of 'x' + '\r' at ProbeBytes - 2, '\n' right at ProbeBytes.
        var utf16Path = Path.Combine(workspace, "boundary-utf16.txt");
        var widePad = new string('y', (Forge.IO.TextFileReader.ProbeBytes - 4) / 2);
        byte[] bom = [0xFF, 0xFE];
        var noBomUtf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
        File.WriteAllBytes(utf16Path, [.. bom, .. noBomUtf16.GetBytes(widePad + "\r\nnext\r\n")]);
        var utf16Format = await Forge.IO.TextFileReader.ProbeFormatAsync(utf16Path, CancellationToken.None);
        Assert.Equal(Forge.IO.TextLineEnding.Lf, utf16Format.LineEnding);
        Assert.Equal(Forge.IO.TextFileEncoding.Utf16Le, utf16Format.Encoding);
    }
}
