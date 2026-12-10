using System.Text.Json;
using Forge.Abstractions;
using Forge.IO;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

public sealed class FileOperationToolsTests : IDisposable
{
    private static readonly string[] DeepDeleteGlobs = ["logs/**/*.log", "keep.{txt,md}"];
    private static readonly string[] CopyGlobs = ["*.txt", "dir"];

    private readonly string workspace = TempDirectories.Create("forge-fileops-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private async Task<ToolResult> RunAsync(ITool tool, params (string Name, object Value)[] arguments)
    {
        var json = JsonSerializer.Serialize(arguments.ToDictionary(argument => argument.Name, argument => argument.Value));
        return await tool.InvokeAsync(new ToolCall("call", tool.Definition.Name, json), new ToolContext("session", workspace), CancellationToken.None);
    }

    private string Make(string relative, string content = "x")
    {
        var path = Path.Combine(workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Copy_copies_a_tree_and_refuses_an_existing_destination_until_overwrite()
    {
        Make("src/a.txt", "a");
        Make("src/sub/b.txt", "b");
        Make("src/.git", "gitdir: elsewhere");

        var first = await RunAsync(new CopyTool(), ("from", "src"), ("to", "dst/copy"));
        Assert.False(first.IsError, first.Content);
        Assert.Equal("b", File.ReadAllText(Path.Combine(workspace, "dst", "copy", "sub", "b.txt")));
        Assert.False(File.Exists(Path.Combine(workspace, "dst", "copy", ".git")));

        var again = await RunAsync(new CopyTool(), ("from", "src"), ("to", "dst/copy"));
        Assert.True(again.IsError);

        File.WriteAllText(Path.Combine(workspace, "src", "a.txt"), "changed");
        var overwritten = await RunAsync(new CopyTool(), ("from", "src"), ("to", "dst/copy"), ("overwrite", true));
        Assert.False(overwritten.IsError, overwritten.Content);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(workspace, "dst", "copy", "a.txt")));
    }

    [Fact]
    public async Task Copy_refuses_a_directory_into_itself_and_a_target_outside_the_workspace()
    {
        Make("src/a.txt");

        Assert.True((await RunAsync(new CopyTool(), ("from", "src"), ("to", "src/inner"))).IsError);
        Assert.True((await RunAsync(new CopyTool(), ("from", "src/a.txt"), ("to", "../escape.txt"))).IsError);
    }

    [Fact]
    public async Task Move_renames_without_replacing_unless_asked_and_never_replaces_a_directory()
    {
        Make("a.txt", "a");
        Make("b.txt", "b");
        Make("dir/c.txt", "c");

        Assert.True((await RunAsync(new MoveTool(), ("from", "a.txt"), ("to", "b.txt"))).IsError);
        // "to": "dir" names an existing directory, so a file goes into it instead of replacing it.
        Assert.False((await RunAsync(new MoveTool(), ("from", "a.txt"), ("to", "dir"))).IsError);
        Assert.Equal("a", File.ReadAllText(Path.Combine(workspace, "dir", "a.txt")));
        File.WriteAllText(Path.Combine(workspace, "a.txt"), "a");

        Assert.False((await RunAsync(new MoveTool(), ("from", "a.txt"), ("to", "b.txt"), ("overwrite", true))).IsError);
        Assert.Equal("a", File.ReadAllText(Path.Combine(workspace, "b.txt")));

        Assert.False((await RunAsync(new MoveTool(), ("from", "dir"), ("to", "moved/deeper"))).IsError);
        Assert.True(File.Exists(Path.Combine(workspace, "moved", "deeper", "c.txt")));

        var intoItself = await RunAsync(new MoveTool(), ("from", "moved"), ("to", "moved/deeper/inside"));
        Assert.Equal("move: a directory cannot move into itself.", intoItself.Content);
        Assert.True(File.Exists(Path.Combine(workspace, "moved", "deeper", "c.txt")));
    }

    // forge-io/R7
    [Fact]
    public async Task Delete_needs_recursive_for_a_full_directory_and_never_touches_root_or_git()
    {
        Make("full/a.txt");
        Make(".git/HEAD");

        Assert.True((await RunAsync(new DeleteTool(), ("path", "full"))).IsError);
        Assert.True(Directory.Exists(Path.Combine(workspace, "full")));

        var removed = await RunAsync(new DeleteTool(), ("path", "full"), ("recursive", true));
        Assert.False(removed.IsError, removed.Content);
        Assert.False(Directory.Exists(Path.Combine(workspace, "full")));

        Assert.True((await RunAsync(new DeleteTool(), ("path", "."), ("recursive", true))).IsError);
        Assert.True((await RunAsync(new DeleteTool(), ("path", ".git"), ("recursive", true))).IsError);
        Assert.True((await RunAsync(new DeleteTool(), ("path", "../elsewhere"))).IsError);
        Assert.True(File.Exists(Path.Combine(workspace, ".git", "HEAD")));
    }

    [Fact]
    public async Task A_large_tree_is_copied_and_deleted_completely()
    {
        for (var index = 0; index < 150; index++)
        {
            Make($"big/d{index % 7}/f{index}.txt", index.ToString());
        }

        var copied = await RunAsync(new CopyTool(), ("from", "big"), ("to", "big2"));
        Assert.False(copied.IsError, copied.Content);
        Assert.Equal(150, Directory.GetFiles(Path.Combine(workspace, "big2"), "*", SearchOption.AllDirectories).Length);
        Assert.Equal("149", File.ReadAllText(Path.Combine(workspace, "big2", "d2", "f149.txt")));

        var deleted = await RunAsync(new DeleteTool(), ("path", "big2"), ("recursive", true));
        Assert.False(deleted.IsError, deleted.Content);
        Assert.Contains("150 files", deleted.Content);
        Assert.False(Directory.Exists(Path.Combine(workspace, "big2")));
        Assert.Equal(150, Directory.GetFiles(Path.Combine(workspace, "big"), "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task Delete_removes_read_only_files()
    {
        var path = Make("locked/ro.txt");
        File.SetAttributes(path, FileAttributes.ReadOnly);

        var result = await RunAsync(new DeleteTool(), ("path", "locked"), ("recursive", true));

        Assert.False(result.IsError, result.Content);
        Assert.False(Directory.Exists(Path.Combine(workspace, "locked")));
    }

    [Fact]
    public async Task Delete_of_a_link_removes_the_link_and_keeps_the_target()
    {
        var target = Make("real/keep.txt");
        var link = Path.Combine(workspace, "link");
        try
        {
            Directory.CreateSymbolicLink(link, Path.Combine(workspace, "real"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Creating links needs a privilege some machines do not grant; a skipped case says so instead of passing on
            // nothing at all.
            Assert.Skip($"no privilege to create a directory symbolic link here: {exception.Message}");
        }

        var result = await RunAsync(new DeleteTool(), ("path", "link"), ("recursive", true));

        Assert.False(result.IsError, result.Content);
        Assert.False(Directory.Exists(link));
        Assert.True(File.Exists(target));
    }

    [Fact]
    public async Task Delete_takes_patterns_and_arrays_and_skips_dotfiles_unless_named()
    {
        Make("logs/a.log");
        Make("logs/b.log");
        Make("logs/deep/c.log");
        Make("logs/.hidden.log");
        Make("keep.txt");

        Assert.True((await RunAsync(new DeleteTool(), ("path", "logs/*.txt"))).IsError);

        var shallow = await RunAsync(new DeleteTool(), ("path", "logs/*.log"));
        Assert.False(shallow.IsError, shallow.Content);
        Assert.False(File.Exists(Path.Combine(workspace, "logs", "a.log")));
        Assert.True(File.Exists(Path.Combine(workspace, "logs", "deep", "c.log")));
        Assert.True(File.Exists(Path.Combine(workspace, "logs", ".hidden.log")));

        var deep = await RunAsync(new DeleteTool(), ("path", DeepDeleteGlobs));
        Assert.False(deep.IsError, deep.Content);
        Assert.False(File.Exists(Path.Combine(workspace, "logs", "deep", "c.log")));
        Assert.False(File.Exists(Path.Combine(workspace, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(workspace, "logs", ".hidden.log")));
    }

    [Fact]
    public async Task One_source_into_an_existing_directory_needs_no_trailing_slash()
    {
        Make("a.txt", "a");
        Directory.CreateDirectory(Path.Combine(workspace, "inbox"));

        // "to": "inbox" names a directory that exists, which is what cp does with it.
        var copied = await RunAsync(new CopyTool(), ("from", "a.txt"), ("to", "inbox"));
        Assert.False(copied.IsError, copied.Content);
        Assert.Equal("a", File.ReadAllText(Path.Combine(workspace, "inbox", "a.txt")));
        Assert.True(File.Exists(Path.Combine(workspace, "a.txt")));

        Make("b.txt", "b");
        var moved = await RunAsync(new MoveTool(), ("from", "b.txt"), ("to", "inbox"));
        Assert.False(moved.IsError, moved.Content);
        Assert.Equal("b", File.ReadAllText(Path.Combine(workspace, "inbox", "b.txt")));
    }

    [Fact]
    public async Task Copy_and_move_go_into_a_directory_for_several_sources_and_check_everything_first()
    {
        Make("a.txt", "a");
        Make("b.txt", "b");
        Make("dir/x.txt", "x");

        // No trailing slash is needed for a pattern: several sources already mean "into this directory".
        var copied = await RunAsync(new CopyTool(), ("from", CopyGlobs), ("to", "out"));
        Assert.False(copied.IsError, copied.Content);
        Assert.Equal("b", File.ReadAllText(Path.Combine(workspace, "out", "b.txt")));
        Assert.Equal("x", File.ReadAllText(Path.Combine(workspace, "out", "dir", "x.txt")));

        // One existing destination fails the whole call before anything moves.
        Make("target/b.txt", "old");
        var refused = await RunAsync(new MoveTool(), ("from", "*.txt"), ("to", "target/"));
        Assert.True(refused.IsError);
        Assert.True(File.Exists(Path.Combine(workspace, "a.txt")));

        var moved = await RunAsync(new MoveTool(), ("from", "*.txt"), ("to", "target/"), ("overwrite", true));
        Assert.False(moved.IsError, moved.Content);
        Assert.False(File.Exists(Path.Combine(workspace, "a.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(workspace, "target", "b.txt")));
    }
    [Fact]
    public async Task A_delete_pattern_does_not_walk_into_what_the_project_ignores()
    {
        Make(".gitignore", "ignored/\n");
        Make("keep.txt", "keep");
        Make("ignored/x.txt", "x");
        Directory.CreateDirectory(Path.Combine(workspace, "obj"));
        Make("obj/project.assets.json", "{}");

        // A pattern is "everything here", and build output is not part of the project: it stays.
        var swept = await RunAsync(new DeleteTool(), ("path", "**/*.txt"));
        Assert.False(swept.IsError, swept.Content);
        Assert.False(File.Exists(Path.Combine(workspace, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(workspace, "ignored", "x.txt")));

        // Naming the ignored directory itself is an explicit request, so the pattern is not filtered.
        var named = await RunAsync(new DeleteTool(), ("path", "ignored/*"));
        Assert.False(named.IsError, named.Content);
        Assert.False(File.Exists(Path.Combine(workspace, "ignored", "x.txt")));

        // And the rule has its own way out, for the call that really means the build output.
        var everything = await RunAsync(new DeleteTool(), ("path", "obj/*"), ("include_ignored", true));
        Assert.False(everything.IsError, everything.Content);
        Assert.False(File.Exists(Path.Combine(workspace, "obj", "project.assets.json")));
    }

    [Fact]
    public void An_allowed_outside_glob_expands_unfiltered_instead_of_failing()
    {
        var outside = Path.Combine(Path.GetDirectoryName(workspace)!, "outside-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(outside);
        var file = Path.Combine(outside, "old.log");
        File.WriteAllText(file, "x");

        // The ignore rules describe the workspace and have no workspace-relative form for a path beside it; the expansion of a
        // delete the user allowed across the boundary must not die on its own filter. (The tool itself refuses a temp folder, so
        // this pins the expansion rule where it is decided.)
        var pattern = Path.Combine(outside, "*.log");
        var paths = PathPatterns.Expand(
            workspace,
            [pattern],
            plain => FileOps.ResolveEntry(workspace, plain, allowOutside: true),
            includeLinks: true,
            TestContext.Current.CancellationToken,
            allowOutside: true,
            ignore: start => SearchFilter.ForSearch(workspace, start, ["bin"], includeIgnored: false));

        Assert.Equal([file], paths);
        Directory.Delete(outside, recursive: true);
    }

    // forge-io/R14 — a listing that stopped at its ceiling must not tell the model to raise that ceiling.
    [Fact]
    public void A_truncated_listing_names_the_ceiling_only_when_the_limit_is_already_there()
    {
        Assert.Equal(
            "… (truncated: showing 5 of 8 entries; raise limit or narrow path)",
            FileOps.TruncatedEntries(5, 3, 10, "narrow path"));
        Assert.Equal(
            "… (truncated: showing 10 of 13 entries; narrow glob; the limit is already at its ceiling)",
            FileOps.TruncatedEntries(10, 3, 10, "narrow glob"));
    }
}
