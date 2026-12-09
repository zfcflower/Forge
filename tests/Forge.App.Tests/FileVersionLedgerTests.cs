using System.Globalization;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.HostClient;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

public sealed class FileVersionLedgerTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-file-version-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private string Make(string relative, string content)
    {
        var path = Path.Combine(workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private ToolContext Context(IFileVersionLedger? fileVersions) =>
        new("session", workspace) { FileVersions = fileVersions };

    private static ToolContext Context(AgentInstance agent) =>
        new(agent.SessionId, agent.WorkingDirectory)
        {
            AgentId = agent.Id,
            AgentName = agent.Definition.Name,
            FileVersions = agent.FileVersions,
        };

    private static AgentHost CreateAgentHost() => new(new AgentHostOptions
    {
        Providers = static _ => throw new NotSupportedException("This test does not run an agent turn."),
        Tools = [],
        Layers = new PromptLayers("system", null, null),
    });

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

    [Fact]
    public async Task New_file_write_records_version_for_an_immediate_whole_file_overwrite()
    {
        var ledger = CreateAgentHost().CreateRoot("session", workspace).FileVersions;
        var context = Context(ledger);

        var created = await InvokeAsync(new WriteTool(), context, ("path", "new.txt"), ("content", "first version"));
        Assert.False(created.IsError, created.Content);
        Assert.Equal("first version", File.ReadAllText(Path.Combine(workspace, "new.txt")));

        var replaced = await InvokeAsync(new WriteTool(), context, ("path", "new.txt"), ("content", "second version"));

        Assert.False(replaced.IsError, replaced.Content);
        Assert.Equal("second version", File.ReadAllText(Path.Combine(workspace, "new.txt")));
    }

    // forge-io/R6
    [Fact]
    public async Task Write_refuses_an_existing_file_not_read_by_this_agent_without_changing_it()
    {
        var path = Make("existing.txt", "original content stays intact");
        var ledger = CreateAgentHost().CreateRoot("session", workspace).FileVersions;

        var result = await InvokeAsync(new WriteTool(), Context(ledger), ("path", "existing.txt"), ("content", "replacement"));

        Assert.True(result.IsError);
        Assert.Contains("has not read", result.Content);
        Assert.Equal("original content stays intact", File.ReadAllText(path));
    }

    [Fact]
    public async Task Write_allows_replacing_an_existing_file_after_reading_it()
    {
        var path = Make("existing.txt", "before");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        var read = await InvokeAsync(new ReadTool(), context, ("path", "existing.txt"));
        Assert.False(read.IsError, read.Content);

        var written = await InvokeAsync(new WriteTool(), context, ("path", "existing.txt"), ("content", "after"));

        Assert.False(written.IsError, written.Content);
        Assert.Equal("after", File.ReadAllText(path));
    }

    // forge-io/R6
    [Fact]
    public async Task Write_refuses_a_file_changed_after_read_and_preserves_the_external_content()
    {
        var path = Make("existing.txt", "original");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        Assert.False((await InvokeAsync(new ReadTool(), context, ("path", "existing.txt"))).IsError);
        File.WriteAllText(path, "external content with a different length");

        var result = await InvokeAsync(new WriteTool(), context, ("path", "existing.txt"), ("content", "agent replacement"));

        Assert.True(result.IsError);
        Assert.Contains("changed after", result.Content);
        Assert.Equal("external content with a different length", File.ReadAllText(path));
    }

    // forge-io/R6
    [Fact]
    public async Task A_partial_read_does_not_authorise_a_whole_file_overwrite_and_names_the_lines_it_did_not_read()
    {
        var path = Make("lines.txt", "first\nsecond\nthird\n");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        var read = await InvokeAsync(
            new ReadTool(), context,
            ("path", "lines.txt"), ("offset", 2), ("limit", 1));
        Assert.False(read.IsError, read.Content);

        var written = await InvokeAsync(new WriteTool(), context, ("path", "lines.txt"), ("content", "replacement after partial read"));

        // Reading one line out of three says nothing about the other two, so replacing all of them is refused - and the refusal
        // carries the calls that read what is missing, in both directions.
        Assert.True(written.IsError);
        Assert.Contains("was read only in part", written.Content);
        Assert.Contains("next: read {\"path\":\"lines.txt\",\"offset\":1,\"limit\":1}", written.Content);
        Assert.Contains("next: read {\"path\":\"lines.txt\",\"offset\":3}", written.Content);
        Assert.Equal("first\nsecond\nthird\n", File.ReadAllText(path));
    }

    // forge-io/R6
    [Fact]
    public async Task A_read_whose_answer_was_cut_short_does_not_authorise_a_whole_file_overwrite()
    {
        // The reader's byte window holds about four characters per character an answer carries, so a file can be scanned to its
        // very end and still not be a file the model has seen: the answer stops inside the file. What the ledger may claim is
        // what the answer delivered, never what the reader went through.
        var content = string.Concat(Enumerable.Repeat(new string('x', 1_000) + "\n", 40));
        var path = Make("wide.txt", content);
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);

        var read = await InvokeAsync(new ReadTool(), context, ("path", "wide.txt"));

        Assert.False(read.IsError, read.Content);
        // The one line that says the answer was cut, so the refusal below can only be about the missing lines.
        Assert.Contains("next: read {", read.Content, StringComparison.Ordinal);
        var written = await InvokeAsync(new WriteTool(), context, ("path", "wide.txt"), ("content", "short"));

        Assert.True(written.IsError);
        Assert.Contains("was read only in part", written.Content);
        Assert.Equal(content, File.ReadAllText(path));
    }

    // forge-io/R6
    [Fact]
    public async Task A_line_cut_inside_itself_is_a_whole_read_only_once_the_column_continues_it()
    {
        // A minified file is one line, so line coverage alone would call the prefix the whole file: the answer carries the
        // line's first characters and the column that continues it, and the gate must not accept the rest as seen.
        var content = new string('x', 40_000);
        var path = Make("min.txt", content);
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);

        var head = await InvokeAsync(new ReadTool(), context, ("path", "min.txt"));
        Assert.False(head.IsError, head.Content);
        var column = ContinuationColumn(head.Content);

        var refused = await InvokeAsync(new WriteTool(), context, ("path", "min.txt"), ("content", "short"));
        Assert.True(refused.IsError);
        Assert.Contains("was read only in part", refused.Content);
        Assert.Equal(content, File.ReadAllText(path));

        // The pointer the answer printed is the call that finishes the line; it is enough, and it does not lock the file.
        var tail = await InvokeAsync(
            new ReadTool(), context, ("path", "min.txt"), ("offset", 1), ("column", column));
        Assert.False(tail.IsError, tail.Content);
        var allowed = await InvokeAsync(new WriteTool(), context, ("path", "min.txt"), ("content", "short"));

        Assert.False(allowed.IsError, allowed.Content);
        Assert.Equal("short", File.ReadAllText(path));
    }

    /// <summary>The column the answer's own pointer names, so the case needs no number of its own.</summary>
    private static int ContinuationColumn(string answer)
    {
        const string Marker = "\"column\":";
        var at = answer.LastIndexOf(Marker, StringComparison.Ordinal);
        Assert.True(at >= 0, answer);
        var start = at + Marker.Length;
        var end = start;
        while (end < answer.Length && char.IsAsciiDigit(answer[end]))
        {
            end++;
        }

        return int.Parse(answer[start..end], CultureInfo.InvariantCulture);
    }

    // forge-io/R6
    [Fact]
    public async Task A_column_no_answer_named_does_not_authorise_a_whole_file_overwrite()
    {
        // The tail of a line whose beginning this agent never saw is not the file, however much of it the answer carries:
        // the pointer a cut answer prints names a line and a column together, and only that pair continues what was
        // started.
        var content = new string('y', 40_000);
        var path = Make("tail.txt", content);
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);

        var tail = await InvokeAsync(new ReadTool(), context, ("path", "tail.txt"), ("column", 10_000));

        Assert.False(tail.IsError, tail.Content);
        // The answer itself was complete - nothing was cut - and still says nothing about the 10,000 characters before it.
        Assert.DoesNotContain("next: read {", tail.Content, StringComparison.Ordinal);
        var refused = await InvokeAsync(new WriteTool(), context, ("path", "tail.txt"), ("content", "short"));

        Assert.True(refused.IsError);
        Assert.Contains("was read only in part", refused.Content);
        Assert.Equal(content, File.ReadAllText(path));
    }

    // forge-io/R6
    [Fact]
    public async Task A_read_past_the_end_says_nothing_about_the_lines_a_partial_read_missed()
    {
        var path = Make("lines.txt", "first\nsecond\nthird\n");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        Assert.False((await InvokeAsync(new ReadTool(), context, ("path", "lines.txt"), ("limit", 1))).IsError);

        // A window past the last line delivers nothing at all: reaching the end of the file is not the same as covering it.
        var past = await InvokeAsync(new ReadTool(), context, ("path", "lines.txt"), ("offset", 99));
        Assert.Contains("ends before line 99", past.Content, StringComparison.Ordinal);

        var written = await InvokeAsync(new WriteTool(), context, ("path", "lines.txt"), ("content", "replacement"));

        Assert.True(written.IsError);
        Assert.Contains("was read only in part", written.Content);
        Assert.Equal("first\nsecond\nthird\n", File.ReadAllText(path));
    }

    // forge-io/R6
    [Fact]
    public async Task A_file_this_agent_just_wrote_can_be_written_again_after_something_only_touched_it()
    {
        var path = Path.Combine(workspace, "touched.txt");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        await InvokeAsync(new WriteTool(), context, ("path", "touched.txt"), ("content", "first"));

        // Something that rewrites the same bytes (git checkout of an identical blob, cp -p, an editor re-saving) moves the
        // modification time and nothing else: the write that follows must not be refused as "changed after your read".
        var bytes = File.ReadAllBytes(path);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        Assert.Equal(bytes, File.ReadAllBytes(path));

        var again = await InvokeAsync(new WriteTool(), context, ("path", "touched.txt"), ("content", "second"));

        Assert.False(again.IsError, again.Content);
        Assert.Equal("second", File.ReadAllText(path));
    }

    // forge-io/R6
    [Fact]
    public async Task Reading_every_line_then_authorises_the_overwrite()
    {
        var path = Make("lines.txt", "first\nsecond\nthird\n");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        await InvokeAsync(new ReadTool(), context, ("path", "lines.txt"), ("offset", 2), ("limit", 1));
        await InvokeAsync(new ReadTool(), context, ("path", "lines.txt"), ("offset", 1), ("limit", 1));
        await InvokeAsync(new ReadTool(), context, ("path", "lines.txt"), ("offset", 3));

        var written = await InvokeAsync(new WriteTool(), context, ("path", "lines.txt"), ("content", "replacement"));

        // Coverage accumulates: the ranges read add up to the whole file, so the overwrite is allowed.
        Assert.False(written.IsError, written.Content);
        Assert.Equal("replacement", File.ReadAllText(path));
    }

    // forge-io/R6
    [Fact]
    public async Task An_unchanged_file_whose_identity_moved_can_be_overwritten()
    {
        var path = Make("touched.txt", "identical bytes\n");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        Assert.False((await InvokeAsync(new ReadTool(), context, ("path", "touched.txt"))).IsError);

        // `git checkout` of the same bytes, `cp -p`, an editor re-saving, a build rewriting an identical file: the length and
        // the content are exactly what the agent read, and only the timestamp moved.
        File.SetLastWriteTimeUtc(path, new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var written = await InvokeAsync(new WriteTool(), context, ("path", "touched.txt"), ("content", "replacement"));

        Assert.False(written.IsError, written.Content);
        Assert.Equal("replacement", File.ReadAllText(path));
    }

    // forge-io/R6
    [Fact]
    public async Task A_file_whose_identity_and_content_both_moved_is_still_refused()
    {
        var path = Make("same-length.txt", "aaaa\n");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        Assert.False((await InvokeAsync(new ReadTool(), context, ("path", "same-length.txt"))).IsError);

        // Same length, different bytes: the length cannot tell these apart, so the content hash is what has to.
        File.WriteAllText(path, "bbbb\n");
        File.SetLastWriteTimeUtc(path, new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var result = await InvokeAsync(new WriteTool(), context, ("path", "same-length.txt"), ("content", "agent replacement"));

        Assert.True(result.IsError);
        Assert.Contains("changed after", result.Content);
        Assert.Equal("bbbb\n", File.ReadAllText(path));
    }

    // forge-io/R6
    [Fact]
    public async Task An_unchanged_part_of_the_file_does_not_authorise_the_overwrite_even_when_the_identity_moved()
    {
        var path = Make("lines.txt", "first\nsecond\nthird\n");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        // Lines 2–3 run to the end of the file, so this read knows the whole content but has not seen line 1.
        Assert.False((await InvokeAsync(new ReadTool(), context, ("path", "lines.txt"), ("offset", 2))).IsError);
        File.SetLastWriteTimeUtc(path, new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var written = await InvokeAsync(new WriteTool(), context, ("path", "lines.txt"), ("content", "replacement"));

        // The hash explains the new timestamp, and the coverage check still stands: what was never read cannot be replaced.
        Assert.True(written.IsError);
        Assert.Contains("was read only in part", written.Content);
        Assert.Contains("next: read {\"path\":\"lines.txt\",\"offset\":1,\"limit\":1}", written.Content);
        Assert.Equal("first\nsecond\nthird\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task A_script_read_does_not_authorise_the_agent_whole_file_write_but_its_write_of_a_read_file_does()
    {
        var agent = CreateAgentHost().CreateRoot("session", workspace);
        var context = Context(agent);
        var read = Make("read-by-agent.txt", "before");
        var scriptOnly = Make("read-by-script.txt", "script text");
        Assert.False((await InvokeAsync(new ReadTool(), context, ("path", "read-by-agent.txt"))).IsError);

        var run = new ScriptFileVersions(agent.FileVersions);
        // A read tool call inside the script records through the read-only view, a write tool call through the writing one - the
        // ledger the tool then gets is the run's view for its own side effect.
        var scriptReads = run.For(ToolSideEffect.ReadOnly);
        scriptReads.RecordRead(scriptOnly, Stat(scriptOnly), 1, 1, reachedEnd: true);
        var scriptWrites = run.For(ToolSideEffect.Write);
        scriptWrites.RecordWrite(scriptOnly, Stat(scriptOnly));
        scriptWrites.RecordWrite(read, Stat(read));

        // The file the agent itself read: the script's write is the same agent's work, so the record moves with it.
        var written = await InvokeAsync(new WriteTool(), context, ("path", "read-by-agent.txt"), ("content", "after"));
        Assert.False(written.IsError, written.Content);
        Assert.Equal("after", File.ReadAllText(read));

        // The file only the script read: its text never reached the agent, so the agent still has to read it.
        var refused = await InvokeAsync(new WriteTool(), context, ("path", "read-by-script.txt"), ("content", "agent text"));
        Assert.True(refused.IsError, refused.Content);
        Assert.Contains("has not read", refused.Content);
        Assert.Equal("script text", File.ReadAllText(scriptOnly));
    }

    /// <summary>The file's identity as the tools see it, for the script ledger's own records.</summary>
    private static FileVersion Stat(string path)
    {
        var info = new FileInfo(path);
        return new FileVersion(info.Length, info.LastWriteTimeUtc.Ticks);
    }

    [Fact]
    public async Task Edit_over_an_external_change_succeeds_without_refreshing_the_stale_read_record()
    {
        var path = Make("existing.txt", "original needle");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        Assert.False((await InvokeAsync(new ReadTool(), context, ("path", "existing.txt"))).IsError);
        File.WriteAllText(path, "external version with needle");

        var edited = await InvokeAsync(
            new EditTool(), context,
            ("path", "existing.txt"), ("old_string", "needle"), ("new_string", "edited"));
        Assert.False(edited.IsError, edited.Content);
        Assert.Equal("external version with edited", File.ReadAllText(path));

        var written = await InvokeAsync(new WriteTool(), context, ("path", "existing.txt"), ("content", "stale whole-file replacement"));

        Assert.True(written.IsError);
        Assert.Contains("changed after", written.Content);
        Assert.Equal("external version with edited", File.ReadAllText(path));
    }

    [Fact]
    public async Task Edit_of_the_recorded_version_advances_the_record_for_a_following_overwrite()
    {
        var path = Make("existing.txt", "before");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        Assert.False((await InvokeAsync(new ReadTool(), context, ("path", "existing.txt"))).IsError);

        var edited = await InvokeAsync(
            new EditTool(), context,
            ("path", "existing.txt"), ("old_string", "before"), ("new_string", "after edit"));
        Assert.False(edited.IsError, edited.Content);
        Assert.Equal("after edit", File.ReadAllText(path));

        var written = await InvokeAsync(new WriteTool(), context, ("path", "existing.txt"), ("content", "whole-file replacement"));

        Assert.False(written.IsError, written.Content);
        Assert.Equal("whole-file replacement", File.ReadAllText(path));
    }

    [Fact]
    public async Task Append_over_an_external_change_succeeds_but_does_not_refresh_the_stale_record()
    {
        var path = Make("existing.txt", "original");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        Assert.False((await InvokeAsync(new ReadTool(), context, ("path", "existing.txt"))).IsError);
        File.WriteAllText(path, "external content");

        var appended = await InvokeAsync(
            new WriteTool(), context,
            ("path", "existing.txt"), ("content", " + appended"), ("append", true));
        Assert.False(appended.IsError, appended.Content);
        Assert.Equal("external content + appended", File.ReadAllText(path));

        var written = await InvokeAsync(new WriteTool(), context, ("path", "existing.txt"), ("content", "stale whole-file replacement"));

        Assert.True(written.IsError);
        Assert.Contains("changed after", written.Content);
        Assert.Equal("external content + appended", File.ReadAllText(path));
    }

    [Fact]
    public async Task Append_to_the_recorded_version_advances_the_record_for_a_following_overwrite()
    {
        var path = Make("existing.txt", "original");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        Assert.False((await InvokeAsync(new ReadTool(), context, ("path", "existing.txt"))).IsError);

        var appended = await InvokeAsync(
            new WriteTool(), context,
            ("path", "existing.txt"), ("content", " + appended"), ("append", true));
        Assert.False(appended.IsError, appended.Content);
        Assert.Equal("original + appended", File.ReadAllText(path));

        var written = await InvokeAsync(new WriteTool(), context, ("path", "existing.txt"), ("content", "whole-file replacement"));

        Assert.False(written.IsError, written.Content);
        Assert.Equal("whole-file replacement", File.ReadAllText(path));
    }

    [Fact]
    public async Task Read_and_write_skip_version_checks_when_context_has_no_ledger()
    {
        var path = Make("existing.txt", "before read");
        var context = Context(fileVersions: null);

        var writtenWithoutRead = await InvokeAsync(new WriteTool(), context, ("path", "existing.txt"), ("content", "written without a ledger read"));
        Assert.False(writtenWithoutRead.IsError, writtenWithoutRead.Content);
        Assert.Equal("written without a ledger read", File.ReadAllText(path));

        var readWithoutLedger = await InvokeAsync(new ReadTool(), context, ("path", "existing.txt"));

        Assert.False(readWithoutLedger.IsError, readWithoutLedger.Content);
        Assert.Contains("written without a ledger read", readWithoutLedger.Content);
    }

    [Fact]
    public async Task Agent_instances_do_not_share_file_versions()
    {
        var path = Make("existing.txt", "original content");
        var host = CreateAgentHost();
        var agentA = host.CreateRoot("session", workspace, id: "agent-a");
        var agentB = host.CreateRoot("session", workspace, id: "agent-b");
        Assert.False((await InvokeAsync(new ReadTool(), Context(agentA), ("path", "existing.txt"))).IsError);

        var result = await InvokeAsync(new WriteTool(), Context(agentB), ("path", "existing.txt"), ("content", "agent B replacement"));

        Assert.True(result.IsError);
        Assert.Contains("has not read", result.Content);
        Assert.Equal("original content", File.ReadAllText(path));
    }

    [Fact]
    public async Task Different_relative_absolute_dot_and_windows_case_paths_hit_the_same_record()
    {
        var path = Make("nested/file.txt", "original");
        var context = Context(CreateAgentHost().CreateRoot("session", workspace).FileVersions);
        var read = await InvokeAsync(new ReadTool(), context, ("path", "nested/file.txt"));
        Assert.False(read.IsError, read.Content);

        var alternatePath = OperatingSystem.IsWindows()
            ? Path.Combine(workspace.ToUpperInvariant(), ".", "NESTED", "FILE.TXT")
            : Path.Combine(workspace, ".", "nested", "file.txt");
        var written = await InvokeAsync(new WriteTool(), context, ("path", alternatePath), ("content", "written through another path spelling"));

        Assert.False(written.IsError, written.Content);
        Assert.Equal("written through another path spelling", File.ReadAllText(path));
    }
}
