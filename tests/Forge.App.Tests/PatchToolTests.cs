using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

public sealed class PatchToolTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-patch-");

    public void Dispose() => TempDirectories.Delete(directory);

    private static string Arguments(string patchText) => JsonSerializer.Serialize(new { patchText });

    private static PatchTool Tool() => new(static () => ToolOptions.Default);

    private ToolContext Context() => new("session", directory);

    [Fact]
    public async Task A_patch_adds_updates_deletes_and_moves_files_in_one_call()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "a.txt"), "one\ntwo\nthree\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(directory, "c.txt"), "gone\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(directory, "old.txt"), "x\ny\n", TestContext.Current.CancellationToken);

        var patch =
            """
            *** Begin Patch
            *** Add File: b.txt
            +hello
            +world
            *** Update File: a.txt
            @@
            -two
            +TWO
            *** Delete File: c.txt
            *** Update File: old.txt
            *** Move to: new.txt
            @@
            -x
            +X
            *** End Patch
            """;

        var result = await Tool().InvokeAsync(
            new ToolCall("c1", "patch", Arguments(patch)),
            Context(),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Text);
        Assert.Equal(
            "Success. Updated the following files:\nA b.txt\nM a.txt\nD c.txt\nM new.txt",
            result.Text.Replace('\\', '/'));
        Assert.Equal("hello\nworld\n", await File.ReadAllTextAsync(Path.Combine(directory, "b.txt"), TestContext.Current.CancellationToken));
        Assert.Equal("one\nTWO\nthree\n", await File.ReadAllTextAsync(Path.Combine(directory, "a.txt"), TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(directory, "c.txt")));
        Assert.False(File.Exists(Path.Combine(directory, "old.txt")));
        Assert.Equal("X\ny\n", await File.ReadAllTextAsync(Path.Combine(directory, "new.txt"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_failed_update_leaves_the_whole_patch_unapplied()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(
            Path.Combine(directory, "a.txt"),
            "one\ntwo\n",
            TestContext.Current.CancellationToken);
        var patch =
            """
            *** Begin Patch
            *** Add File: added.txt
            +new
            *** Update File: a.txt
            @@
            -missing
            +replacement
            *** End Patch
            """;

        var result = await Tool().InvokeAsync(
            new ToolCall("c1", "patch", Arguments(patch)),
            Context(),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("Failed to find expected lines in a.txt:\nmissing", result.Text, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(directory, "added.txt")));
        Assert.Equal("one\ntwo\n", await File.ReadAllTextAsync(Path.Combine(directory, "a.txt"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_malformed_patch_is_refused_before_any_file_is_touched()
    {
        Directory.CreateDirectory(directory);
        var result = await Tool().InvokeAsync(
            new ToolCall("c1", "patch", Arguments("*** Begin Patch\n*** Add File: x.txt\n+one\n")),
            Context(),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("The last line of the patch must be '*** End Patch'", result.Text, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(directory, "x.txt")));
    }

    [Fact]
    public async Task A_patch_accepts_a_heredoc_wrapper_context_labels_and_blank_context_lines()
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "file.txt");
        await File.WriteAllTextAsync(file, "fn a\nx=10\n\nfn b\nx=10\n", TestContext.Current.CancellationToken);
        var patch = "cat <<'EOF'\n*** Begin Patch\n*** Update File: file.txt\n@@ fn b\n x=10\n+inserted\n*** End Patch\nEOF";

        var result = await Tool().InvokeAsync(
            new ToolCall("c1", "patch", Arguments(patch)),
            Context(),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Text);
        Assert.Equal("fn a\nx=10\n\nfn b\nx=10\ninserted\n", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_end_of_file_chunk_matches_only_at_the_end_and_add_keeps_blank_added_lines()
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "tail.txt");
        await File.WriteAllTextAsync(file, "marker\nmiddle\nmarker\nend\n", TestContext.Current.CancellationToken);
        var patch =
            """
            *** Begin Patch
            *** Update File: tail.txt
            @@
            -marker
            -end
            +marker changed
            +end
            *** End of File
            *** Add File: notes.md
            +# Title
            +
            *** Add File: empty.txt
            *** End Patch
            """;

        var result = await Tool().InvokeAsync(
            new ToolCall("c1", "patch", Arguments(patch)),
            Context(),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Text);
        Assert.Equal("marker\nmiddle\nmarker changed\nend\n", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.Equal("# Title\n\n", await File.ReadAllTextAsync(Path.Combine(directory, "notes.md"), TestContext.Current.CancellationToken));
        Assert.Equal(string.Empty, await File.ReadAllTextAsync(Path.Combine(directory, "empty.txt"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_fuzzy_match_replaces_a_line_with_different_unicode_quotes_and_spacing()
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "quotes.txt");
        await File.WriteAllTextAsync(file, "He said \u201Chello\u201D\n", TestContext.Current.CancellationToken);
        var patch =
            """
            *** Begin Patch
            *** Update File: quotes.txt
            @@
            -  He said "hello"
            +He said "hi"
            *** End Patch
            """;

        var result = await Tool().InvokeAsync(
            new ToolCall("c1", "patch", Arguments(patch)),
            Context(),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Text);
        Assert.Equal("He said \"hi\"\n", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_patch_chain_updates_and_moves_one_file_to_its_final_path()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "old.txt"), "a\nb\nc\n", TestContext.Current.CancellationToken);
        var patch =
            """
            *** Begin Patch
            *** Update File: old.txt
            @@
            -a
            +A
            *** Update File: old.txt
            *** Move to: moved.txt
            @@
            -b
            +B
            *** Update File: moved.txt
            @@
            -c
            +C
            *** End Patch
            """;

        var result = await Tool().InvokeAsync(
            new ToolCall("c1", "patch", Arguments(patch)),
            Context(),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Text);
        Assert.False(File.Exists(Path.Combine(directory, "old.txt")));
        Assert.Equal("A\nB\nC\n", await File.ReadAllTextAsync(Path.Combine(directory, "moved.txt"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_patch_preserves_a_utf8_bom_and_each_lines_own_ending()
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "mixed.txt");
        byte[] bom = [0xEF, 0xBB, 0xBF];
        File.WriteAllBytes(file, [.. bom, .. Encoding.UTF8.GetBytes("one\r\ntwo\nthree\r\n")]);
        var patch =
            """
            *** Begin Patch
            *** Update File: mixed.txt
            @@
            -two
            -three
            +TWO
            +THREE
            *** End Patch
            """;

        var result = await Tool().InvokeAsync(
            new ToolCall("c1", "patch", Arguments(patch)),
            Context(),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Text);
        byte[] expected = [.. bom, .. Encoding.UTF8.GetBytes("one\r\nTWO\nTHREE\r\n")];
        Assert.Equal(expected, await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_move_overwrites_an_existing_target()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "source.txt"), "new\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(directory, "target.txt"), "old\n", TestContext.Current.CancellationToken);
        var overwrite =
            """
            *** Begin Patch
            *** Update File: source.txt
            *** Move to: target.txt
            @@
            -new
            +newer
            *** End Patch
            """;

        var moved = await Tool().InvokeAsync(
            new ToolCall("c1", "patch", Arguments(overwrite)),
            Context(),
            TestContext.Current.CancellationToken);

        Assert.False(moved.IsError, moved.Text);
        Assert.False(File.Exists(Path.Combine(directory, "source.txt")));
        Assert.Equal("newer\n", await File.ReadAllTextAsync(Path.Combine(directory, "target.txt"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_delete_of_a_directory_is_refused()
    {
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(Path.Combine(directory, "folder"));
        var delete =
            """
            *** Begin Patch
            *** Delete File: folder
            *** End Patch
            """;

        var refused = await Tool().InvokeAsync(
            new ToolCall("c1", "patch", Arguments(delete)),
            Context(),
            TestContext.Current.CancellationToken);

        Assert.True(refused.IsError);
        Assert.Equal(
            $"PatchRequest: Failed to delete folder: path is a directory\nCorrect structure: {ToolStructures.Of("patch")}",
            refused.Text);
        Assert.True(Directory.Exists(Path.Combine(directory, "folder")));
    }

    [Fact]
    public async Task A_write_failure_reports_the_files_completed_before_it()
    {
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(Path.Combine(directory, "blocked"));
        var patch =
            """
            *** Begin Patch
            *** Add File: first.txt
            +ok
            *** Add File: blocked
            +no
            *** End Patch
            """;

        var result = await Tool().InvokeAsync(
            new ToolCall("c1", "patch", Arguments(patch)),
            Context(),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal("Failed to write blocked: path is a directory. Completed before failure: A first.txt", result.Text);
        Assert.Equal("ok\n", await File.ReadAllTextAsync(Path.Combine(directory, "first.txt"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Patch_paths_are_read_from_the_patch_text_for_scope_checks()
    {
        var paths = PatchTool.ExtractPaths(
            "*** Begin Patch\n*** Add File: a.txt\n+x\n*** Update File: b.txt\n*** Move to: c.txt\n@@\n-x\n+y\n*** Delete File: d.txt\n*** End Patch");

        Assert.Equal(["a.txt", "b.txt", "c.txt", "d.txt"], paths);
    }
}
