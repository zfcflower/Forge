using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What <c>edit</c> says when an exact match misses: which line of the payload the file does not have and the file line it
/// comes closest to, whether a payload line's words are there under other indentation, whether the payload spells a line
/// break itself, and the <c>read</c> call that shows the place. A bare "no match" cost a production run ten calls and four
/// turns before the cause was found; a line the file repeats (a bare <c>/// &lt;summary&gt;</c>) is never quoted, because
/// naming the first of a hundred matches says nothing about what differs.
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
            + "oldString line 1 of 2 matches file line 2 on its own; the surrounding lines are what differ.\n"
            + "[--- next: read {\"path\":\"a.txt\",\"offset\":1,\"limit\":3} ---]",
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
            + "oldString line 1 of 4 has the same text as file line 1 but different indentation "
            + "(file: 1 tab(s), oldString: 4 space(s)); copy the file's own leading whitespace.\n"
            + "[--- next: read {\"path\":\"a.txt\",\"offset\":1,\"limit\":4} ---]",
            result.Content);
    }


    [Fact]
    public async Task A_line_the_file_repeats_is_not_quoted_for_its_indentation()
    {
        // The words are there twice under other whitespace, so naming either place says nothing about which one the
        // payload meant: the generic line is no evidence and the answer stays the bare sentence.
        Make("\tfoobar line here\n  foobar line here\n");

        var result = await EditAsync("    foobar line here");

        Assert.Equal("edit: no match for oldString in 'a.txt' (2 lines); nothing changed.", result.Content);
    }

    [Fact]
    public async Task A_generic_line_the_file_repeats_is_never_the_closest_match()
    {
        // `/// <summary>` shares more characters with the payload line than anything else in the file, but the file holds
        // it twice: quoting either copy names a line that says nothing about what differs. The one line the file holds
        // once is the answer, however little it shares.
        Make(
            "/// <summary>\n"
            + "class Alpha { }\n"
            + "/// <summary>\n"
            + "class Beta { }\n"
            + "/// <summ> tail\n");

        var result = await EditAsync("/// <summary>stale words here");

        Assert.True(result.IsError);
        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (5 lines); nothing changed.\n"
            + "oldString line 1 of 1 differs from closest file line 5 at character 10: "
            + "\"/// <summary>stale words here\" vs \"/// <summ> tail\".\n"
            + "[--- next: read {\"path\":\"a.txt\",\"offset\":2,\"limit\":4} ---]",
            result.Content);
    }

    [Fact]
    public async Task A_line_that_only_differs_in_unicode_normalization_names_its_code_points()
    {
        // NFC in the payload against NFD on disk: the words are the file's own and an exact match still misses. The two
        // readings look identical on screen, so naming the code points is the only thing that tells the model what to copy.
        var composed = "caf" + (char)0xE9 + " line here";
        var decomposed = "cafe" + (char)0x301 + " line here";
        Make("alpha\n" + decomposed + "\ngamma\n");

        var result = await EditAsync(composed);

        Assert.True(result.IsError);
        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (3 lines); nothing changed.\n"
            + "oldString line 1 of 1 has the same characters as file line 2 in another Unicode normalization (NFC/NFD): "
            + "first difference at character 4, U+00E9 vs U+0065 U+0301. "
            + "Matching is exact: copy the file's own characters.\n"
            + "[--- next: read {\"path\":\"a.txt\",\"offset\":1,\"limit\":3} ---]",
            result.Content);
    }

    [Fact]
    public async Task A_decomposed_payload_against_a_composed_file_names_the_same_difference()
    {
        var composed = "caf" + (char)0xE9 + " line here";
        var decomposed = "cafe" + (char)0x301 + " line here";
        Make("alpha\n" + composed + "\ngamma\n");

        var result = await EditAsync(decomposed);

        Assert.True(result.IsError);
        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (3 lines); nothing changed.\n"
            + "oldString line 1 of 1 has the same characters as file line 2 in another Unicode normalization (NFC/NFD): "
            + "first difference at character 4, U+0065 U+0301 vs U+00E9. "
            + "Matching is exact: copy the file's own characters.\n"
            + "[--- next: read {\"path\":\"a.txt\",\"offset\":1,\"limit\":3} ---]",
            result.Content);
    }

    [Fact]
    public async Task A_normalization_difference_is_said_before_the_closest_file_line()
    {
        // The file has a line sharing a longer prefix with the payload than the canonically equal line does: the equal
        // line is the one to copy, so the normalization sentence wins over the closest-match one.
        var composed = "caf" + (char)0xE9;
        var decomposed = "cafe" + (char)0x301;
        Make(composed + " other line\n" + decomposed + " line here\n");

        var result = await EditAsync(composed + " line here");

        Assert.True(result.IsError);
        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (2 lines); nothing changed.\n"
            + "oldString line 1 of 1 has the same characters as file line 2 in another Unicode normalization (NFC/NFD): "
            + "first difference at character 4, U+00E9 vs U+0065 U+0301. "
            + "Matching is exact: copy the file's own characters.\n"
            + "[--- next: read {\"path\":\"a.txt\",\"offset\":1,\"limit\":2} ---]",
            result.Content);
    }

    [Fact]
    public async Task A_decomposed_line_the_file_repeats_is_not_quoted()
    {
        // The canonically equal line is in the file twice: naming either copy says nothing about which one the payload
        // meant, so the generic line is no evidence here either and the answer stays the bare sentence.
        var composed = "caf" + (char)0xE9;
        var decomposed = "cafe" + (char)0x301;
        Make("alpha\n" + decomposed + " here\nbeta\n" + decomposed + " here\n");

        var result = await EditAsync(composed + " here");

        Assert.Equal("edit: no match for oldString in 'a.txt' (4 lines); nothing changed.", result.Content);
    }

    [Fact]
    public async Task A_typo_is_reported_with_its_line_and_the_first_differing_character()
    {
        Make("alpha\nbeta line\ngamma\n");

        var result = await EditAsync("beta lime");

        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (3 lines); nothing changed.\n"
            + "oldString line 1 of 1 differs from closest file line 2 at character 8: \"beta lime\" vs \"beta line\".\n"
            + "[--- next: read {\"path\":\"a.txt\",\"offset\":1,\"limit\":3} ---]",
            result.Content);
    }

    [Fact]
    public async Task A_payload_line_the_file_continues_is_reported_with_the_tail()
    {
        Make("alpha\nbeta line\ngamma\n");

        var result = await EditAsync("beta\ndelta");

        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (3 lines); nothing changed.\n"
            + "oldString line 1 of 2 ends at character 4; file line 2 continues \" line\".\n"
            + "[--- next: read {\"path\":\"a.txt\",\"offset\":1,\"limit\":3} ---]",
            result.Content);
    }

    [Fact]
    public async Task A_stale_comment_line_is_named_instead_of_the_first_generic_line()
    {
        // The shape that started this: a comment block copied from an older version of the file, in a file full of
        // `/// <summary>` lines. Naming one of those lines matches the payload on its own and says nothing about what
        // differs; the sentence worth sending is the payload line the file does not have.
        Make(
            "using System;\n"
            + "\n"
            + "/// <summary>\n"
            + "/// Alpha does the first thing for the caller and says so.\n"
            + "/// </summary>\n"
            + "public sealed class Alpha\n"
            + "{\n"
            + "    /// <summary>\n"
            + "    /// Whether subscription requests claim the official client's identity. Decides which built-in\n"
            + "    /// system text a session uses when the claim is on.\n"
            + "    /// </summary>\n"
            + "    public bool ClaimsOfficialIdentity { get; set; }\n"
            + "}\n");

        var result = await EditAsync(
            "    /// <summary>\n"
            + "    /// Whether subscription requests claim the official client's identity. Decides which built-in\n"
            + "    /// system prompt text the host uses (see forge-core).\n"
            + "    /// </summary>\n"
            + "    public bool ClaimsOfficialIdentity { get; set; }\n");

        Assert.True(result.IsError);
        Assert.Equal(
            "edit: no match for oldString in 'a.txt' (13 lines); nothing changed.\n"
            + "oldString line 3 of 5 differs from closest file line 10 at character 12: "
            + "\"/// system prompt text the host uses (see forge-core).\" vs "
            + "\"/// system text a session uses when the claim is on.\".\n"
            + "[--- next: read {\"path\":\"a.txt\",\"offset\":7,\"limit\":7} ---]",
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
