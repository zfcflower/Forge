using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What <c>edit</c> says when an exact match misses: the line the payload nearly matched and the character it diverges at,
/// whether a payload line matches on its own (so the context is what is wrong), and whether the payload spells a line
/// break itself. A bare "no match" cost a production run ten calls and four turns before the cause was found.
/// </summary>
public sealed class EditDiagnosticsTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-edit-diagnostics-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private string Make(string content)
    {
        var path = Path.Combine(workspace, "a.txt");
        File.WriteAllText(path, content);
        return path;
    }

    private async Task<ToolResult> EditAsync(string oldString, string newString = "x", IFileVersionLedger? ledger = null)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["path"] = "a.txt",
            ["oldString"] = oldString,
            ["newString"] = newString,
        });
        return await new EditTool().InvokeAsync(
            new ToolCall("call", "edit", json),
            new ToolContext("session", workspace) { FileVersions = ledger },
            CancellationToken.None);
    }

    [Fact]
    public async Task A_line_that_matches_on_its_own_blames_the_surrounding_lines()
    {
        Make("alpha\nbeta\ngamma\n");

        var result = await EditAsync("beta\ndelta");

        Assert.True(result.IsError);
        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (3 lines); nothing changed.\n"
            + "line 2 matches an oldString line on its own; the surrounding lines are what differ.",
            result.Content);
    }

    [Fact]
    public async Task The_same_text_under_other_indentation_names_the_whitespace()
    {
        Make("\tif (ready)\n\t{\n\t\tgo();\n\t}\n");

        // A payload indented with spaces against a file indented with tabs: the words match after trimming, so nothing but
        // this hint can tell the model what to change.
        var result = await EditAsync("    if (ready)\n    {\n        go();\n    }");

        Assert.True(result.IsError);
        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (4 lines); nothing changed.\n"
            + "line 1 has the same text but different indentation (file: 1 tab(s), oldString: 4 space(s)); "
            + "copy the file's own leading whitespace.",
            result.Content);
    }


    [Fact]
    public async Task A_typo_is_reported_with_its_line_and_the_first_differing_character()
    {
        Make("alpha\nbeta line\ngamma\n");

        var result = await EditAsync("beta lime");

        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (3 lines); nothing changed.\n"
            + "closest line 2 differs at character 8: \"beta lime\" vs \"beta line\".",
            result.Content);
    }

    [Fact]
    public async Task A_payload_line_the_file_continues_is_reported_with_the_tail()
    {
        Make("alpha\nbeta line\ngamma\n");

        var result = await EditAsync("beta\ndelta");

        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (3 lines); nothing changed.\n"
            + "closest line 2: your line ends at character 4; the file continues \" line\".",
            result.Content);
    }

    [Fact]
    public async Task A_payload_spelling_its_own_line_break_is_named()
    {
        Make("one\ntwo\n");

        var result = await EditAsync(@"one\r\ntwo");

        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (2 lines); nothing changed.\n"
            + @"oldString contains '\' followed by 'r' or 'n': those are two literal characters, not a line break; matching runs on LF text, so no \r is needed.",
            result.Content);
    }

    [Fact]
    public async Task A_payload_with_nothing_in_common_keeps_the_bare_message()
    {
        Make("alpha\nbeta\ngamma\n");

        var result = await EditAsync("zulu zulu");

        Assert.Equal("edit: no match for oldString in 'a.txt' (3 lines); nothing changed.", result.Content);
    }

    [Fact]
    public async Task A_file_somebody_else_wrote_after_the_read_says_so()
    {
        // The shape that cost the most: the payload was right when the agent read the file, somebody else rewrote it, and
        // the bare "no match" reads as "your text is wrong". The ledger already knows a read happened — it is the one thing
        // that separates "typo" from "stale text", so it is said out loud.
        Make("alpha\nbeta\ngamma\n");
        var ledger = new Ledger();
        ledger.Record(Path.Combine(workspace, "a.txt"), new FileVersion(1, 1));

        var result = await EditAsync("zulu zulu", ledger: ledger);

        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (3 lines); nothing changed.\n"
            + "<system-reminder>the file changed after your read (1 → 17 bytes) · read it again and edit against what is there now</system-reminder>",
            result.Content);
    }

    [Fact]
    public async Task A_file_that_still_matches_the_read_keeps_the_bare_message()
    {
        // The control: a payload that really is wrong must not be excused by a stale-read note.
        var path = Make("alpha\nbeta\ngamma\n");
        var info = new FileInfo(path);
        var ledger = new Ledger();
        // Primed the way a real whole-file `read` primes it: complete, and carrying the content hash it computed. The record
        // therefore differs from a bare stat in two fields even though it describes the very same file, which is why the one
        // question this note may ask is `SameFileAs` and never field-by-field equality.
        ledger.RecordRead(
            path,
            new FileVersion(info.Length, info.LastWriteTimeUtc.Ticks) { ContentHash = 42 },
            first: 1,
            last: 3,
            reachedEnd: true);

        var result = await EditAsync("zulu zulu", ledger: ledger);

        Assert.Equal("edit: no match for oldString in 'a.txt' (3 lines); nothing changed.", result.Content);
    }

    /// <summary>The one thing <c>edit</c> asks of a ledger: what this agent last saw of the path.</summary>
    private sealed class Ledger : IFileVersionLedger
    {
        private readonly Dictionary<string, FileVersion> versions = new(StringComparer.Ordinal);

        public bool TryGet(string path, out FileVersion version) => versions.TryGetValue(path, out version);

        public void Record(string path, FileVersion version) => versions[path] = version;

        public void RecordWrite(string path, FileVersion version) => versions[path] = version with { Complete = true };

        public void RecordRead(string path, FileVersion version, int first, int last, bool reachedEnd) =>
            versions[path] = version with { Complete = reachedEnd && first == 1 };

        public IReadOnlyList<(int First, int Last)> UnreadLines(string path) =>
            versions.TryGetValue(path, out var seen) && seen.Complete ? [] : [(1, int.MaxValue)];

        public void Forget(string path) => versions.Remove(path);
    }
}
