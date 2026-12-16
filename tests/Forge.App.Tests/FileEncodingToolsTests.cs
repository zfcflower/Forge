using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.IO;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The encoding contract of the file tools: a file is read in the encoding its bytes say (UTF-8, UTF-16 with a BOM,
/// GBK or Windows-1252), every byte handed out decodes strictly (never U+FFFD), edit and write write back in the file's
/// own encoding, and text that encoding cannot store is refused with the file left as it was.
/// </summary>
public sealed class FileEncodingToolsTests : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UnicodeEncoding Utf16Le = new(bigEndian: false, byteOrderMark: false);
    private static readonly UnicodeEncoding Utf16Be = new(bigEndian: true, byteOrderMark: false);
    private static readonly Encoding Gbk;
    private static readonly Encoding Cp1252;
    private static readonly byte[] Utf16LeBom = [0xFF, 0xFE];
    private static readonly byte[] Utf16BeBom = [0xFE, 0xFF];

    static FileEncodingToolsTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Gbk = Encoding.GetEncoding(936);
        Cp1252 = Encoding.GetEncoding(1252);
    }

    private readonly string workspace = TempDirectories.Create("forge-file-encoding-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private string At(string name) => Path.Combine(workspace, name);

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
    public async Task Edit_writes_a_utf16_le_file_back_as_utf16_le_with_its_bom()
    {
        var path = At("wide.cs");
        File.WriteAllBytes(path, [.. Utf16LeBom, .. Utf16Le.GetBytes("alpha\r\nbeta\r\n")]);

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "wide.cs"),
            ("oldString", "alpha"),
            ("newString", "ALPHA"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal([.. Utf16LeBom, .. Utf16Le.GetBytes("ALPHA\r\nbeta\r\n")], File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Edit_writes_a_utf16_be_file_back_as_utf16_be_with_its_bom()
    {
        var path = At("wide-be.cs");
        File.WriteAllBytes(path, [.. Utf16BeBom, .. Utf16Be.GetBytes("alpha\nbeta\n")]);

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "wide-be.cs"),
            ("oldString", "beta"),
            ("newString", "BETA"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal([.. Utf16BeBom, .. Utf16Be.GetBytes("alpha\nBETA\n")], File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Write_overwrite_keeps_the_encoding_of_a_utf16_file()
    {
        var path = At("wide-overwrite.txt");
        File.WriteAllBytes(path, [.. Utf16LeBom, .. Utf16Le.GetBytes("old\r\n")]);

        var result = await InvokeAsync(
            new WriteTool(),
            Context(),
            ("path", "wide-overwrite.txt"),
            ("content", "new\n"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal([.. Utf16LeBom, .. Utf16Le.GetBytes("new\n")], File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Read_decodes_gbk_text()
    {
        var path = At("gbk.txt");
        File.WriteAllBytes(path, Gbk.GetBytes("中文测试\nsecond 行\n"));

        var result = await InvokeAsync(new ReadTool(), Context(), ("path", "gbk.txt"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal("中文测试\nsecond 行", result.Content);
    }

    // forge-io/R5
    [Fact]
    public async Task Edit_keeps_a_gbk_file_in_gbk_and_replaces_only_the_match()
    {
        var path = At("gbk.cs");
        File.WriteAllBytes(path, Gbk.GetBytes("// 中文注释\r\nvar x = 1;\r\n"));

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "gbk.cs"),
            ("oldString", "var x = 1;"),
            ("newString", "var 名 = 2;"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal(Gbk.GetBytes("// 中文注释\r\nvar 名 = 2;\r\n"), File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Append_keeps_a_gbk_file_in_gbk()
    {
        var path = At("gbk-log.txt");
        File.WriteAllBytes(path, Gbk.GetBytes("第一行\n"));

        var result = await InvokeAsync(
            new WriteTool(),
            Context(),
            ("path", "gbk-log.txt"),
            ("content", "第二行\n"),
            ("append", true));

        Assert.False(result.IsError, result.Content);
        Assert.Equal(Gbk.GetBytes("第一行\n第二行\n"), File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Read_and_edit_round_trip_on_a_windows1252_file()
    {
        var path = At("latin1.txt");
        File.WriteAllBytes(path, Cp1252.GetBytes("café au lait\r\n"));

        var read = await InvokeAsync(new ReadTool(), Context(), ("path", "latin1.txt"));
        Assert.False(read.IsError, read.Content);
        // The file's own text: the CRLF line's carriage return is content (forge-io/R14).
        Assert.Equal("café au lait\r", read.Content);

        var edit = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "latin1.txt"),
            ("oldString", "au lait"),
            ("newString", "crème"));
        Assert.False(edit.IsError, edit.Content);
        Assert.Equal(Cp1252.GetBytes("café crème\r\n"), File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Edit_refuses_a_character_the_file_encoding_cannot_store()
    {
        var path = At("gbk-name.txt");
        var original = Gbk.GetBytes("名称 = \"x\";\n");
        File.WriteAllBytes(path, original);

        var result = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "gbk-name.txt"),
            ("oldString", "x"),
            ("newString", "😀"));

        Assert.True(result.IsError);
        Assert.Equal(
            "edit: 'gbk-name.txt' was not changed: newString cannot be written as GBK: U+1F600 at character 0.",
            result.Content);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Write_refuses_content_the_existing_files_encoding_cannot_store()
    {
        var path = At("latin1-name.txt");
        var original = Cp1252.GetBytes("café\r\n");
        File.WriteAllBytes(path, original);

        var result = await InvokeAsync(
            new WriteTool(),
            Context(),
            ("path", "latin1-name.txt"),
            ("content", "中文\n"));

        Assert.True(result.IsError);
        Assert.Equal(
            "write: 'latin1-name.txt' was not written: content cannot be written as Windows-1252: U+4E2D at character 0.",
            result.Content);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task A_file_with_invalid_utf8_after_8k_is_read_as_windows1252_and_its_bytes_survive_an_edit()
    {
        // The first 8 KiB are plain ASCII, so the probe decides nothing and the window's own bytes do: the stray byte
        // becomes U+00E9 (Windows-1252) rather than U+FFFD, and a later edit writes the byte back untouched.
        var path = At("late-legacy.txt");
        var head = new string('x', 8200);
        File.WriteAllBytes(path, [.. Utf8.GetBytes(head + "\ntail "), 0xE9, .. Utf8.GetBytes(" end\n")]);

        var read = await InvokeAsync(new ReadTool(), Context(), ("path", "late-legacy.txt"));
        Assert.False(read.IsError, read.Content);
        Assert.DoesNotContain("\uFFFD", read.Content);
        Assert.Equal(head + "\ntail \u00E9 end", read.Content);

        var edited = "X" + head[1..];
        var edit = await InvokeAsync(
            new EditTool(),
            Context(),
            ("path", "late-legacy.txt"),
            ("oldString", head + "\n"),
            ("newString", edited + "\n"));
        Assert.False(edit.IsError, edit.Content);
        Assert.Equal(
            [.. Utf8.GetBytes(edited + "\ntail "), 0xE9, .. Utf8.GetBytes(" end\n")],
            File.ReadAllBytes(path));
    }

    // forge-io/R5
    [Fact]
    public async Task Read_refuses_a_utf16_file_whose_bytes_are_not_valid_utf16()
    {
        var path = At("broken-wide.txt");
        File.WriteAllBytes(path, [.. Utf16LeBom, .. Utf16Le.GetBytes("ok\n"), 0x00, 0xD8]);

        var result = await InvokeAsync(new ReadTool(), Context(), ("path", "broken-wide.txt"));

        Assert.True(result.IsError);
        Assert.Equal(
            "read: 'broken-wide.txt' looks binary or is not text in UTF-8, UTF-16, GBK or Windows-1252 (10 bytes).",
            result.Content);
    }

    // forge-io/R5
    [Fact]
    public async Task Read_still_refuses_a_binary_file()
    {
        var path = At("blob.bin");
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01]);

        var result = await InvokeAsync(new ReadTool(), Context(), ("path", "blob.bin"));

        Assert.True(result.IsError);
        Assert.Equal(
            "read: 'blob.bin' looks binary or is not text in UTF-8, UTF-16, GBK or Windows-1252 (6 bytes).",
            result.Content);
    }

    // forge-io/R5
    [Fact]
    public async Task The_writer_refuses_an_unpaired_surrogate_instead_of_writing_a_replacement_character()
    {
        var path = At("surrogate.txt");

        var threw = await Assert.ThrowsAsync<TextNotEncodableException>(
            async () => await TextFileWriter.WriteAsync(path, "a\uD800b", TextFileEncoding.Utf8, utf8Bom: false, CancellationToken.None));

        Assert.Equal(TextFileEncoding.Utf8, threw.Encoding);
        Assert.Equal(0xD800, threw.CodePoint);
        Assert.Equal(1, threw.Index);
        Assert.True(threw.UnpairedSurrogate);
        Assert.Equal("cannot be written as UTF-8: unpaired surrogate U+D800 at character 1", threw.Message);
        Assert.False(File.Exists(path));
    }
}
